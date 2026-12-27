using System.Globalization;
using System.Text.RegularExpressions;

namespace ExeWorkbench.Core;

internal static partial class PackageTools
{
    private static readonly string ElectronRoot = Path.Combine(ExternalTools.ToolRoot, "electron");
    private static readonly string ElectronScript = Path.Combine(ExternalTools.ScriptRoot, "electron.mjs");
    private static readonly string PythonScript = Path.Combine(ExternalTools.ScriptRoot, "packages.py");
    private static readonly string PyInstallerScript = Path.Combine(ExternalTools.ToolRoot, "python", "pyinstxtractor.py");
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromMinutes(3);
    private static readonly HashSet<string> NestedExtensions = new(StringComparer.OrdinalIgnoreCase) { ".7z", ".zip", ".cab", ".msi", ".asar" };
    private static readonly HashSet<string> FormatExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".js", ".cjs", ".mjs", ".jsx", ".ts", ".tsx", ".json", ".html", ".css" };

    private static bool ElectronAvailable => File.Exists(ElectronScript) &&
        File.Exists(Path.Combine(ElectronRoot, "node_modules", "@electron", "asar", "package.json")) && ExternalTools.Node is not null;

    public static bool CanFormat(string path) => ElectronAvailable && FormatExtensions.Contains(Path.GetExtension(path));

    public static async Task<string?> TryWrappedExecutableAsync(string source, AnalysisWorkspace workspace, string? detection,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (ExternalTools.Python is not { } python || !File.Exists(PythonScript)) return null;
        var embedded = Path.Combine(workspace.FilesRoot, "Embedded packages");
        var result = await ExternalTools.CaptureAsync(python, [PythonScript, "pe", source, embedded], ToolTimeout, cancellationToken);
        if (result.ExitCode != 0) workspace.Notes.Add("PE resource inspection: " + Diagnostic(result));
        if (Directory.Exists(embedded) && Directory.EnumerateFiles(embedded).Any()) return "Windows PE with embedded packages";

        if (detection?.Contains("PyInstaller", StringComparison.OrdinalIgnoreCase) != true || !File.Exists(PyInstallerScript)) return null;
        var output = Path.Combine(workspace.FilesRoot, "PyInstaller files");
        progress?.Report("Extracting PyInstaller package members…");
        result = await ExternalTools.CaptureAsync(python, [PythonScript, "pyinstaller", source, output, PyInstallerScript], ToolTimeout, cancellationToken);
        if (result.ExitCode != 0) workspace.Notes.Add("PyInstaller: " + Diagnostic(result));
        if (!Directory.Exists(output)) return null;
        workspace.Notes.Add("PyInstaller script entries are stored as marshaled Python bytecode. PYZ members are retained as archives.");
        return "PyInstaller package";
    }

    public static async Task ExpandNestedAsync(AnalysisWorkspace workspace, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var files = workspace.GetFiles();
        var pending = new Queue<(string Path, int Depth)>(files.Where(file => IsNested(file.RelativePath))
            .Select(file => (workspace.OriginalPath(file), 1)));
        long total = files.Sum(file => file.Size);
        int count = files.Count;
        int attempts = 0;
        while (pending.TryDequeue(out var member))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++attempts > 32 || total >= 3L * 1024 * 1024 * 1024 || count >= 65000)
            {
                workspace.Notes.Add("Remaining nested packages were skipped after reaching the workspace extraction budget.");
                return;
            }
            var output = member.Path + " contents";
            try
            {
                if (Path.GetExtension(member.Path).Equals(".asar", StringComparison.OrdinalIgnoreCase))
                {
                    progress?.Report("Unpacking " + Path.GetFileName(member.Path) + " with Electron ASAR…");
                    var result = await ExtractAsarAsync(member.Path, output, cancellationToken);
                    workspace.Reports.Add(new AnalysisReport("Electron ASAR · " + Path.GetFileName(member.Path), result));
                }
                else await InstallerReader.ExtractAsync(member.Path, output, workspace, progress, cancellationToken);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
            { workspace.Notes.Add($"Nested package {Path.GetFileName(member.Path)}: {error.Message}"); }

            if (!Directory.Exists(output)) continue;
            foreach (var file in Directory.EnumerateFiles(output, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint
            }))
            {
                count++;
                total += new FileInfo(file).Length;
                if (member.Depth < 4 && IsNested(file)) pending.Enqueue((file, member.Depth + 1));
            }
        }
    }

    private static bool IsNested(string path) => NestedExtensions.Contains(Path.GetExtension(path)) &&
        !path.Split(Path.DirectorySeparatorChar).Any(part => part.Equals("node_modules", StringComparison.OrdinalIgnoreCase));

    public static async Task<string> ExtractAsarAsync(string source, string output, CancellationToken cancellationToken)
    {
        if (!ElectronAvailable || ExternalTools.Node is not { } node)
            throw new InvalidOperationException("The Electron tools are unavailable. Run tools/Install-Engines.ps1 -Engine Electron.");
        var result = await ExternalTools.CaptureAsync(node, [ElectronScript, ElectronRoot, "extract", source, output],
            ToolTimeout, cancellationToken);
        if (result.ExitCode != 0) throw new IOException(Diagnostic(result));
        return result.Output.Trim();
    }

    public static async Task<string> FormatAsync(string source, string text, CancellationToken cancellationToken)
    {
        if (!CanFormat(source) || ExternalTools.Node is not { } node)
            throw new InvalidOperationException("Prettier is unavailable for this file.");
        var temporary = Directory.CreateTempSubdirectory("Workbench-format-").FullName;
        try
        {
            var input = Path.Combine(temporary, "input" + Path.GetExtension(source));
            var output = Path.Combine(temporary, "formatted.txt");
            await File.WriteAllTextAsync(input, text, cancellationToken);
            var result = await ExternalTools.CaptureAsync(node, [ElectronScript, ElectronRoot, "format", input, output],
                TimeSpan.FromSeconds(35), cancellationToken);
            if (result.ExitCode != 0) throw new IOException(Diagnostic(result));
            return await File.ReadAllTextAsync(output, cancellationToken);
        }
        finally { Directory.Delete(temporary, recursive: true); }
    }

    public static async Task<bool> TryInnoUnpackAsync(string source, string root, AnalysisWorkspace workspace,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (ExternalTools.InnoUnpack is not { } unpack) return false;
        var result = await ExternalTools.CaptureAsync(unpack, ["-v", "-m", "-b", "-o", "-u", "-n", source],
            TimeSpan.FromSeconds(35), cancellationToken, outputLimit: 12 * 1024 * 1024);
        if (result.ExitCode != 0 || !result.Output.Contains("Inno Setup version detected:", StringComparison.Ordinal)) return false;

        long total = 0;
        var count = 0;
        foreach (var line in result.Output.Split('\n'))
        {
            var match = InnoFileRow().Match(line.TrimEnd('\r'));
            if (!match.Success) continue;
            var size = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            if (++count > 50000 || size > InstallerReader.MaximumFileSize ||
                (total += size) > 2L * 1024 * 1024 * 1024)
                throw new InvalidDataException("The Inno Setup file list exceeds the extraction budget.");
            _ = WorkspacePaths.Resolve(root, match.Groups[2].Value);
        }
        if (count == 0) return false;

        progress?.Report($"Extracting {count:N0} Inno Setup files…");
        Directory.CreateDirectory(root);
        var timeout = count > 10000 ? TimeSpan.FromMinutes(6) : ToolTimeout;
        try
        {
            result = await ExternalTools.CaptureAsync(unpack, ["-x", "-m", "-b", "-o", "-u", "-n", "-y", "-q", "-d" + root, source],
                timeout, cancellationToken, outputLimit: 12 * 1024 * 1024);
            if (result.ExitCode != 0) workspace.Notes.Add("Inno Setup extraction: " + Diagnostic(result));
        }
        catch (TimeoutException)
        {
            workspace.Notes.Add($"Inno Setup extraction reached the {timeout.TotalMinutes:0}-minute limit. Files extracted before the timeout are available.");
        }
        return true;
    }

    private static string Diagnostic(ToolResult result)
    {
        var message = string.IsNullOrWhiteSpace(result.Error) ? result.Output.Trim() : result.Error;
        return message.Length > 400 ? message[..400] + "…" : message;
    }

    [GeneratedRegex(@"^\s*(\d+)\s+\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}(?::\d{2})?\s+(.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex InnoFileRow();
}
