using System.Text.Json;

namespace ExeWorkbench.Core.Plugins;

public static class EngineRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static string UserEnginesRoot => Path.Combine(WorkspacePaths.LocalRoot, "Engines");
    private static string BuiltInCatalogPath => Path.Combine(ExternalTools.ScriptRoot, "engines.json");

    public static IReadOnlyList<EngineStatus> ListEngines()
    {
        var result = new Dictionary<string, EngineManifest>(StringComparer.OrdinalIgnoreCase);

        if (File.Exists(BuiltInCatalogPath))
        {
            try
            {
                var builtIns = JsonSerializer.Deserialize<EngineManifest[]>(File.ReadAllText(BuiltInCatalogPath), JsonOptions) ?? [];
                foreach (var item in builtIns)
                {
                    item.Validate();
                    result[item.Id] = item with { IsBuiltIn = true };
                }
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidDataException) { }
        }

        if (Directory.Exists(UserEnginesRoot))
        {
            foreach (var file in Directory.EnumerateFiles(UserEnginesRoot, "*.json"))
            {
                try
                {
                    var custom = JsonSerializer.Deserialize<EngineManifest>(File.ReadAllText(file), JsonOptions);
                    if (custom is null) continue;
                    custom.Validate();
                    result[custom.Id] = custom with { IsBuiltIn = false };
                }
                catch (Exception error) when (error is IOException or JsonException or InvalidDataException) { }
            }
        }

        return result.Values
            .OrderByDescending(m => m.IsBuiltIn)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(m =>
            {
                var resolved = ResolveExecutable(m);
                return new EngineStatus(m, resolved is not null, resolved);
            })
            .ToList();
    }

    public static IReadOnlyList<EngineStatus> ForFile(string path) =>
        ListEngines().Where(status => status.Manifest.SupportsFile(path)).ToList();

    public static EngineStatus? Find(string id) =>
        ListEngines().FirstOrDefault(status => status.Manifest.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public static EngineManifest SaveCustomManifest(EngineManifest manifest)
    {
        manifest.Validate();
        Directory.CreateDirectory(UserEnginesRoot);
        var destination = WorkspacePaths.Resolve(UserEnginesRoot, manifest.Id + ".json");
        var normalized = manifest with { IsBuiltIn = false };
        File.WriteAllText(destination, JsonSerializer.Serialize(normalized, JsonOptions));
        return normalized;
    }

    public static async Task<EngineManifest> ImportManifestFromGitHubAsync(string repoOrUrl, CancellationToken cancellationToken)
    {
        var repo = NormalizeGitHubRepo(repoOrUrl);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ExeWorkbench/2.8");

        string[] branches = ["main", "master"];
        string? lastError = null;
        foreach (var branch in branches)
        {
            var rawUrl = $"https://raw.githubusercontent.com/{repo}/{branch}/exeworkbench-engine.json";
            try
            {
                var json = await http.GetStringAsync(rawUrl, cancellationToken);
                if (json.Length > 256 * 1024) throw new InvalidDataException("Engine manifest exceeds 256 KiB limit.");
                var manifest = JsonSerializer.Deserialize<EngineManifest>(json, JsonOptions)
                    ?? throw new InvalidDataException("The manifest file was empty.");
                manifest.Validate();
                return SaveCustomManifest(manifest);
            }
            catch (HttpRequestException error)
            {
                lastError = error.Message;
            }
        }
        throw new InvalidDataException($"No exeworkbench-engine.json manifest was found in github.com/{repo}. Use Custom CLI Adapter instead. ({lastError})");
    }

    public static string NormalizeGitHubRepo(string input)
    {
        var trimmed = (input ?? "").Trim().TrimEnd('/');
        if (trimmed.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["https://github.com/".Length..];
        if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        var parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0].Contains("..") || parts[1].Contains(".."))
            throw new InvalidDataException("Enter a valid GitHub repository URL or owner/repo.");
        return $"{parts[0]}/{parts[1]}";
    }

    public static async Task<WorkspaceFile> RunAsync(EngineStatus engine, string inputPath, AnalysisWorkspace workspace,
        string? symbol, CancellationToken cancellationToken)
    {
        if (!engine.Installed || engine.ResolvedPath is not { } executable)
            throw new InvalidOperationException($"{engine.Manifest.Name} is not installed yet.");
        engine.Manifest.Validate();

        var workDir = Directory.CreateTempSubdirectory($"Workbench-{engine.Manifest.Id}-").FullName;
        var outputSpec = engine.Manifest.Output ?? new EngineOutputSpec();
        var outputPath = outputSpec.Mode == "directory"
            ? Path.Combine(workDir, "out")
            : Path.Combine(workDir, "result" + outputSpec.Extension);
        if (outputSpec.Mode == "directory") Directory.CreateDirectory(outputPath);

        try
        {
            var args = engine.Manifest.Args.Select(arg => arg
                .Replace("{input}", inputPath, StringComparison.Ordinal)
                .Replace("{output}", outputPath, StringComparison.Ordinal)
                .Replace("{workdir}", workDir, StringComparison.Ordinal)
                .Replace("{symbol}", symbol ?? "main", StringComparison.Ordinal)).ToArray();

            var timeout = TimeSpan.FromSeconds(engine.Manifest.TimeoutSeconds);
            var folder = Path.Combine(workspace.FilesRoot, "Engine outputs", engine.Manifest.Id);
            Directory.CreateDirectory(folder);
            var stem = Path.GetFileName(inputPath);

            var toolCommand = BuildCommand(engine.Manifest, executable, args, out var effectiveArgs);
            if (outputSpec.Mode == "directory")
            {
                var result = await ExternalTools.CaptureAsync(toolCommand, effectiveArgs, timeout, cancellationToken,
                    (int)Math.Min(engine.Manifest.MaxOutputBytes, 8 * 1024 * 1024));
                if (result.ExitCode != 0 && !Directory.EnumerateFiles(outputPath, "*", SearchOption.AllDirectories).Any())
                    throw new IOException(TrimDiagnostic(result));
                var copied = 0;
                WorkspaceFile? first = null;
                foreach (var generated in Directory.EnumerateFiles(outputPath, "*", SearchOption.AllDirectories).Take(5000))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relFromOut = Path.GetRelativePath(outputPath, generated);
                    var rel = Path.Combine("Engine outputs", engine.Manifest.Id, stem, relFromOut);
                    var dest = WorkspacePaths.Resolve(workspace.FilesRoot, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(generated, dest, overwrite: true);
                    first ??= new WorkspaceFile(rel, new FileInfo(dest).Length);
                    copied++;
                }
                if (first is null) throw new IOException($"{engine.Manifest.Name} produced no output files.");
                workspace.Reports.Add(new AnalysisReport($"{engine.Manifest.Name} · {stem}", $"Exported {copied:N0} files to Engine outputs/{engine.Manifest.Id}/{stem}."));
                return first;
            }
            else
            {
                var relative = Path.Combine("Engine outputs", engine.Manifest.Id, stem + outputSpec.Extension);
                var destination = WorkspacePaths.Resolve(workspace.FilesRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (outputSpec.Mode == "stdout")
                {
                    await using var file = WorkspacePaths.CreateFile(destination);
                    var result = await ExternalTools.RunAsync(toolCommand, effectiveArgs, file,
                        engine.Manifest.MaxOutputBytes, timeout, cancellationToken);
                    if (result.ExitCode != 0 && file.Length == 0)
                        throw new IOException(TrimDiagnostic(result));
                }
                else
                {
                    var result = await ExternalTools.CaptureAsync(toolCommand, effectiveArgs, timeout, cancellationToken,
                        (int)Math.Min(engine.Manifest.MaxOutputBytes, 8 * 1024 * 1024));
                    if (result.ExitCode != 0 || !File.Exists(outputPath))
                        throw new IOException(TrimDiagnostic(result));
                    File.Move(outputPath, destination, overwrite: true);
                }
                return new WorkspaceFile(relative, new FileInfo(destination).Length);
            }
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static string? FindBundledJava()
    {
        var root = Path.Combine(ExternalTools.ToolRoot, "java");
        if (Directory.Exists(root))
        {
            var found = Directory.EnumerateDirectories(root)
                .OrderDescending()
                .Select(folder => Path.Combine(folder, "bin", "java.exe"))
                .FirstOrDefault(File.Exists);
            if (found is not null) return found;
            var direct = Path.Combine(root, "bin", "java.exe");
            if (File.Exists(direct)) return direct;
        }
        return null;
    }

    private static ToolCommand BuildCommand(EngineManifest manifest, string executable, string[] args, out string[] effectiveArgs)
    {
        var ext = Path.GetExtension(executable);
        if (ext.Equals(".mjs", StringComparison.OrdinalIgnoreCase) || ext.Equals(".js", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".cjs", StringComparison.OrdinalIgnoreCase))
        {
            var node = ExternalTools.Node
                ?? throw new InvalidOperationException($"Node.js is required to run {manifest.Name}. Click Install on {manifest.Name} to download it.");
            effectiveArgs = [executable, .. args];
            return new ToolCommand(node.Executable);
        }

        if (manifest.Id.Equals("jadx", StringComparison.OrdinalIgnoreCase))
        {
            var java = FindBundledJava() ?? (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Where(Path.IsPathFullyQualified)
                .Select(dir => Path.Combine(dir, "java.exe"))
                .FirstOrDefault(File.Exists)
                ?? throw new InvalidOperationException("Java is required to run jadx. Click Install on jadx to download OpenJDK 25 automatically.");
            var jadxHome = Directory.GetParent(Path.GetDirectoryName(executable)!)!.FullName;
            var libGlob = Path.Combine(jadxHome, "lib", "*");
            effectiveArgs = ["-Djdk.util.zip.disableZip64ExtraFieldValidation=true", "-cp", libGlob, "jadx.cli.JadxCLI", .. args];
            return new ToolCommand(java);
        }

        effectiveArgs = args;
        return new ToolCommand(executable);
    }

    private static string? ResolveExecutable(EngineManifest manifest)
    {
        if (Path.IsPathRooted(manifest.Entrypoint) && File.Exists(manifest.Entrypoint))
            return manifest.Entrypoint;

        // Check built-in known locations under Tools/<folder>/.
        if (!string.IsNullOrWhiteSpace(manifest.FolderName))
        {
            var toolDir = Path.Combine(ExternalTools.ToolRoot, manifest.FolderName);
            var direct = Path.Combine(toolDir, manifest.Entrypoint);
            if (File.Exists(direct)) return direct;
            if (Directory.Exists(toolDir))
            {
                var nested = Directory.EnumerateDirectories(toolDir)
                    .OrderDescending()
                    .Select(dir => Path.Combine(dir, manifest.Entrypoint))
                    .FirstOrDefault(File.Exists);
                if (nested is not null) return nested;
            }
            if (manifest.Id.Equals("webcrack", StringComparison.OrdinalIgnoreCase))
            {
                var fallback = ResolveNpmBinJs(toolDir, "webcrack");
                if (fallback is not null) return fallback;
            }
        }

        // Check Tools/<id>/<entrypoint>.
        var idDir = Path.Combine(ExternalTools.ToolRoot, manifest.Id);
        var byId = Path.Combine(idDir, manifest.Entrypoint);
        if (File.Exists(byId)) return byId;

        // Fall back to PATH lookup.
        var fileName = manifest.ExecutableName ?? Path.GetFileName(manifest.Entrypoint);
        var pathEnv = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in pathEnv.Where(Path.IsPathFullyQualified))
        {
            var candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string? ResolveNpmBinJs(string toolDir, string packageName)
    {
        var pkgJson = Path.Combine(toolDir, "node_modules", packageName, "package.json");
        if (!File.Exists(pkgJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(pkgJson));
            if (!doc.RootElement.TryGetProperty("bin", out var bin)) return null;
            string? rel = bin.ValueKind == JsonValueKind.String
                ? bin.GetString()
                : bin.ValueKind == JsonValueKind.Object && bin.TryGetProperty(packageName, out var entry)
                    ? entry.GetString()
                    : null;
            if (string.IsNullOrWhiteSpace(rel)) return null;
            var full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(pkgJson)!, rel));
            return File.Exists(full) ? full : null;
        }
        catch (Exception error) when (error is IOException or JsonException) { return null; }
    }

    private static string TrimDiagnostic(ToolResult result)
    {
        var msg = (string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error).Trim();
        return msg.Length > 600 ? msg[^600..] : msg;
    }
}
