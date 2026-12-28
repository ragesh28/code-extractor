using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;

using ExeWorkbench.Core.Plugins;

namespace ExeWorkbench.Core;

public sealed class Analyzer
{
    private static readonly HashSet<string> InputTypes = new(StringComparer.OrdinalIgnoreCase)
    { ".exe", ".dll", ".node", ".msi", ".zip", ".cab", ".7z", ".asar", ".apk", ".dex", ".jar", ".pyc", ".marshal" };

    public static bool CanScanLicenses => ExternalTools.ScanCode is not null;
    public static IReadOnlyList<EngineStatus> ListEngines() => EngineRegistry.ListEngines();
    public static IReadOnlyList<EngineStatus> EnginesFor(string path) => EngineRegistry.ForFile(path);

    public async Task<AnalysisWorkspace> AnalyzeAsync(string source, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        source = Path.GetFullPath(source);
        if (!InputTypes.Contains(Path.GetExtension(source)))
            throw new ArgumentException("Choose a Windows EXE, DLL, NODE, MSI, ZIP, CAB, 7Z, ASAR, APK, DEX, JAR, PYC, or MARSHAL file.", nameof(source));
        if (!File.Exists(source)) throw new FileNotFoundException("The selected file is unavailable.", source);

        progress?.Report("Checking for a saved workspace…");
        await using var sourceLock = File.OpenRead(source);
        var sourceSize = sourceLock.Length;
        var fingerprint = Convert.ToHexStringLower(await SHA256.HashDataAsync(sourceLock, cancellationToken));
        var companion = ManagedReader.FindCompanion(source);
        var companionFingerprint = companion is null ? null : await WorkspaceHistory.HashAsync(companion, cancellationToken);
        if (companion is null || companionFingerprint is not null)
        {
            var previous = await WorkspaceHistory.ReopenAsync(source, fingerprint, companionFingerprint, sourceSize, cancellationToken);
            if (previous is not null)
            {
                if (!Directory.Exists(Path.Combine(previous.FilesRoot, "Installer script")))
                {
                    var recoveredScripts = await NsisHeaderReader.ExtractAllAsync(source, previous, cancellationToken);
                    if (recoveredScripts > 0)
                        previous.Notes.Add($"Extracted {recoveredScripts} NSIS installer script string table(s) for search.");
                }
                return previous;
            }
        }

        var workspace = new AnalysisWorkspace(source, WorkspacePaths.NewWorkspace());
        Directory.CreateDirectory(workspace.FilesRoot);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report("Reading the file…");
            workspace.SourceSize = sourceSize;
            workspace.Fingerprint = fingerprint;
            var architecture = ManagedReader.GetPeArchitecture(source);
            string? assembly = null;
            var detection = ExternalTools.DetectItEasy is { } die
                ? ToolReportAsync("Detect It Easy", die, ["--json", source], cancellationToken)
                : Task.FromResult<(string, string?, string?)>(("Detect It Easy", null, null));

            if (architecture is not null && ManagedReader.IsAssembly(source))
            {
                workspace.Format = "Managed .NET assembly";
                assembly = source;
            }
            else if (architecture is not null)
            {
                try
                {
                    progress?.Report("Checking for a .NET application bundle…");
                    var bundle = await ManagedReader.ExtractBundleAsync(source, workspace, cancellationToken);
                    if (bundle is not null)
                    {
                        workspace.Format = ".NET single-file bundle";
                        assembly = bundle.AssemblyPath;
                    }
                }
                catch (Exception error) when (IsToolFailure(error) || error is BadImageFormatException or ArgumentException)
                { workspace.Notes.Add("Could not read the .NET bundle: " + error.Message); }

                if (workspace.Format == "Unrecognized" && companion is not null)
                {
                    workspace.Format = ".NET launcher with companion DLL";
                    assembly = companion;
                }
            }

            if (assembly is not null)
            {
                progress?.Report("Recovering C# with ILSpy…");
                try { ManagedReader.Decompile(assembly, workspace, cancellationToken); }
                catch (Exception error) when (error is not OperationCanceledException)
                { workspace.Notes.Add("ILSpy could not recover a project: " + error.Message); }
                await ManagedReader.CopySidecarsAsync(source, workspace, cancellationToken);
            }
            else if (workspace.Format == "Unrecognized")
            {
                progress?.Report("Checking installer and archive formats…");
                try
                {
                    var ext = Path.GetExtension(source);
                    if (ext.Equals(".asar", StringComparison.OrdinalIgnoreCase))
                    {
                        var report = await PackageTools.ExtractAsarAsync(source, Path.Combine(workspace.FilesRoot, "Electron files"), cancellationToken);
                        workspace.Reports.Add(new AnalysisReport("Electron ASAR", report));
                        workspace.Format = "Electron ASAR package";
                    }
                    else if (ext.Equals(".pyc", StringComparison.OrdinalIgnoreCase) || ext.Equals(".marshal", StringComparison.OrdinalIgnoreCase))
                    {
                        workspace.Format = "Python bytecode";
                        var copied = WorkspacePaths.Resolve(workspace.FilesRoot, Path.GetFileName(source));
                        File.Copy(source, copied, overwrite: true);
                        workspace.Notes.Add("Select Engines → Decompyle++ (pycdc) to decompile Python bytecode into .py source.");
                    }
                    else if (ext.Equals(".apk", StringComparison.OrdinalIgnoreCase) || ext.Equals(".dex", StringComparison.OrdinalIgnoreCase) ||
                             ext.Equals(".jar", StringComparison.OrdinalIgnoreCase))
                    {
                        workspace.Format = ext.Equals(".jar", StringComparison.OrdinalIgnoreCase) ? "Java JAR archive" : "Android package";
                        var copied = WorkspacePaths.Resolve(workspace.FilesRoot, Path.GetFileName(source));
                        File.Copy(source, copied, overwrite: true);
                        if (EngineRegistry.Find("jadx") is { Installed: true } jadx)
                        {
                            progress?.Report("Decompiling with jadx…");
                            await EngineRegistry.RunAsync(jadx, source, workspace, null, cancellationToken);
                        }
                        else workspace.Notes.Add("Install jadx (Engines tab or tools/Install-Engines.ps1 -Engine Jadx) to decompile to Java source.");
                    }
                    else
                    {
                        workspace.Format = await InstallerReader.ExtractAsync(source, workspace, progress, cancellationToken)
                            ?? (architecture is null ? "Unrecognized format" : "Windows PE executable");
                    }
                    if (workspace.Format == "Windows PE executable")
                    {
                        var detected = await detection;
                        workspace.Format = await PackageTools.TryWrappedExecutableAsync(source, workspace, detected.Item2, progress, cancellationToken)
                            ?? "Windows PE executable";
                        if (workspace.Format == "Windows PE executable")
                            workspace.Notes.Add("Select Native code to generate C-like pseudocode with Ghidra, or use Engines for Rizin / GoReSym.");
                    }
                }
                catch (Exception error) when (IsToolFailure(error) || error is InvalidOperationException)
                { workspace.Notes.Add("Could not complete installer extraction: " + error.Message); }
            }

            await PackageTools.ExpandNestedAsync(workspace, progress, cancellationToken);
            progress?.Report("Extracting installer script headers…");
            var nsisScripts = await NsisHeaderReader.ExtractAllAsync(source, workspace, cancellationToken);
            if (nsisScripts > 0)
                workspace.Notes.Add($"Extracted {nsisScripts} NSIS installer script string table(s) for search.");

            progress?.Report("Collecting metadata and license evidence…");
            var metadataTask = ToolReportsAsync(source, assembly, architecture is not null, cancellationToken);
            var noticesTask = LicenseInspector.FindNoticesAsync(workspace, cancellationToken);
            await Task.WhenAll(metadataTask, noticesTask);
            var summary = new List<string>
            {
                $"File: {Path.GetFileName(source)}", $"Format: {workspace.Format}", $"Size: {workspace.SourceSize:N0} bytes",
                $"SHA-256: {workspace.Fingerprint}"
            };
            if (architecture is not null)
            {
                summary.Add($"PE architecture: {architecture}");
                var version = FileVersionInfo.GetVersionInfo(source);
                if (!string.IsNullOrWhiteSpace(version.FileDescription)) summary.Add($"Description: {version.FileDescription}");
                if (!string.IsNullOrWhiteSpace(version.CompanyName)) summary.Add($"Company (version resource): {version.CompanyName}");
                if (!string.IsNullOrWhiteSpace(version.FileVersion)) summary.Add($"File version: {version.FileVersion}");
            }
            workspace.Reports.Insert(0, new AnalysisReport("File summary", string.Join(Environment.NewLine, summary)));
            if (architecture is not null && PeMetadataReader.FormatReport(source) is { } peMetadata)
                workspace.Reports.Insert(1, new AnalysisReport("PE metadata (built-in)", peMetadata));
            var identification = await detection;
            if (identification.Item2 is { } identified) workspace.Reports.Add(new AnalysisReport(identification.Item1, identified));
            if (identification.Item3 is { } identificationError) workspace.Notes.Add(identificationError);
            foreach (var (name, report, note) in await metadataTask)
            {
                if (report is not null) workspace.Reports.Add(new AnalysisReport(name, report));
                if (note is not null) workspace.Notes.Add(note);
            }
            workspace.Licenses.AddRange(await noticesTask);
            try
            {
                await WorkspaceHistory.RestoreLegacyEditsAsync(workspace, cancellationToken);
                if (companion is null || companionFingerprint is not null)
                    await WorkspaceHistory.SaveAsync(workspace, companionFingerprint, cancellationToken);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            { workspace.Notes.Add("Saved workspace history: " + error.Message); }
            return workspace;
        }
        catch
        {
            try { Directory.Delete(workspace.Root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public Task<WorkspaceFile> RunEngineAsync(AnalysisWorkspace workspace, WorkspaceFile? file, EngineStatus engine,
        CancellationToken cancellationToken, string? symbol = null) =>
        engine.Manifest.Id.Equals("ghidra", StringComparison.OrdinalIgnoreCase)
            ? NativeDecompiler.RunAsync(file is null ? workspace.Source : workspace.OriginalPath(file), workspace, cancellationToken)
            : EngineRegistry.RunAsync(engine, file is null ? workspace.Source : workspace.OriginalPath(file), workspace, symbol, cancellationToken);

    public Task InstallEngineAsync(EngineManifest manifest, IProgress<string>? progress, CancellationToken cancellationToken) =>
        EngineInstaller.InstallAsync(manifest, progress, cancellationToken);

    public Task<(int Installed, IReadOnlyList<string> Errors)> InstallMissingEnginesAsync(
        IReadOnlyList<EngineStatus> engines, IProgress<string>? progress, CancellationToken cancellationToken) =>
        EngineInstaller.InstallMissingAsync(engines, progress, cancellationToken);

    public static bool CanDecompileNative(AnalysisWorkspace workspace, WorkspaceFile? file)
    {
        var path = file is null ? workspace.Source : workspace.OriginalPath(file);
        if (!NativeDecompiler.Available || !IsWindowsBinaryPath(path)) return false;
        if (file is null && workspace.Format != "Windows PE executable") return false;
        try { return ManagedReader.GetPeArchitecture(path) is not null && !ManagedReader.IsAssembly(path) && ManagedReader.FindCompanion(path) is null; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static bool IsWindowsBinaryPath(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".dll" or ".exe" or ".node";

    public Task<WorkspaceFile> DecompileNativeAsync(AnalysisWorkspace workspace, WorkspaceFile? file, CancellationToken cancellationToken) =>
        NativeDecompiler.RunAsync(file is null ? workspace.Source : workspace.OriginalPath(file), workspace, cancellationToken);

    public static bool CanFormat(string path) => PackageTools.CanFormat(path);

    public Task<string> FormatAsync(string path, string text, CancellationToken cancellationToken) =>
        PackageTools.FormatAsync(path, text, cancellationToken);

    public static bool CanRecover(AnalysisWorkspace workspace, WorkspaceFile file)
    {
        var path = workspace.OriginalPath(file);
        if (!Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
            !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        try { return ManagedReader.IsAssembly(path) || ManagedReader.FindCompanion(path) is not null; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public async Task RecoverAsync(AnalysisWorkspace workspace, WorkspaceFile file, CancellationToken cancellationToken)
    {
        var original = workspace.OriginalPath(file);
        var assembly = ManagedReader.IsAssembly(original) ? original : ManagedReader.FindCompanion(original)
            ?? throw new InvalidDataException("A managed assembly was not found for this file.");
        ManagedReader.Decompile(assembly, workspace, cancellationToken);
        MergeLicenses(workspace, await LicenseInspector.FindNoticesAsync(workspace, cancellationToken));
    }

    public async Task<int> ScanLicensesAsync(AnalysisWorkspace workspace, CancellationToken cancellationToken)
    {
        var scan = await ReadLicenseScanAsync(workspace, cancellationToken);
        return ApplyLicenseScan(workspace, scan);
    }

    public Task<(IReadOnlyList<LicenseFinding> Findings, bool IsPartial)> ReadLicenseScanAsync(
        AnalysisWorkspace workspace, CancellationToken cancellationToken) => LicenseInspector.ScanAsync(workspace, cancellationToken);

    public static int ApplyLicenseScan(AnalysisWorkspace workspace, (IReadOnlyList<LicenseFinding> Findings, bool IsPartial) scan)
    {
        workspace.Licenses.RemoveAll(finding => finding.Engine.StartsWith("ScanCode", StringComparison.Ordinal));
        MergeLicenses(workspace, scan.Findings);
        if (scan.IsPartial) workspace.Notes.Add("ScanCode returned a partial report. Some files could not be analyzed.");
        return scan.Findings.Count;
    }

    private static void MergeLicenses(AnalysisWorkspace workspace, IReadOnlyList<LicenseFinding> findings)
    {
        workspace.Licenses.AddRange(findings.Except(workspace.Licenses));
    }

    private static Task<(string Name, string? Report, string? Note)[]> ToolReportsAsync(string path, string? assembly, bool isPe,
        CancellationToken cancellationToken)
    {
        var jobs = new List<Task<(string, string?, string?)>>();
        if (ExternalTools.Rea is { } rea)
        {
            if (assembly is not null)
                jobs.Add(ToolReportAsync("REA · .NET metadata", rea, ["inspect-managed-artifact", assembly, "--format", "json"], cancellationToken));
            if (isPe)
                jobs.Add(ToolReportAsync("REA · PE certificate table", rea,
                    ["inspect-pe-certificates", path, "--max-file-bytes", "536870912", "--format", "json"], cancellationToken));
            if (!isPe && !Path.GetExtension(path).Equals(".msi", StringComparison.OrdinalIgnoreCase))
                jobs.Add(ToolReportAsync("REA · artifact metadata", rea, ["inspect-artifact", path, "--format", "json"], cancellationToken));
        }
        else jobs.Add(Task.FromResult<(string, string?, string?)>(("REA", null, "REA is unavailable. Run tools/Install-Engines.ps1 -Engine REA to add its metadata reports.")));
        return Task.WhenAll(jobs);
    }

    private static async Task<(string, string?, string?)> ToolReportAsync(string name, ToolCommand command, string[] arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExternalTools.CaptureAsync(command, arguments, TimeSpan.FromSeconds(35), cancellationToken);
            if (result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Output)) return (name, result.Output.Trim(), null);
            var diagnostic = string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error;
            if (diagnostic.Length > 280) diagnostic = diagnostic[..280] + "…";
            return (name, null, $"{name} did not return a report. {diagnostic.Trim()}");
        }
        catch (Exception error) when (IsToolFailure(error)) { return (name, null, $"{name}: {error.Message}"); }
    }

    private static bool IsToolFailure(Exception error) => error is IOException or InvalidDataException or TimeoutException or Win32Exception or UnauthorizedAccessException;
}
