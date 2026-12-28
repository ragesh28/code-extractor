namespace ExeWorkbench.Core;

internal static class NativeDecompiler
{
    private static string? FindTool(string directory, string relativePath)
    {
        var root = Path.Combine(ExternalTools.ToolRoot, directory);
        return Directory.Exists(root) ? Directory.EnumerateDirectories(root).OrderDescending()
            .Select(folder => Path.Combine(folder, relativePath)).FirstOrDefault(File.Exists) : null;
    }

    private static string? Java => FindTool("java", Path.Combine("bin", "java.exe"));
    private static string? Launcher => FindTool("ghidra", Path.Combine("Ghidra", "Framework", "Utility", "lib", "Utility.jar"));
    public static bool Available => Java is not null && Launcher is not null &&
        File.Exists(Path.Combine(ExternalTools.ScriptRoot, "ExportWorkbench.java"));

    public static async Task<WorkspaceFile> RunAsync(string source, AnalysisWorkspace workspace, CancellationToken cancellationToken)
    {
        if (Java is not { } java || Launcher is not { } launcher || !Available)
            throw new InvalidOperationException("Ghidra is unavailable. Run tools/Install-Engines.ps1 -Engine Ghidra.");
        var stage = Directory.CreateTempSubdirectory("Workbench-ghidra-").FullName;
        var output = Path.Combine(stage, "pseudocode.c");
        var indexOutput = Path.Combine(stage, "functions.json");
        try
        {
            var result = await ExternalTools.CaptureAsync(new ToolCommand(java),
                ["-Xmx2g", "-Xshare:off", "-Djava.awt.headless=true", "-Dfile.encoding=UTF-8",
                 "-Djavax.xml.accessExternalDTD=", "-Djavax.xml.accessExternalSchema=", "-Djavax.xml.accessExternalStylesheet=",
                 "--enable-native-access=ALL-UNNAMED", "--sun-misc-unsafe-memory-access=allow",
                 "-Djava.system.class.loader=ghidra.GhidraClassLoader", "-cp", launcher,
                 "ghidra.Ghidra", "ghidra.app.util.headless.AnalyzeHeadless",
                 stage, "Workbench", "-import", source, "-deleteProject", "-analysisTimeoutPerFile", "240", "-max-cpu", "4",
                 "-scriptPath", ExternalTools.ScriptRoot, "-postScript", "ExportWorkbench.java", output, "300", indexOutput],
                TimeSpan.FromMinutes(8), cancellationToken, outputLimit: 16 * 1024 * 1024);
            if (result.ExitCode != 0 || !File.Exists(output))
            {
                var reason = (result.Error.Length == 0 ? result.Output : result.Error).Trim();
                if (reason.Length > 800) reason = reason[^800..];
                throw new IOException("Ghidra did not produce pseudocode. " + reason);
            }
            var fileName = source.Equals(workspace.Source, StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileName(source) : Path.GetRelativePath(workspace.FilesRoot, source);
            var relative = Path.Combine("Native pseudocode", fileName + ".c");
            var destination = WorkspacePaths.Resolve(workspace.FilesRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Move(output, destination, overwrite: true);
            if (File.Exists(indexOutput))
            {
                var indexDestination = WorkspacePaths.Resolve(workspace.FilesRoot, Path.Combine("Native pseudocode", fileName + ".functions.json"));
                File.Move(indexOutput, indexDestination, overwrite: true);
            }
            return new WorkspaceFile(relative, new FileInfo(destination).Length);
        }
        finally { Directory.Delete(stage, recursive: true); }
    }
}
