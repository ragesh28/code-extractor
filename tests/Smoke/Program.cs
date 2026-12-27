using System.IO.Compression;
using System.Security.Cryptography;
using ExeWorkbench.Core;

if (args.FirstOrDefault() == "--packages")
{
    await TestPackagesAsync(args.Skip(1));
    return;
}

if (args.Length < 2) throw new ArgumentException("Provide a built fixture directory and a published single-file executable.");
var analyzer = new Analyzer();
var scratch = Directory.CreateTempSubdirectory("ExeWorkbench-Smoke-").FullName;
var workspaces = new List<AnalysisWorkspace>();
try
{
    var fixture = Path.Combine(args[0], "RecoveryFixture.exe");
    var msiFixture = await MsiFixture.CreateAsync(scratch, Path.ChangeExtension(fixture, ".dll"));
    var msi = await Open(msiFixture);
    Require(msi.Format == "Windows Installer (MSI)", "MSI format recognition");
    Require(msi.GetFiles().Any(file => file.RelativePath.EndsWith("Fixture\\RecoveryFixture.dll")),
        "MSI cabinet paths restored from File table (" + string.Join(", ", msi.GetFiles().Select(file => file.RelativePath)) + ")");
    Require(msi.Licenses.Any(finding => finding.RelativePath.Contains("Installer notices")), "MSI license dialog text extracted");

    var original = SHA256.HashData(await File.ReadAllBytesAsync(fixture));
    var managed = await Open(fixture);
    Require(managed.Format.Contains("companion DLL"), ".NET apphost recognition");
    Require(managed.Reports.Any(report => report.Name.StartsWith("REA · .NET metadata")), "REA managed metadata report");
    Require(managed.Reports.Any(report => report.Name == "Detect It Easy"), "Detect It Easy report");
    var source = Code(managed);
    var preview = await AnalysisWorkspace.PreviewAsync(managed.OriginalPath(source));
    Require(preview.Encoding is not null && preview.Text.Contains("CalculateTotal"), "ILSpy readable C#");
    Require(managed.Licenses.Any(finding => Path.GetFileName(finding.RelativePath) == "LICENSE.txt"), "bundled notice discovery");
    var copy = await managed.SaveCopyAsync(source, preview.Text + "\n// saved copy", preview.Encoding!);
    Require(copy == managed.CurrentPath(source) && (await File.ReadAllTextAsync(copy)).EndsWith("// saved copy"), "save editable copy");
    Require((await File.ReadAllTextAsync(managed.OriginalPath(source))) == preview.Text, "original recovered file preserved");
    var export = await managed.ExportAsync(scratch, CancellationToken.None);
    Require((await File.ReadAllTextAsync(Path.Combine(export, source.RelativePath))).EndsWith("// saved copy"), "edited export");
    var secondExport = await managed.ExportAsync(scratch, CancellationToken.None);
    Require(export != secondExport && Directory.Exists(export), "existing export preserved");
    Require(SHA256.HashData(await File.ReadAllBytesAsync(fixture)).SequenceEqual(original), "input EXE preserved");

    var dll = await Open(Path.ChangeExtension(fixture, ".dll"));
    Require(dll.Format == "Managed .NET assembly" && Code(dll).Size > 0, "managed PE directly");

    var bundle = await Open(args[1]);
    Require(bundle.Format == ".NET single-file bundle" && Code(bundle).Size > 0, "single-file .NET recovery");
    Require(bundle.GetFiles().Any(file => file.RelativePath.StartsWith("Bundled files")), "single-file payload tree");

    var zip = Path.Combine(scratch, "Package.zip");
    using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
    {
        archive.CreateEntryFromFile(Path.Combine(args[0], "LICENSE.txt"), "Docs/LICENSE.txt");
        archive.CreateEntryFromFile(Path.ChangeExtension(fixture, ".dll"), "Bin/RecoveryFixture.dll");
        archive.CreateEntry("../escape.txt");
        archive.CreateEntry("Empty.txt");
    }
    var package = await Open(zip);
    Require(package.GetFiles().Count == 3, "archive entries and unsafe path exclusion");
    Require(!File.Exists(Path.Combine(package.FilesRoot, "escape.txt")), "archive path containment");
    var module = package.GetFiles().Single(file => file.RelativePath.EndsWith("RecoveryFixture.dll"));
    Require(Analyzer.CanRecover(package, module), "installer .NET payload is recoverable");
    await analyzer.RecoverAsync(package, module, CancellationToken.None);
    Require((await File.ReadAllTextAsync(package.OriginalPath(Code(package)))).Contains("CalculateTotal"), "installer assembly C# recovery");
    var scanCount = await analyzer.ScanLicensesAsync(package, CancellationToken.None);
    Require(scanCount > 0 && package.Licenses.Any(finding => finding.Title == "MIT" && finding.Engine.StartsWith("ScanCode")), "ScanCode SPDX match");
    var largeText = Path.Combine(package.FilesRoot, "large.js");
    await File.WriteAllTextAsync(largeText, new string(' ', AnalysisWorkspace.EditorTextLimit) + "\nconst value = 'WorkspaceNeedle';\n");
    var searchDraft = Code(package);
    var search = await WorkspaceSearch.FindAsync(package, package.GetFiles(), "workspaceneedle", false,
        CancellationToken.None, searchDraft, "// WorkspaceNeedle");
    Require(search.MatchedFiles == 2 && search.Hits.Any(hit => hit.File.RelativePath == "large.js" && hit.Line == 2),
        "workspace search includes editor drafts and matches beyond the preview limit");
    var caseSensitive = await WorkspaceSearch.FindAsync(package, package.GetFiles(), "workspaceneedle", true, CancellationToken.None);
    Require(caseSensitive.MatchingLines == 0, "workspace search can match case");

    foreach (var installer in args.Skip(2))
    {
        var inspected = await Open(installer);
        Require(inspected.GetFiles().Count > 0, "installer payload extraction");
    }

    Console.WriteLine("All workspace smoke checks passed.");
}
finally
{
    foreach (var workspace in workspaces) Directory.Delete(workspace.Root, recursive: true);
    Directory.Delete(scratch, recursive: true);
}

async Task<AnalysisWorkspace> Open(string path)
{
    var workspace = await analyzer.AnalyzeAsync(path, null, CancellationToken.None);
    workspaces.Add(workspace);
    Console.WriteLine($"{Path.GetFileName(path)} | {workspace.Format} | {workspace.GetFiles().Count} files | {workspace.Reports.Count} reports");
    foreach (var note in workspace.Notes) Console.WriteLine("  " + note);
    return workspace;
}

static WorkspaceFile Code(AnalysisWorkspace workspace) => workspace.GetFiles().Single(file =>
    Path.GetFileName(file.RelativePath).Equals("Program.cs", StringComparison.OrdinalIgnoreCase));

static void Require(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException("Check failed: " + description);
    Console.WriteLine("  OK " + description);
}

static async Task TestPackagesAsync(IEnumerable<string> paths)
{
    var analyzer = new Analyzer();
    await Parallel.ForEachAsync(paths, new ParallelOptions { MaxDegreeOfParallelism = 2 }, async (path, cancellationToken) =>
    {
        var name = Path.GetFileName(path);
        Console.WriteLine($"Opening {name}");
        var workspace = await analyzer.AnalyzeAsync(path, null, cancellationToken);
        try
        {
            var files = workspace.GetFiles();
            Console.WriteLine($"{name} | {workspace.Format} | {files.Count} files | {workspace.Licenses.Count} license findings");
            foreach (var note in workspace.Notes) Console.WriteLine($"  {name} | {note}");
            Require(files.Count > 0, name + " opened");
            if (name.Equals("WorkbenchPyFixture.exe", StringComparison.OrdinalIgnoreCase))
                Require(workspace.Format == "PyInstaller package" &&
                    files.Any(file => file.RelativePath.EndsWith("fixture.marshal", StringComparison.OrdinalIgnoreCase)), "PyInstaller application bytecode extracted");
            if (name.StartsWith("final-round", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Antigravity", StringComparison.OrdinalIgnoreCase))
            {
                if (name.StartsWith("Antigravity IDE", StringComparison.OrdinalIgnoreCase))
                    Require(workspace.Format == "Inno Setup installer" &&
                        !workspace.Notes.Any(note => note.StartsWith("Inno Setup extraction", StringComparison.Ordinal)),
                        name + " finished Inno extraction");
                var script = files.FirstOrDefault(file => (file.RelativePath.Contains(".asar contents\\", StringComparison.OrdinalIgnoreCase) ||
                    file.RelativePath.Contains("\\resources\\app\\out\\", StringComparison.OrdinalIgnoreCase)) &&
                    file.RelativePath.EndsWith(".js", StringComparison.OrdinalIgnoreCase) &&
                    !file.RelativePath.Contains("\\node_modules\\", StringComparison.OrdinalIgnoreCase));
                Require(script is not null, name + " has packaged application JavaScript");
                Require(workspace.Licenses.Count > 0, name + " has license evidence");
                if (name.StartsWith("final-round", StringComparison.OrdinalIgnoreCase))
                {
                    Require(workspace.Reports.Any(report => report.Name == "REA · PE certificate table"), "REA handles the large Final Round installer");
                    var manifest = LicenseCatalog.FindAppManifest(files);
                    Require(manifest is not null, "the shipped application manifest is located");
                    var entry = LicenseCatalog.FindSource(workspace, files, Path.GetDirectoryName(manifest!.RelativePath)!);
                    Require(entry?.RelativePath.EndsWith(@"\out\main\index.mjs", StringComparison.OrdinalIgnoreCase) == true,
                        "App code follows the declared entry point");
                    Require(!workspace.Licenses.Any(finding => finding.RelativePath == manifest.RelativePath && finding.Engine == "Package declaration"),
                        "bundled runtime terms do not become an app-wide license");
                    var components = LicenseCatalog.Group(workspace.Licenses);
                    Require(components.Any(component => component.Name == "Electron") && components.Any(component => component.Name == "Chromium"),
                        "Electron and Chromium have their own evidence groups");
                    Require(components.Any(component => component.Name == "Electron" && !component.IsApplication &&
                            component.Evidence.Any(finding => finding.Title == "MIT")) &&
                        components.Any(component => component.Name == "Chromium" && !component.IsApplication &&
                            component.Evidence.Any(finding => finding.Title == "Multiple licenses")),
                        "third-party license summaries identify the runtime and bundled notices");
                    Require(components.Count < workspace.Licenses.Count &&
                        components.Any(component => component.Scope == "Bundled dependency" && component.SourceRoot is not null &&
                            LicenseCatalog.FindSource(workspace, files, component.SourceRoot) is not null),
                        "dependency evidence is grouped and links to recovered source");
                    var formatted = await analyzer.FormatAsync("fixture.js", "const x={hello:true};\n", cancellationToken);
                    Require(formatted.Contains("const x = { hello: true };"), "Prettier formats JavaScript");
                    var found = await WorkspaceSearch.FindAsync(workspace, files, "audio_detect.node", false, cancellationToken);
                    Require(found.Hits.Any(hit => hit.File.RelativePath.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase)),
                        "workspace search finds the native add-on reference in shipped JavaScript");
                    var addon = files.Single(file => Path.GetFileName(file.RelativePath).Equals("audio_detect.node", StringComparison.OrdinalIgnoreCase));
                    Require(Analyzer.CanDecompileNative(workspace, addon), "the extracted Node.js add-on has a native code action");
                    var recovered = await analyzer.DecompileNativeAsync(workspace, addon, cancellationToken);
                    Require((await File.ReadAllTextAsync(workspace.OriginalPath(recovered), cancellationToken)).Contains("/* Entry "),
                        "Ghidra exported pseudocode for the shipped Node.js add-on");
                }
            }
            if (name.StartsWith("VirtualBox", StringComparison.OrdinalIgnoreCase))
            {
                Require(files.Any(file => file.RelativePath.EndsWith("_amd64.msi", StringComparison.OrdinalIgnoreCase)), "VirtualBox embedded MSI");
                Require(files.Any(file => file.RelativePath.EndsWith("common.cab", StringComparison.OrdinalIgnoreCase)), "VirtualBox embedded CAB");
                Require(files.Any(file => file.RelativePath.Contains("common.cab contents\\", StringComparison.OrdinalIgnoreCase)), "VirtualBox CAB payload");
                Require(workspace.Licenses.Count > 0, "VirtualBox license evidence");
            }
            if (name.StartsWith("vlc", StringComparison.OrdinalIgnoreCase))
            {
                Require(workspace.Licenses.Any(finding => finding.RelativePath.EndsWith("COPYING.txt", StringComparison.OrdinalIgnoreCase)), "VLC copying terms");
                var exe = files.Single(file => file.RelativePath.Equals("Extracted files\\vlc.exe", StringComparison.OrdinalIgnoreCase));
                var pseudocode = await analyzer.DecompileNativeAsync(workspace, exe, cancellationToken);
                Require((await File.ReadAllTextAsync(workspace.OriginalPath(pseudocode), cancellationToken)).Contains("/* Entry "), "Ghidra exported VLC pseudocode");
            }
        }
        finally { Directory.Delete(workspace.Root, recursive: true); }
    });
}
