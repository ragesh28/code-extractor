using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ExeWorkbench.Core;
using ExeWorkbench.Core.Plugins;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Search;
using Microsoft.Win32;

namespace ExeWorkbench;

public partial class MainWindow : Window
{
    private readonly Analyzer _analyzer = new();
    private readonly Dictionary<string, FileNode> _visibleFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly SearchPanel _search;
    private readonly DispatcherTimer _autosaveTimer = new() { Interval = TimeSpan.FromMilliseconds(750) };
    private AnalysisWorkspace? _workspace;
    private IReadOnlyList<WorkspaceFile> _files = [];
    private WorkspaceFile? _document;
    private WorkspaceFile? _appManifest;
    private WorkspaceFile? _appCode;
    private WorkspaceFile? _mainPage;
    private WorkspaceFile? _componentCode;
    private WorkspaceFile? _pendingTreeFile;
    private IReadOnlyList<LicenseComponent> _licenseComponents = [];
    private Encoding? _encoding;
    private string? _hexPreview;
    private string? _stringsPreview;
    private string? _metadataPreview;
    private string? _binarySummary;
    private string _binaryViewMode = "summary";
    private bool _showingSearchExcerpt;
    private CancellationTokenSource? _operation;
    private CancellationTokenSource? _licenseScan;
    private bool _changingEditor;
    private bool _changingTree;
    private bool _navigating;
    private bool _saving;
    private bool _dirty;
    private bool _autosaveFailed;
    private bool _allowClose;
    private bool _closePending;
    private bool _scanCompleted;
    private bool _searchSubmitted;

    public MainWindow()
    {
        InitializeComponent();
        Editor.Options.ConvertTabsToSpaces = true;
        Editor.Options.IndentationSize = 4;
        Editor.TextArea.SelectionBrush = (Brush)FindResource("ActiveBrush");
        Editor.TextArea.SelectionForeground = (Brush)FindResource("TextBrush");
        _search = SearchPanel.Install(Editor);
        _autosaveTimer.Tick += Autosave_Tick;
        Editor.Document.UndoStack.PropertyChanged += EditorHistory_Changed;
        Loaded += async (_, _) =>
        {
            RefreshEngines();
            var args = Environment.GetCommandLineArgs();
            if (args.Length == 2 && File.Exists(args[1])) await OpenAsync(args[1]);
        };
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        const int darkMode = 20;
        var enabled = 1;
        _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, darkMode, ref enabled, sizeof(int));
    }

    private async void Open_Click(object sender, RoutedEventArgs e) => await BrowseAsync();

    private async Task BrowseAsync()
    {
        if (_operation is not null) return;
        var dialog = new OpenFileDialog
        {
            Title = "Open a Windows application, installer, or package",
            CheckFileExists = true,
            Filter = "Apps, installers & packages|*.exe;*.dll;*.node;*.msi;*.zip;*.cab;*.7z;*.asar;*.apk;*.dex;*.jar;*.pyc;*.marshal|All files|*.*"
        };
        if (dialog.ShowDialog(this) == true) await OpenAsync(dialog.FileName);
    }

    private async void Paste_Click(object sender, RoutedEventArgs e) => await PasteAsync();

    private async Task PasteAsync()
    {
        if (_operation is not null) return;
        try
        {
            if (Clipboard.ContainsFileDropList() && Clipboard.GetFileDropList().Count > 0)
            {
                await OpenAsync(Clipboard.GetFileDropList()[0]!);
                return;
            }
            var path = Clipboard.ContainsText() ? Clipboard.GetText().Trim().Trim('"') : "";
            if (Path.IsPathFullyQualified(path) && File.Exists(path)) await OpenAsync(path);
            else SetStatus("Copy a file in Explorer or copy its full path, then select Paste file.", isError: true);
        }
        catch (ExternalException error) { SetStatus(error.Message, isError: true); }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = _operation is null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } paths) return;
        e.Handled = true;
        await OpenAsync(paths[0]);
    }

    private async void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.F && Editor.IsVisible)
        {
            e.Handled = true;
            _search.Open();
            _search.Reactivate();
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        switch (e.Key)
        {
            case Key.O: e.Handled = true; await BrowseAsync(); break;
            case Key.S: e.Handled = true; await SaveAsync(); break;
            case Key.E: e.Handled = true; await ExportAsync(); break;
            case Key.V when !Editor.IsKeyboardFocusWithin && !FilterBox.IsKeyboardFocusWithin &&
                !SearchQuery.IsKeyboardFocusWithin && !ReplacementText.IsKeyboardFocusWithin:
                e.Handled = true;
                await PasteAsync();
                break;
            case Key.F:
                e.Handled = true;
                SearchTab.IsSelected = true;
                SearchQuery.Focus();
                SearchQuery.SelectAll();
                break;
        }
    }

    private async Task OpenAsync(string path)
    {
        if (_operation is not null || _navigating || _saving || !await ConfirmEditsAsync()) return;
        _licenseScan?.Cancel();
        using var operation = BeginOperation("Opening " + Path.GetFileName(path) + "…");
        try
        {
            var progress = new Progress<string>(message =>
            {
                if (ReferenceEquals(_operation, operation)) SetStatus(message);
            });
            var workspace = await Task.Run(() => _analyzer.AnalyzeAsync(path, progress, operation.Token), operation.Token);
            _workspace = workspace;
            _scanCompleted = false;
            _searchSubmitted = false;
            SearchResults.ItemsSource = null;
            SearchSummary.Text = "Search all recovered text files.";
            ResetEditor();
            FilterBox.Clear();
            RefreshWorkspace();
            TargetStatus.Text = Path.GetFileName(workspace.Source);
            TargetStatus.ToolTip = workspace.Source;
            Title = $"EXE Workbench V2 — {Path.GetFileName(workspace.Source)}";
            InspectorTabs.SelectedIndex = _files.Count == 0 ? 2 : 0;
            var initial = _appCode ?? _files.FirstOrDefault(file => Path.GetExtension(file.RelativePath).Equals(".cs", StringComparison.OrdinalIgnoreCase) &&
                                                        !Path.GetFileName(file.RelativePath).Equals("AssemblyInfo.cs", StringComparison.OrdinalIgnoreCase)) ??
                          _files.FirstOrDefault(file => Path.GetExtension(file.RelativePath).Equals(".cs", StringComparison.OrdinalIgnoreCase)) ??
                          _files.FirstOrDefault(file => file.RelativePath.EndsWith("app.asar contents\\package.json", StringComparison.OrdinalIgnoreCase)) ??
                          _files.FirstOrDefault(file => file.RelativePath.EndsWith("\\resources\\app\\package.json", StringComparison.OrdinalIgnoreCase)) ??
                          _files.FirstOrDefault(file => Path.GetExtension(file.RelativePath).Equals(".txt", StringComparison.OrdinalIgnoreCase)) ??
                          _files.FirstOrDefault(file => Path.GetExtension(file.RelativePath).Equals(".js", StringComparison.OrdinalIgnoreCase));
            if (initial is not null) await LoadAsync(initial);
            SetStatus($"{workspace.Format} · {_files.Count:N0} files" +
                (workspace.RestoredEdits ? " · Saved edits restored" : "") +
                (workspace.Notes.Count > 0 ? " · See Details for analysis notes" : ""));
        }
        catch (OperationCanceledException) { SetStatus("Analysis canceled."); }
        catch (Exception error) { SetStatus("Could not open the file. " + error.Message, isError: true); }
        finally { EndOperation(); }
    }

    private void RefreshWorkspace()
    {
        if (_workspace is null) return;
        _files = _workspace.GetFiles();
        _appManifest = LicenseCatalog.FindAppManifest(_files);
        RefreshAppDetails();
        BuildTree();
        RefreshLicenses();
        var reports = _workspace.Reports.ToList();
        if (_workspace.Notes.Count > 0)
            reports.Add(new AnalysisReport("Analysis notes", string.Join("\n\n", _workspace.Notes)));
        ReportList.ItemsSource = reports;
        ReportList.SelectedIndex = _files.Count == 0 && _workspace.Notes.Count > 0 ? reports.Count - 1 : 0;
        DetailHeading.Text = _workspace.Format;
        DropTitle.Text = _files.Count == 0 ? "No files recovered" : "Select a file to view";
        DropText.Text = _files.Count == 0 ? "See Details for the detected format and analysis notes." : "Recovered code and extracted files appear in the file tree.";
        DropOpenButton.Content = "Open another file";
    }

    private void RefreshAppDetails()
    {
        if (_workspace is not { } workspace) return;
        _appCode = _appManifest is null ? null :
            LicenseCatalog.FindSource(workspace, _files, Path.GetDirectoryName(_appManifest.RelativePath)!);
        var details = PackagedAppDetails.Read(workspace, _files, _appManifest, _appCode);
        _mainPage = details.MainPage;
        AppDetailsText.Text = details.Text;
        MainPageButton.Visibility = CustomLicenses.IsChecked == true && _mainPage is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuildTree()
    {
        _changingTree = true;
        try
        {
            var filter = FilterBox.Text.Trim();
            FilterHint.Visibility = filter.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var root = new FileNode("", null, null);
            _visibleFiles.Clear();
            foreach (var file in _files.Where(file => file.RelativePath.Contains(filter, StringComparison.OrdinalIgnoreCase)))
            {
                var parts = file.RelativePath.Split(Path.DirectorySeparatorChar);
                var parent = root;
                foreach (var part in parts[..^1])
                {
                    var child = parent.Children.FirstOrDefault(node => node.File is null && node.Name.Equals(part, StringComparison.OrdinalIgnoreCase));
                    if (child is null)
                    {
                        child = new FileNode(part, parent, null) { Expanded = parent == root || filter.Length > 0 };
                        parent.Children.Add(child);
                    }
                    parent = child;
                }
                var leaf = new FileNode(parts[^1], parent, file);
                parent.Children.Add(leaf);
                _visibleFiles.Add(file.RelativePath, leaf);
            }
            root.Sort();
            FileTree.ItemsSource = root.Children;
            FileCount.Text = filter.Length == 0 ? $"{_files.Count:N0}" : $"{_visibleFiles.Count:N0} / {_files.Count:N0}";
            TreeMessage.Visibility = _visibleFiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            TreeMessage.Text = _workspace is null ? "Open a file to view its contents." : filter.Length > 0 ? "No matching files." : "No files were recovered.";
            SelectTreeNode(_document);
        }
        finally { _changingTree = false; }
    }

    private void SelectTreeNode(WorkspaceFile? file)
    {
        if (file is null || !_visibleFiles.TryGetValue(file.RelativePath, out var node)) return;
        var wasChanging = _changingTree;
        _changingTree = true;
        try
        {
            for (var parent = node.Parent; parent is not null; parent = parent.Parent) parent.Expanded = true;
            node.Selected = true;
        }
        finally { _changingTree = wasChanging; }
    }

    private void Filter_Changed(object sender, TextChangedEventArgs e)
    {
        if (FileTree is not null && FilterHint is not null) BuildTree();
    }

    private async void Tree_SelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_changingTree || _operation is not null || _saving || e.NewValue is not FileNode { File: { } file }) return;
        if (_navigating)
        {
            _pendingTreeFile = file;
            return;
        }
        if (file.RelativePath == _document?.RelativePath) return;
        await NavigateAsync(file);
    }

    private async Task NavigateAsync(WorkspaceFile file, int? line = null, bool revealInTree = false, WorkspaceSearchHit? hit = null)
    {
        if (_navigating || _saving || _operation is not null) return;
        _navigating = true;
        try
        {
            if (file.RelativePath != _document?.RelativePath && !await ConfirmEditsAsync())
            { SelectTreeNode(_document); return; }
            if (file.RelativePath != _document?.RelativePath || (hit is not null && _encoding is null))
                await LoadAsync(file, hit);
            if (revealInTree && _document?.RelativePath == file.RelativePath && !_visibleFiles.ContainsKey(file.RelativePath))
                FilterBox.Clear();
            if (line is > 0 && _document?.RelativePath == file.RelativePath && _hexPreview is null)
            {
                var previewHeaderLines = _encoding is null ? 2 : 0;
                var documentLine = _showingSearchExcerpt ? 3 : (int)Math.Min(Editor.Document.LineCount, (long)line.Value + previewHeaderLines);
                var target = Editor.Document.GetLineByNumber(documentLine);
                var column = hit is null ? 0 : _showingSearchExcerpt ? hit.ExcerptMatchOffset : hit.Column - 1;
                column = Math.Min(column, target.Length);
                Editor.TextArea.Caret.Offset = target.Offset + column;
                Editor.Select(target.Offset + column, Math.Min(hit?.MatchLength ?? 0, target.Length - column));
                Editor.ScrollToLine(documentLine);
                if (hit is not null) Editor.TextArea.Caret.BringCaretToView();
            }
        }
        finally
        {
            _navigating = false;
            var pending = _pendingTreeFile;
            _pendingTreeFile = null;
            if (pending is not null && pending.RelativePath != _document?.RelativePath)
            {
                var workspace = _workspace;
                await Dispatcher.InvokeAsync(() => ReferenceEquals(workspace, _workspace)
                    ? NavigateAsync(pending) : Task.CompletedTask).Task.Unwrap();
            }
        }
    }

    private async Task LoadAsync(WorkspaceFile file, WorkspaceSearchHit? hit = null)
    {
        if (_workspace is null) return;
        try
        {
            var isSourceHit = hit?.IsSourceFile == true;
            var path = isSourceHit ? _workspace.Source : _workspace.CurrentPath(file);
            var isBinaryHit = hit?.Kind == WorkspaceSearchHitKind.Binary;
            var showExcerpt = hit is not null && (isBinaryHit || (!isSourceHit && new FileInfo(path).Length > AnalysisWorkspace.EditorTextLimit));
            FilePreview preview;
            if (isBinaryHit)
            {
                var context = await Task.Run(() => BinaryStrings.ReadContextAsync(path, hit!.ByteOffset, hit.MatchEncoding, CancellationToken.None));
                preview = new FilePreview(
                    $"Binary match · {file.RelativePath} @ 0x{hit!.ByteOffset:X} ({hit.MatchEncoding})\r\n\r\n" +
                    $"{hit.Excerpt}\r\n\r\nDecoded context:\r\n{context}\r\n\r\n" +
                    "Binary files are read-only in Workspace Search. Use Show strings, Metadata, or Show hex to inspect further.", null);
            }
            else if (showExcerpt)
            {
                preview = new FilePreview($"Read-only search excerpt · line {hit!.Line:N0}\r\n\r\n{hit.Excerpt}", null);
            }
            else
            {
                preview = await Task.Run(() => AnalysisWorkspace.PreviewAsync(path));
            }
            _changingEditor = true;
            try
            {
                _search.Close();
                _document = file;
                _encoding = preview.Encoding;
                _dirty = false;
                _autosaveFailed = false;
                _autosaveTimer.Stop();
                var extension = Path.GetExtension(file.RelativePath);
                Editor.SyntaxHighlighting = _encoding is null ? null : DarkHighlighting.ForExtension(extension);
                Editor.IsReadOnly = _encoding is null;
                _binaryViewMode = "summary";
                _stringsPreview = null;
                _metadataPreview = null;
                _showingSearchExcerpt = showExcerpt && !isBinaryHit;
                _hexPreview = null;
                _binarySummary = null;
                if (!showExcerpt && _encoding is null && Analyzer.IsWindowsBinaryPath(file.RelativePath))
                {
                    _hexPreview = preview.Text;
                    var recovery = !isSourceHit && Analyzer.CanRecover(_workspace, file)
                        ? "Select Recover C# to decompile the .NET assembly."
                        : Analyzer.CanDecompileNative(_workspace, isSourceHit ? null : file)
                            ? "Select Native code to generate C-like pseudocode with Ghidra."
                            : "Use Show strings, Metadata, or the Engines tab to inspect this binary.";
                    var appCode = _appCode is null ? "" : "\r\nSelect App code to open the packaged application JavaScript.";
                    var kind = extension.Equals(".node", StringComparison.OrdinalIgnoreCase) ? "Native Node.js add-on" : "Compiled Windows file";
                    _binarySummary = $"{kind} · {Path.GetFileName(file.RelativePath)}\r\n\r\n" +
                        $"Saved at\r\n{path}\r\n\r\n{recovery}{appCode}\r\n\r\nSelect Show strings, Metadata, or Show hex to inspect the binary.";
                }
                else if (isBinaryHit)
                {
                    _hexPreview = "";
                    _binarySummary = preview.Text;
                }
                Editor.Text = isBinaryHit ? preview.Text : (_binarySummary ?? preview.Text);
                Editor.Document.UndoStack.ClearAll();
                Editor.Document.UndoStack.MarkAsOriginalFile();
                Editor.ScrollToHome();
                Editor.Visibility = Visibility.Visible;
                DropTarget.Visibility = Visibility.Collapsed;
                DocumentName.ToolTip = path;
                if (!isSourceHit) SelectTreeNode(file);
                UpdateControls();
            }
            finally { _changingEditor = false; }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SelectTreeNode(_document);
            SetStatus("Could not preview the file. " + error.Message, isError: true);
        }
    }

    private void ResetEditor()
    {
        _document = null;
        _encoding = null;
        _hexPreview = null;
        _stringsPreview = null;
        _metadataPreview = null;
        _binarySummary = null;
        _binaryViewMode = "summary";
        _showingSearchExcerpt = false;
        _dirty = false;
        _autosaveFailed = false;
        _autosaveTimer.Stop();
        _search.Close();
        Editor.Visibility = Visibility.Collapsed;
        DropTarget.Visibility = Visibility.Visible;
        Editor.Text = "";
        DocumentName.ToolTip = null;
        UpdateControls();
    }

    private void Editor_Changed(object? sender, EventArgs e)
    {
        if (_changingEditor || _document is null || _encoding is null) return;
        _autosaveFailed = false;
        UpdateEditorHistory();
    }

    private void EditorHistory_Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (_changingEditor || _document is null || _encoding is null) return;
        if (e.PropertyName is nameof(UndoStack.IsOriginalFile) or nameof(UndoStack.CanUndo) or nameof(UndoStack.CanRedo))
            UpdateEditorHistory();
    }

    private void UpdateEditorHistory()
    {
        _dirty = !Editor.Document.UndoStack.IsOriginalFile;
        UpdateDocumentLabel();
        UpdateEditButtons();
        ScheduleAutosave();
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (Editor.IsReadOnly || !Editor.CanUndo) return;
        Editor.Undo();
        Editor.Focus();
    }

    private void Redo_Click(object sender, RoutedEventArgs e)
    {
        if (Editor.IsReadOnly || !Editor.CanRedo) return;
        Editor.Redo();
        Editor.Focus();
    }

    private void Autosave_Changed(object sender, RoutedEventArgs e)
    {
        if (SaveButton is null) return;
        _autosaveFailed = false;
        UpdateEditButtons();
        ScheduleAutosave();
    }

    private void ScheduleAutosave()
    {
        _autosaveTimer.Stop();
        if (AutosaveCheckBox.IsChecked == true && _dirty && !_autosaveFailed &&
            _operation is null && !_saving && !_navigating && !_closePending)
            _autosaveTimer.Start();
    }

    private async void Autosave_Tick(object? sender, EventArgs e)
    {
        _autosaveTimer.Stop();
        if (AutosaveCheckBox.IsChecked == true && !_navigating && !_closePending)
            await SaveAsync(automatic: true);
    }

    private async void Save_Click(object sender, RoutedEventArgs e) => await SaveAsync();

    private async Task<bool> SaveAsync(bool automatic = false)
    {
        if (!_dirty) return true;
        if (_workspace is null || _document is null || _encoding is null || _operation is not null || _saving) return false;
        _autosaveTimer.Stop();
        _saving = true;
        Editor.IsReadOnly = true;
        UpdateControls();
        try
        {
            var path = await _workspace.SaveCopyAsync(_document, Editor.Text, _encoding);
            _dirty = false;
            _autosaveFailed = false;
            Editor.Document.UndoStack.MarkAsOriginalFile();
            DocumentName.ToolTip = path;
            if (_document.RelativePath.Equals(_appManifest?.RelativePath, StringComparison.OrdinalIgnoreCase))
                RefreshAppDetails();
            SetStatus((automatic ? "Autosaved copy · " : "Saved copy · ") + path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or EncoderFallbackException)
        {
            _autosaveFailed = true;
            SetStatus("Could not save the copy. " + error.Message, isError: true);
            return false;
        }
        finally
        {
            _saving = false;
            Editor.IsReadOnly = _encoding is null;
            UpdateControls();
            CompletePendingClose();
        }
    }

    private async Task<bool> ConfirmEditsAsync()
    {
        if (!_dirty) return true;
        if (AutosaveCheckBox.IsChecked == true && !_autosaveFailed) return await SaveAsync(automatic: true);
        var choice = MessageBox.Show(this, "Save a copy of your changes before continuing?", "Unsaved changes",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (choice == MessageBoxResult.Yes) return await SaveAsync();
        if (choice == MessageBoxResult.No) return true;
        return false;
    }

    private async void Export_Click(object sender, RoutedEventArgs e) => await ExportAsync();

    private async Task ExportAsync()
    {
        if (_workspace is null || _operation is not null || _files.Count == 0 || !await ConfirmEditsAsync()) return;
        var dialog = new OpenFolderDialog { Title = "Choose a destination for the exported copies" };
        if (dialog.ShowDialog(this) != true) return;
        using var operation = BeginOperation("Exporting workspace files…");
        try
        {
            var destination = await _workspace.ExportAsync(dialog.FolderName, operation.Token);
            SetStatus("Exported to " + destination);
        }
        catch (OperationCanceledException) { SetStatus("Export canceled."); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { SetStatus("Could not export. " + error.Message, isError: true); }
        finally { EndOperation(); }
    }

    private void Folder_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace is null) return;
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));
            start.ArgumentList.Add(_workspace.Root);
            Process.Start(start)?.Dispose();
        }
        catch (Win32Exception error) { SetStatus(error.Message, isError: true); }
    }

    private async void Recover_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace is not { } workspace || _document is not { } file || _operation is not null || !await ConfirmEditsAsync()) return;
        using var operation = BeginOperation("Recovering C# with ILSpy…");
        try
        {
            var previous = _files.Select(item => item.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            await Task.Run(() => _analyzer.RecoverAsync(workspace, file, operation.Token), operation.Token);
            FilterBox.Clear();
            RefreshWorkspace();
            var recovered = _files.FirstOrDefault(item => !previous.Contains(item.RelativePath) &&
                Path.GetExtension(item.RelativePath).Equals(".cs", StringComparison.OrdinalIgnoreCase));
            if (recovered is not null) await LoadAsync(recovered);
            SetStatus("Recovered C# files are in the file tree.");
        }
        catch (OperationCanceledException) { SetStatus("C# recovery canceled."); }
        catch (Exception error) { SetStatus("Could not recover C#. " + error.Message, isError: true); }
        finally { EndOperation(); }
    }

    private async void Native_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace is not { } workspace || _operation is not null || !await ConfirmEditsAsync()) return;
        using var operation = BeginOperation("Analyzing native code with Ghidra…");
        try
        {
            var output = await _analyzer.DecompileNativeAsync(workspace, _document, operation.Token);
            FilterBox.Clear();
            RefreshWorkspace();
            await LoadAsync(output);
            SetStatus("Ghidra pseudocode is in the file tree.");
        }
        catch (OperationCanceledException) { SetStatus("Native analysis canceled."); }
        catch (Exception error) { SetStatus("Could not recover native code. " + error.Message, isError: true); }
        finally { EndOperation(); }
    }

    private async void Format_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace is not { } workspace || _document is not { } file || _operation is not null) return;
        using var operation = BeginOperation("Formatting with Prettier…");
        try
        {
            var path = workspace.CurrentPath(file);
            var original = _encoding is null ? await File.ReadAllTextAsync(path, operation.Token) : Editor.Text;
            var formatted = await _analyzer.FormatAsync(path, original, operation.Token);
            if (_encoding is null)
            {
                _changingEditor = true;
                try
                {
                    Editor.Text = original;
                    Editor.Document.UndoStack.ClearAll();
                    Editor.Document.UndoStack.MarkAsOriginalFile();
                    _encoding = new UTF8Encoding(false);
                }
                finally { _changingEditor = false; }
            }
            _showingSearchExcerpt = false;
            Editor.Text = formatted;
            SetStatus(AutosaveCheckBox.IsChecked == true ? "Formatted in the editor. Autosave is on." :
                "Formatted in the editor. Select Save copy to keep your edits.");
        }
        catch (OperationCanceledException) { SetStatus("Formatting canceled."); }
        catch (Exception error) { SetStatus("Could not format the file. " + error.Message, isError: true); }
        finally { EndOperation(); }
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (_licenseScan is { } active)
        {
            active.Cancel();
            ScanStatus.Text = "Canceling the license scan…";
            ScanButton.IsEnabled = false;
            return;
        }
        if (_workspace is not { } workspace || _operation is not null) return;
        using var scan = new CancellationTokenSource();
        _licenseScan = scan;
        ScanStatus.Text = "Scanning licenses in the background…";
        UpdateControls();
        try
        {
            var result = await Task.Run(() => _analyzer.ReadLicenseScanAsync(workspace, scan.Token), scan.Token);
            scan.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_workspace, workspace)) return;
            var count = Analyzer.ApplyLicenseScan(workspace, result);
            _scanCompleted = true;
            RefreshLicenses();
            if (_operation is null) SetStatus($"ScanCode found {count:N0} license matches.");
        }
        catch (OperationCanceledException) { if (_operation is null) SetStatus("License scan canceled."); }
        catch (Exception error)
        {
            if (_operation is null) SetStatus("Could not complete ScanCode. " + error.Message, isError: true);
        }
        finally
        {
            _licenseScan = null;
            UpdateControls();
            CompletePendingClose();
        }
    }

    private async void Search_Click(object sender, RoutedEventArgs e) => await SearchWorkspaceAsync();

    private async void ReplaceAll_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace is not { } workspace || _operation is not null || _saving || _navigating) return;
        var query = SearchQuery.Text;
        if (string.IsNullOrWhiteSpace(query))
        {
            SearchSummary.Text = "Enter the text to replace.";
            return;
        }

        if (_dirty)
        {
            var autosave = AutosaveCheckBox.IsChecked == true;
            if (!autosave && MessageBox.Show(this, "Save the open file’s edits before replacing text in the workspace?",
                "Unsaved changes", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            if (!await SaveAsync(automatic: autosave)) return;
        }

        var replacement = ReplacementText.Text;
        var matchCase = SearchMatchCase.IsChecked == true;
        var ignoreSpaces = SearchIgnoreSpaces.IsChecked == true;
        _searchSubmitted = false;
        SearchResults.ItemsSource = null;
        SearchSummary.Text = "Applying replacements to edited copies…";
        using var operation = BeginOperation("Replacing text in the workspace…");
        try
        {
            var result = await Task.Run(() => WorkspaceSearch.ReplaceAllAsync(workspace, _files, query, replacement,
                matchCase, ignoreSpaces, operation.Token));
            SearchResults.ItemsSource = result.Files;
            SearchResults.SelectedIndex = result.Files.Count > 0 ? 0 : -1;
            if (_document is { } open && result.Files.Any(file => file.File.RelativePath.Equals(open.RelativePath, StringComparison.OrdinalIgnoreCase)))
            {
                var line = Editor.TextArea.Caret.Line;
                var column = Editor.TextArea.Caret.Column;
                await LoadAsync(open);
                line = Math.Min(line, Editor.Document.LineCount);
                var target = Editor.Document.GetLineByNumber(line);
                Editor.TextArea.Caret.Offset = target.Offset + Math.Clamp(column - 1, 0, target.Length);
                Editor.ScrollToLine(line);
            }
            if (result.Files.Any(file => file.File.RelativePath.Equals(_appManifest?.RelativePath, StringComparison.OrdinalIgnoreCase)))
                RefreshAppDetails();
            var count = result.Files.Sum(file => file.Count);
            SearchSummary.Text = $"{count:N0} replacements in {result.Files.Count:N0} files" +
                (result.Canceled ? " · Canceled" : "") +
                (result.FailedFiles > 0 ? $" · {result.FailedFiles:N0} files could not be processed" : "");
            SetStatus(result.FirstError ?? (count > 0 ? "Replacements saved in Edited copies." : SearchSummary.Text),
                isError: result.FailedFiles > 0);
        }
        catch (Exception error) { SearchSummary.Text = "Replace could not finish."; SetStatus(error.Message, isError: true); }
        finally { EndOperation(); }
    }

    private async void SearchOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_searchSubmitted) await SearchWorkspaceAsync();
    }

    private async void SearchQuery_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SearchWorkspaceAsync();
    }

    private async Task SearchWorkspaceAsync()
    {
        if (_workspace is not { } workspace || _operation is not null || _saving || _navigating) return;
        var query = SearchQuery.Text;
        if (string.IsNullOrWhiteSpace(query))
        {
            SearchSummary.Text = "Enter the text you want to find.";
            return;
        }

        var matchCase = SearchMatchCase.IsChecked == true;
        var ignoreSpaces = SearchIgnoreSpaces.IsChecked == true;
        var includeBinary = SearchIncludeBinary.IsChecked == true;
        var includeFilenames = SearchIncludeFilenames.IsChecked == true;
        var options = new WorkspaceSearchOptions(matchCase, ignoreSpaces, includeBinary, includeFilenames, IncludeSourceFile: true);
        var files = _files;
        var draft = _dirty ? Editor.Text : null;
        var selectedFile = _document;
        _searchSubmitted = true;
        SearchResults.ItemsSource = null;
        SearchSummary.Text = includeBinary ? "Searching text, binary strings, installer scripts, and filenames…" : "Searching recovered text files…";
        using var operation = BeginOperation("Searching the workspace…");
        try
        {
            var result = await Task.Run(() => WorkspaceSearch.FindAsync(workspace, files, query, options, operation.Token, selectedFile, draft),
                operation.Token);
            var groups = new ListCollectionView(result.Hits.ToList());
            groups.GroupDescriptions.Add(new PropertyGroupDescription(nameof(WorkspaceSearchHit.File)));
            SearchResults.ItemsSource = groups;
            SearchResults.SelectedIndex = result.Hits.Count > 0 ? 0 : -1;
            SearchSummary.Text = result.FormatSummary(options);
            SetStatus("Workspace search complete.");
        }
        catch (OperationCanceledException) { SearchSummary.Text = "Search canceled."; SetStatus("Workspace search canceled."); }
        catch (Exception error) { SearchSummary.Text = "Search could not finish."; SetStatus(error.Message, isError: true); }
        finally { EndOperation(); }
    }

    private void SearchResults_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OpenMatchButton is not null) OpenMatchButton.IsEnabled = _operation is null && SearchResults.SelectedItem is WorkspaceSearchHit or WorkspaceReplacement;
    }

    private async void SearchResults_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await OpenSearchMatchAsync();
    }

    private async void SearchResults_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(SearchResults, source) is ListBoxItem item)
            await OpenSearchResultAsync(item.Content);
    }
    private async void OpenMatch_Click(object sender, RoutedEventArgs e) => await OpenSearchMatchAsync();

    private Task OpenSearchMatchAsync() => OpenSearchResultAsync(SearchResults.SelectedItem);

    private async Task OpenSearchResultAsync(object? result)
    {
        if (result is WorkspaceSearchHit hit)
            await NavigateAsync(hit.File, hit.Line, revealInTree: true, hit: hit);
        else if (result is WorkspaceReplacement changed)
            await NavigateAsync(changed.File, revealInTree: true);
    }

    private void RefreshLicenses()
    {
        if (_workspace is not { } workspace) return;
        _licenseComponents = LicenseCatalog.Group(workspace.Licenses);
        ShowLicenseScope();
    }

    private void LicenseScope_Changed(object sender, RoutedEventArgs e)
    {
        if (LicenseList is not null) ShowLicenseScope();
    }

    private void ShowLicenseScope()
    {
        if (_workspace is not { } workspace) return;
        var custom = CustomLicenses.IsChecked == true;
        var components = _licenseComponents.Where(component => component.IsApplication == custom).ToList();
        LicenseList.ItemsSource = components;
        var declared = workspace.Licenses.FirstOrDefault(finding => finding.Engine == "Package declaration" &&
            finding.RelativePath.Equals(_appManifest?.RelativePath, StringComparison.OrdinalIgnoreCase));
        AppLicense.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        AppDetailsPanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        AppLicense.Text = declared is null ? "App-wide license · Unknown" : $"App manifest declares {declared.Title}";
        ManifestButton.Visibility = custom && _appManifest is not null ? Visibility.Visible : Visibility.Collapsed;
        MainPageButton.Visibility = custom && _mainPage is not null ? Visibility.Visible : Visibility.Collapsed;
        LicenseSummary.Text = components.Count == 0
            ? custom ? _appManifest is null ? "The recovered files contain no identified app license."
                    : "The recovered app manifest has no license declaration. Bundled notices are listed under Third-party & other."
                : "No bundled notices found" + (_scanCompleted ? " by ScanCode." : " in the recovered files.")
            : $"{components.Count:N0} component groups · {components.SelectMany(component => component.Evidence).Select(finding => finding.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count():N0} evidence files";
        LicenseList.SelectedIndex = components.Count == 0 ? -1 : 0;
    }

    private void License_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var component = LicenseList.SelectedItem as LicenseComponent;
        FindingPanel.Visibility = component is null ? Visibility.Collapsed : Visibility.Visible;
        _componentCode = component?.SourceRoot is { } root && _workspace is not null
            ? LicenseCatalog.FindSource(_workspace, _files, root) : null;
        ComponentCodeButton.ToolTip = _componentCode?.RelativePath ?? "No recovered source file is linked to this component.";
        ComponentCodeButton.IsEnabled = _componentCode is not null && _operation is null;
        EvidenceList.ItemsSource = component?.Evidence;
        EvidenceList.SelectedIndex = component is null ? -1 : 0;
    }

    private void Evidence_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var finding = EvidenceList.SelectedItem as LicenseFinding;
        FindingSource.Text = finding is null ? "" : $"{finding.Engine} · line {finding.Line}";
        FindingText.Text = finding?.Evidence ?? "";
        var file = _files.FirstOrDefault(item => item.RelativePath.Equals(finding?.RelativePath, StringComparison.OrdinalIgnoreCase));
        FindingPath.Text = file is not null ? _workspace?.OriginalPath(file) ?? "" : "";
        FindingPath.ToolTip = FindingPath.Text;
        EvidenceButton.IsEnabled = file is not null && _operation is null;
    }

    private async void License_DoubleClick(object sender, MouseButtonEventArgs e) => await OpenEvidenceAsync();
    private async void Evidence_Click(object sender, RoutedEventArgs e) => await OpenEvidenceAsync();

    private async Task OpenEvidenceAsync()
    {
        if (_operation is not null || EvidenceList.SelectedItem is not LicenseFinding finding) return;
        var file = _files.FirstOrDefault(item => item.RelativePath.Equals(finding.RelativePath, StringComparison.OrdinalIgnoreCase));
        await OpenLinkedFileAsync(file, finding.Line);
    }

    private async void ComponentCode_Click(object sender, RoutedEventArgs e) => await OpenLinkedFileAsync(_componentCode);
    private async void AppCode_Click(object sender, RoutedEventArgs e) => await OpenLinkedFileAsync(_appCode);
    private async void Manifest_Click(object sender, RoutedEventArgs e) => await OpenLinkedFileAsync(_appManifest);
    private async void MainPage_Click(object sender, RoutedEventArgs e) => await OpenLinkedFileAsync(_mainPage);

    private async Task OpenLinkedFileAsync(WorkspaceFile? file, int? line = null)
    {
        if (file is not null) await NavigateAsync(file, line, revealInTree: true);
    }

    private async void Hex_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _hexPreview is null || _workspace is null || _document is null) return;
        if (_binaryViewMode == "hex")
        {
            _binaryViewMode = "summary";
            Editor.Text = _binarySummary;
        }
        else
        {
            if (_hexPreview.Length == 0)
            {
                var path = File.Exists(_workspace.OriginalPath(_document)) ? _workspace.CurrentPath(_document) : _workspace.Source;
                var preview = await Task.Run(() => AnalysisWorkspace.PreviewAsync(path));
                _hexPreview = preview.Text;
            }
            _binaryViewMode = "hex";
            Editor.Text = _hexPreview;
        }
        Editor.ScrollToHome();
        UpdateControls();
    }

    private async void Strings_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _workspace is null || _document is null) return;
        if (_binaryViewMode == "strings")
        {
            _binaryViewMode = "summary";
            Editor.Text = _binarySummary;
            Editor.ScrollToHome();
            UpdateControls();
            return;
        }
        var path = _document.RelativePath.Equals(Path.GetFileName(_workspace.Source), StringComparison.OrdinalIgnoreCase) &&
            !File.Exists(_workspace.OriginalPath(_document)) ? _workspace.Source : _workspace.CurrentPath(_document);
        using var operation = BeginOperation("Extracting printable strings…");
        try
        {
            _stringsPreview ??= await Task.Run(() => BinaryStrings.ReadStringsPreviewAsync(path, operation.Token), operation.Token);
            _binaryViewMode = "strings";
            Editor.Text = _stringsPreview;
            Editor.ScrollToHome();
            SetStatus("Showing ASCII and UTF-16LE strings.");
        }
        catch (OperationCanceledException) { SetStatus("String extraction canceled."); }
        catch (Exception error) { SetStatus("Could not read strings: " + error.Message, isError: true); }
        finally { EndOperation(); }
    }

    private async void Metadata_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _workspace is null || _document is null) return;
        if (_binaryViewMode == "metadata")
        {
            _binaryViewMode = "summary";
            Editor.Text = _binarySummary;
            Editor.ScrollToHome();
            UpdateControls();
            return;
        }
        var path = _document.RelativePath.Equals(Path.GetFileName(_workspace.Source), StringComparison.OrdinalIgnoreCase) &&
            !File.Exists(_workspace.OriginalPath(_document)) ? _workspace.Source : _workspace.CurrentPath(_document);
        _metadataPreview ??= await Task.Run(() => PeMetadataReader.FormatReport(path) ?? "No PE header metadata was found in this file.");
        _binaryViewMode = "metadata";
        Editor.Text = _metadataPreview;
        Editor.ScrollToHome();
        UpdateControls();
    }

    private void RefreshEngines()
    {
        var engines = Analyzer.ListEngines();
        var previousId = (EngineList.SelectedItem as EngineStatus)?.Manifest.Id;
        EngineList.ItemsSource = engines;
        if (previousId is not null)
            EngineList.SelectedItem = engines.FirstOrDefault(item => item.Manifest.Id == previousId);
        var installed = engines.Count(item => item.Installed);
        var missing = engines.Count(item => !item.Installed && item.CanInstall);
        EngineSummary.Text = missing > 0
            ? $"{installed} of {engines.Count} engines installed ({missing} ready to download). Click Install or Install missing to fetch from original sources."
            : $"{installed} of {engines.Count} engines installed. Select a file and click Run on file, or import a GitHub repo manifest.";
        UpdateEngineButton();
    }

    private void EngineList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateEngineButton();
    private void RefreshEngines_Click(object sender, RoutedEventArgs e) => RefreshEngines();

    private void UpdateEngineButton()
    {
        if (RunEngineButton is null) return;
        var idle = _operation is null && !_saving;
        var selected = EngineList.SelectedItem as EngineStatus;
        var engines = EngineList.ItemsSource as IReadOnlyList<EngineStatus>;
        var hasMissing = engines?.Any(item => !item.Installed && item.CanInstall) == true;

        RunEngineButton.IsEnabled = idle && _workspace is not null && selected is { Installed: true };
        if (InstallEngineButton is not null)
        {
            InstallEngineButton.IsEnabled = idle && selected is { CanInstall: true };
            InstallEngineButton.Content = selected is { Installed: true } ? "Reinstall" : "Install";
        }
        if (InstallMissingEnginesButton is not null)
            InstallMissingEnginesButton.IsEnabled = idle && hasMissing;
        if (OpenEngineSourceButton is not null)
            OpenEngineSourceButton.IsEnabled = !string.IsNullOrWhiteSpace(selected?.Manifest.Repository);
        if (RefreshEnginesButton is not null)
            RefreshEnginesButton.IsEnabled = idle;
        if (ImportEngineButton is not null)
            ImportEngineButton.IsEnabled = idle;
    }

    private async void InstallEngine_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || EngineList.SelectedItem is not EngineStatus engine || !engine.CanInstall) return;
        using var operation = BeginOperation($"Downloading {engine.Manifest.Name}…");
        var progress = new Progress<string>(message =>
        {
            if (ReferenceEquals(_operation, operation))
            {
                EngineSummary.Text = message;
                SetStatus(message);
            }
        });
        try
        {
            await Task.Run(() => _analyzer.InstallEngineAsync(engine.Manifest, progress, operation.Token), operation.Token);
            RefreshEngines();
            SetStatus($"{engine.Manifest.Name} installed from {engine.InstallSource}.");
        }
        catch (OperationCanceledException)
        {
            EngineSummary.Text = $"Canceled installing {engine.Manifest.Name}.";
            SetStatus($"Canceled installing {engine.Manifest.Name}.");
        }
        catch (Exception error)
        {
            EngineSummary.Text = $"Install failed: {error.Message}";
            SetStatus($"Could not install {engine.Manifest.Name}: {error.Message}", isError: true);
        }
        finally { EndOperation(); }
    }

    private async void InstallMissingEngines_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || EngineList.ItemsSource is not IReadOnlyList<EngineStatus> engines) return;
        var missingCount = engines.Count(item => !item.Installed && item.CanInstall);
        if (missingCount == 0) return;
        using var operation = BeginOperation($"Installing {missingCount} missing engine(s)…");
        var progress = new Progress<string>(message =>
        {
            if (ReferenceEquals(_operation, operation))
            {
                EngineSummary.Text = message;
                SetStatus(message);
            }
        });
        try
        {
            var (installed, errors) = await Task.Run(() => _analyzer.InstallMissingEnginesAsync(engines, progress, operation.Token), operation.Token);
            RefreshEngines();
            if (errors.Count == 0)
            {
                EngineSummary.Text = $"Installed {installed} engine(s) from their official sources.";
                SetStatus($"Installed {installed} missing engine(s).");
            }
            else
            {
                EngineSummary.Text = $"Installed {installed}; {errors.Count} failed: {errors[0]}";
                SetStatus($"Installed {installed}; {errors.Count} failed: {errors[0]}", isError: true);
            }
        }
        catch (OperationCanceledException)
        {
            RefreshEngines();
            EngineSummary.Text = "Batch engine download canceled.";
            SetStatus("Batch engine download canceled.");
        }
        catch (Exception error)
        {
            EngineSummary.Text = $"Batch install failed: {error.Message}";
            SetStatus("Batch install failed: " + error.Message, isError: true);
        }
        finally { EndOperation(); }
    }

    private void OpenEngineSource_Click(object sender, RoutedEventArgs e)
    {
        if (EngineList.SelectedItem is not EngineStatus engine) return;
        var url = engine.Manifest.Repository;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) { SetStatus("Could not open link: " + error.Message, isError: true); }
    }

    private async void RunEngine_Click(object sender, RoutedEventArgs e)
    {
        if (_workspace is not { } workspace || _operation is not null || EngineList.SelectedItem is not EngineStatus engine) return;
        using var operation = BeginOperation($"Running {engine.Manifest.Name}…");
        try
        {
            var targetFile = _document is not null && File.Exists(workspace.OriginalPath(_document)) ? _document : null;
            var output = await _analyzer.RunEngineAsync(workspace, targetFile, engine, operation.Token);
            FilterBox.Clear();
            RefreshWorkspace();
            await LoadAsync(output);
            SetStatus($"{engine.Manifest.Name} output saved in the file tree.");
        }
        catch (OperationCanceledException) { SetStatus($"{engine.Manifest.Name} canceled."); }
        catch (Exception error) { SetStatus($"{engine.Manifest.Name} failed: " + error.Message, isError: true); }
        finally { EndOperation(); }
    }

    private async void ImportEngine_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null) return;
        var repo = EngineRepoBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(repo))
        {
            EngineSummary.Text = "Enter owner/repo or a GitHub URL containing exeworkbench-engine.json.";
            return;
        }
        using var operation = BeginOperation("Checking GitHub repository for engine manifest…");
        try
        {
            var manifest = await EngineRegistry.ImportManifestFromGitHubAsync(repo, operation.Token);
            EngineRepoBox.Clear();
            RefreshEngines();
            SetStatus($"Imported engine manifest: {manifest.Name} ({manifest.Id}).");
        }
        catch (Exception error)
        {
            EngineSummary.Text = error.Message;
            SetStatus("Could not import engine manifest.", isError: true);
        }
        finally { EndOperation(); }
    }

    private void Report_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReportList.SelectedItem is AnalysisReport report) ReportText.Text = report.Text;
    }

    private CancellationTokenSource BeginOperation(string status)
    {
        _operation = new CancellationTokenSource();
        SetStatus(status);
        UpdateControls();
        return _operation;
    }

    private void EndOperation()
    {
        _operation = null;
        UpdateControls();
        ScheduleAutosave();
        CompletePendingClose();
    }

    private void CompletePendingClose()
    {
        if (_closePending && _operation is null && _licenseScan is null && !_saving)
        {
            _closePending = false;
            Dispatcher.InvokeAsync(Close);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _operation?.Cancel();
        SetStatus("Canceling…");
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        if (_operation is not null || _licenseScan is not null || _saving)
        {
            e.Cancel = true;
            _closePending = true;
            _operation?.Cancel();
            _licenseScan?.Cancel();
            return;
        }
        if (!_dirty) return;
        e.Cancel = true;
        if (!await ConfirmEditsAsync()) return;
        _allowClose = true;
        await Dispatcher.InvokeAsync(Close);
    }

    private void UpdateControls()
    {
        var available = _operation is null && !_saving;
        OpenButton.IsEnabled = DropOpenButton.IsEnabled = PasteButton.IsEnabled = available;
        FolderButton.IsEnabled = available && _workspace is not null;
        ExportButton.IsEnabled = available && _files.Count > 0;
        UpdateEditButtons();
        ScanButton.IsEnabled = _licenseScan is { } scan ? !scan.IsCancellationRequested : available && _files.Count > 0 && Analyzer.CanScanLicenses;
        ScanButton.Content = _licenseScan is null ? "Scan with ScanCode" : "Cancel scan";
        ScanStatus.Visibility = _licenseScan is null ? Visibility.Collapsed : Visibility.Visible;
        SearchButton.IsEnabled = available && _files.Count > 0;
        ReplaceAllButton.IsEnabled = available && _files.Count > 0;
        SearchMatchCase.IsEnabled = SearchIgnoreSpaces.IsEnabled = SearchIncludeBinary.IsEnabled = SearchIncludeFilenames.IsEnabled = available;
        OpenMatchButton.IsEnabled = available && SearchResults.SelectedItem is WorkspaceSearchHit or WorkspaceReplacement;
        ManifestButton.IsEnabled = available && _appManifest is not null;
        MainPageButton.IsEnabled = available && _mainPage is not null;
        ScanButton.ToolTip = _licenseScan is not null ? "Stop the background license scan" :
            Analyzer.CanScanLicenses ? "Match license text in the recovered files" : "Install the optional ScanCode Toolkit to enable this scan";
        FileTree.IsEnabled = available;
        EvidenceButton.IsEnabled = available && EvidenceList.SelectedItem is LicenseFinding;
        ComponentCodeButton.IsEnabled = available && _componentCode is not null;
        AppCodeButton.Visibility = _appCode is null ? Visibility.Collapsed : Visibility.Visible;
        AppCodeButton.IsEnabled = available && _appCode?.RelativePath != _document?.RelativePath;
        var isBinaryView = _hexPreview is not null;
        HexButton.Visibility = StringsButton.Visibility = MetadataButton.Visibility = isBinaryView ? Visibility.Visible : Visibility.Collapsed;
        HexButton.IsEnabled = StringsButton.IsEnabled = MetadataButton.IsEnabled = available;
        HexButton.Content = _binaryViewMode == "hex" ? "Hide hex" : "Show hex";
        StringsButton.Content = _binaryViewMode == "strings" ? "Hide strings" : "Show strings";
        MetadataButton.Content = _binaryViewMode == "metadata" ? "Hide metadata" : "Metadata";
        UpdateEngineButton();
        Editor.IsReadOnly = !available || _encoding is null;
        RecoverButton.Visibility = _workspace is not null && _document is not null &&
            File.Exists(_workspace.OriginalPath(_document)) && Analyzer.CanRecover(_workspace, _document)
            ? Visibility.Visible : Visibility.Collapsed;
        RecoverButton.IsEnabled = available;
        NativeButton.Visibility = _workspace is not null && Analyzer.CanDecompileNative(_workspace,
            _document is not null && File.Exists(_workspace.OriginalPath(_document)) ? _document : null)
            ? Visibility.Visible : Visibility.Collapsed;
        NativeButton.IsEnabled = available;
        FormatButton.Visibility = _document is not null && _document.Size <= 16 * 1024 * 1024 && Analyzer.CanFormat(_document.RelativePath)
            ? Visibility.Visible : Visibility.Collapsed;
        FormatButton.IsEnabled = available;
        CancelButton.Visibility = BusyBar.Visibility = _operation is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateDocumentLabel();
    }

    private void UpdateEditButtons()
    {
        var editable = _encoding is not null && _operation is null && !_saving;
        var manualSave = _dirty && _encoding is not null && (AutosaveCheckBox.IsChecked != true || _autosaveFailed);
        SaveButton.Visibility = manualSave ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.IsEnabled = editable && manualSave;
        UndoButton.IsEnabled = editable && Editor.CanUndo;
        RedoButton.IsEnabled = editable && Editor.CanRedo;
        AutosaveCheckBox.IsEnabled = !_saving;
    }

    private void UpdateDocumentLabel()
    {
        DocumentName.Text = _document is null ? "Editor" : Path.GetFileName(_document.RelativePath) + (_dirty ? "  •" : "");
        EditorMode.Text = _document is null ? "" : _hexPreview is not null ? "Compiled file" : _encoding is null ? "Read-only preview" :
            _workspace?.CurrentPath(_document) != _workspace?.OriginalPath(_document) ? "Editing copy" : "Workspace editor";
    }

    private void SetStatus(string text, bool isError = false)
    {
        StatusText.Text = text;
        StatusText.ToolTip = text;
        StatusText.Foreground = (Brush)FindResource(isError ? "ErrorBrush" : "MutedBrush");
    }
}

public sealed class FileNode(string name, FileNode? parent, WorkspaceFile? file) : INotifyPropertyChanged
{
    private bool _expanded;
    private bool _selected;
    public string Name { get; } = name;
    public FileNode? Parent { get; } = parent;
    public WorkspaceFile? File { get; } = file;
    public List<FileNode> Children { get; } = [];
    public string Icon => File is null ? "\uE8B7" : "\uE8A5";
    public event PropertyChangedEventHandler? PropertyChanged;
    public override string ToString() => Name;

    public bool Expanded { get => _expanded; set => Set(ref _expanded, value); }
    public bool Selected { get => _selected; set => Set(ref _selected, value); }

    private void Set(ref bool target, bool value, [CallerMemberName] string? name = null)
    {
        if (target == value) return;
        target = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    internal void Sort()
    {
        Children.Sort((left, right) => (left.File is null) == (right.File is null)
            ? StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name) : left.File is null ? -1 : 1);
        foreach (var child in Children) child.Sort();
    }
}
