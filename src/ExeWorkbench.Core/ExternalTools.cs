using System.Diagnostics;
using System.Text;

namespace ExeWorkbench.Core;

internal record ToolCommand(string Executable, params string[] Prefix);
internal record ToolResult(int ExitCode, string Output, string Error);

internal static class ExternalTools
{
    internal static readonly string ToolRoot = Path.Combine(WorkspacePaths.LocalRoot, "Tools");
    internal static readonly string ScriptRoot = Path.Combine(AppContext.BaseDirectory, "EngineScripts");

    public static ToolCommand? SevenZip => Locate("7z.exe", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"));
    public static ToolCommand? DetectItEasy => Locate("diec.exe", Path.Combine(ToolRoot, "die", "diec.exe"));
    public static ToolCommand? Inno => Locate("innoextract.exe", Path.Combine(ToolRoot, "inno", "innoextract.exe"));
    public static ToolCommand? InnoUnpack => Locate("innounp.exe", Path.Combine(ToolRoot, "innounp", "innounp.exe"));
    public static ToolCommand? Python => Locate("python.exe", Path.Combine(ToolRoot, "python", "Scripts", "python.exe"));
    public static ToolCommand? Node => Locate("node.exe", Path.Combine(ToolRoot, "node", "node-v24.22.1-win-x64", "node.exe"));
    public static ToolCommand? ScanCode => Locate("scancode.exe", Path.Combine(ToolRoot, "scancode", "Scripts", "scancode.exe"));

    public static ToolCommand? Rea
    {
        get
        {
            var script = Path.Combine(ToolRoot, "rea", "node_modules", "rea-agents", "scripts", "rea.mjs");
            if (File.Exists(script) && Locate("node.exe", Path.Combine(ToolRoot, "node", "node-v24.22.1-win-x64", "node.exe")) is { } node)
                return new ToolCommand(node.Executable, script);
            return Locate("rea.exe");
        }
    }

    private static ToolCommand? Locate(string file, string? preferred = null)
    {
        if (File.Exists(preferred)) return new ToolCommand(preferred!);
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var folder in path.Where(Path.IsPathFullyQualified))
        {
            var candidate = Path.Combine(folder, file);
            if (File.Exists(candidate)) return new ToolCommand(candidate);
        }
        return null;
    }

    public static async Task<ToolResult> CaptureAsync(ToolCommand command, string[] arguments, TimeSpan timeout,
        CancellationToken cancellationToken, int outputLimit = 2 * 1024 * 1024)
    {
        using var output = new MemoryStream();
        var result = await RunAsync(command, arguments, output, outputLimit, timeout, cancellationToken);
        return result with { Output = Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length).TrimStart('\uFEFF') };
    }

    public static async Task<ToolResult> RunAsync(ToolCommand command, string[] arguments, Stream output,
        long outputLimit, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var start = new ProcessStartInfo(command.Executable)
        {
            WorkingDirectory = Path.GetDirectoryName(command.Executable)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in command.Prefix.Concat(arguments)) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException($"Could not start {Path.GetFileName(command.Executable)}.");
        process.StandardInput.Close();
        var error = DrainErrorAsync(process.StandardError, deadline.Token);
        try
        {
            await WorkspacePaths.CopyBoundedAsync(process.StandardOutput.BaseStream, output, outputLimit, deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            return new ToolResult(process.ExitCode, "", await error);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"{Path.GetFileName(command.Executable)} timed out.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
            try { await error; }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }
    }

    private static async Task<string> DrainErrorAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var error = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
            error.Append(buffer, 0, Math.Min(count, Math.Max(0, 16384 - error.Length)));
        return error.ToString().Trim();
    }
}
