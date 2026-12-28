using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace ExeWorkbench.Core.Plugins;

public static class EngineInstaller
{
    private const string NodeVersion = "24.22.1";
    private const string OpenJdkRepo = "adoptium/temurin25-binaries";
    private const string OpenJdkTag = "jdk-25.0.5.1+2";
    private const string OpenJdkAsset = "OpenJDK25U-jdk_x64_windows_hotspot_25.0.5.1_2.zip";
    private const string OpenJdkSha256 = "849d380ab0a64d9098e7d3a2de28beb73841c3b255c8284f019ccd8748c5eb5b";
    private const long MaxDownloadBytes = 1024L * 1024 * 1024;
    private const int MaxZipEntries = 100_000;

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ExeWorkbench/2.8.1");
        return client;
    }

    public static bool CanInstall(EngineManifest manifest) =>
        manifest.Install is { Type: "github-release-zip" or "github-release-file" or "npm-package" };

    public static async Task InstallAsync(EngineManifest manifest, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        manifest.Validate();
        var spec = manifest.Install
            ?? throw new InvalidOperationException($"{manifest.Name} does not declare an automatic download source.");

        var folder = manifest.FolderName ?? manifest.Id;
        var destination = WorkspacePaths.Resolve(ExternalTools.ToolRoot, folder);
        Directory.CreateDirectory(ExternalTools.ToolRoot);

        // Ensure companion runtimes when required.
        if (spec.Type == "npm-package")
            await EnsureNodeAsync(progress, cancellationToken);
        if (manifest.Id is "ghidra" or "jadx")
            await EnsureJavaAsync(progress, cancellationToken);

        switch (spec.Type)
        {
            case "github-release-zip":
                await InstallGitHubZipAsync(manifest.Name, spec, destination, progress, cancellationToken);
                break;
            case "github-release-file":
                await InstallGitHubFileAsync(manifest.Name, spec, destination, progress, cancellationToken);
                break;
            case "npm-package":
                await InstallNpmPackageAsync(manifest.Name, spec.Package!, destination, progress, cancellationToken);
                break;
            default:
                throw new NotSupportedException($"Install type '{spec.Type}' is not supported.");
        }

        progress?.Report($"Installed {manifest.Name}.");
    }

    public static async Task<(int Installed, IReadOnlyList<string> Errors)> InstallMissingAsync(
        IReadOnlyList<EngineStatus> engines, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var missing = engines.Where(status => !status.Installed && CanInstall(status.Manifest)).ToList();
        var count = 0;
        var errors = new List<string>();
        foreach (var engine in missing)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await InstallAsync(engine.Manifest, progress, cancellationToken);
                count++;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                errors.Add($"{engine.Manifest.Name}: {error.Message}");
            }
        }
        return (count, errors);
    }

    private static async Task InstallGitHubZipAsync(string label, EngineInstallSpec spec, string destination,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var (url, expectedSha) = await ResolveGitHubAssetAsync(spec, cancellationToken);
        var stagingZip = Path.Combine(ExternalTools.ToolRoot, $".download-{Guid.NewGuid():N}.zip");
        try
        {
            await DownloadVerifiedAsync(label, url, stagingZip, expectedSha, progress, cancellationToken);
            progress?.Report($"Extracting {label}…");
            ExtractZipSafely(stagingZip, destination, cancellationToken);
        }
        finally
        {
            TryDeleteFile(stagingZip);
        }
    }

    private static async Task InstallGitHubFileAsync(string label, EngineInstallSpec spec, string destination,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var (url, expectedSha) = await ResolveGitHubAssetAsync(spec, cancellationToken);
        var safeFileName = Path.GetFileName(spec.Asset!);
        if (string.IsNullOrWhiteSpace(safeFileName) || safeFileName is "." or "..")
            throw new InvalidDataException($"Unsafe asset filename: {spec.Asset}");

        Directory.CreateDirectory(destination);
        var tempFile = Path.Combine(destination, $".{safeFileName}.{Guid.NewGuid():N}.tmp");
        var target = Path.Combine(destination, safeFileName);
        try
        {
            await DownloadVerifiedAsync(label, url, tempFile, expectedSha, progress, cancellationToken);
            File.Move(tempFile, target, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tempFile);
        }
    }

    private static async Task InstallNpmPackageAsync(string label, string packageSpec, string destination,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var node = ExternalTools.Node
            ?? throw new InvalidOperationException("Node.js runtime is unavailable.");
        var nodeDir = Path.GetDirectoryName(node.Executable)!;
        var npmCli = Path.Combine(nodeDir, "node_modules", "npm", "bin", "npm-cli.js");
        if (!File.Exists(npmCli))
            throw new FileNotFoundException("npm CLI was not found beside Node.js.", npmCli);

        Directory.CreateDirectory(destination);
        progress?.Report($"Installing {label} ({packageSpec}) from npm…");
        var result = await ExternalTools.CaptureAsync(
            new ToolCommand(node.Executable),
            [npmCli, "install", "--prefix", destination, "--omit=dev", "--no-fund", "--no-audit", "--ignore-scripts", packageSpec],
            TimeSpan.FromMinutes(6), cancellationToken, outputLimit: 4 * 1024 * 1024);
        if (result.ExitCode != 0)
        {
            var reason = string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error;
            if (reason.Length > 500) reason = reason[^500..];
            throw new IOException($"npm install failed for {packageSpec}: {reason.Trim()}");
        }
    }

    private static async Task EnsureNodeAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (ExternalTools.Node is not null) return;
        var archive = $"node-v{NodeVersion}-win-x64.zip";
        var baseUrl = $"https://nodejs.org/dist/v{NodeVersion}";
        progress?.Report("Downloading Node.js checksums…");
        var shasums = await Http.GetStringAsync($"{baseUrl}/SHASUMS256.txt", cancellationToken);
        var expectedSha = shasums.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(line => line.EndsWith(" " + archive, StringComparison.Ordinal))
            ?.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        if (string.IsNullOrWhiteSpace(expectedSha))
            throw new InvalidDataException($"Could not locate SHA-256 for {archive} in Node.js SHASUMS256.txt.");

        var stagingZip = Path.Combine(ExternalTools.ToolRoot, $".node-{Guid.NewGuid():N}.zip");
        try
        {
            await DownloadVerifiedAsync($"Node.js v{NodeVersion}", $"{baseUrl}/{archive}", stagingZip, expectedSha, progress, cancellationToken);
            progress?.Report($"Extracting Node.js v{NodeVersion}…");
            ExtractZipSafely(stagingZip, Path.Combine(ExternalTools.ToolRoot, "node"), cancellationToken);
        }
        finally
        {
            TryDeleteFile(stagingZip);
        }
    }

    private static async Task EnsureJavaAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (EngineRegistry.FindBundledJava() is not null) return;
        var spec = new EngineInstallSpec("github-release-zip", OpenJdkRepo, OpenJdkTag, OpenJdkAsset, OpenJdkSha256);
        await InstallGitHubZipAsync("OpenJDK 25", spec, Path.Combine(ExternalTools.ToolRoot, "java"), progress, cancellationToken);
    }

    private static async Task<(string Url, string? ExpectedSha)> ResolveGitHubAssetAsync(
        EngineInstallSpec spec, CancellationToken cancellationToken)
    {
        var repo = spec.Repo!.Trim('/');
        var tag = string.IsNullOrWhiteSpace(spec.Tag) ? "latest" : spec.Tag;
        var apiUrl = tag.Equals("latest", StringComparison.OrdinalIgnoreCase)
            ? $"https://api.github.com/repos/{repo}/releases/latest"
            : $"https://api.github.com/repos/{repo}/releases/tags/{Uri.EscapeDataString(tag)}";

        if (!tag.Equals("latest", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(spec.Sha256))
        {
            var direct = $"https://github.com/{repo}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(spec.Asset!)}";
            return (direct, spec.Sha256);
        }

        var json = await Http.GetStringAsync(apiUrl, cancellationToken);
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"GitHub release {repo} ({tag}) returned no downloadable assets.");

        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            if (!name.Equals(spec.Asset, StringComparison.OrdinalIgnoreCase)) continue;
            var downloadUrl = asset.GetProperty("browser_download_url").GetString()
                ?? throw new InvalidDataException($"Asset {name} is missing a download URL.");
            string? digest = spec.Sha256;
            if (string.IsNullOrWhiteSpace(digest) && asset.TryGetProperty("digest", out var digestProp))
            {
                var raw = digestProp.GetString();
                if (raw is not null && raw.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    digest = raw["sha256:".Length..];
            }
            return (downloadUrl, digest);
        }

        throw new InvalidDataException($"Asset '{spec.Asset}' was not found in github.com/{repo} release '{tag}'.");
    }

    private static async Task DownloadVerifiedAsync(string label, string url, string destinationPath, string? expectedSha,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Refusing non-HTTPS download URL: {url}");

        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;
        if (total > MaxDownloadBytes)
            throw new InvalidDataException($"{label} download exceeds the {MaxDownloadBytes / (1024 * 1024)} MiB safety limit.");

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var buffer = new byte[81920];
        long downloaded = 0;
        var lastReportedPercent = -1;
        var lastReportTicks = Environment.TickCount64;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            downloaded += read;
            if (downloaded > MaxDownloadBytes)
                throw new InvalidDataException($"{label} download exceeded the safety size limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            sha.AppendData(buffer, 0, read);

            var now = Environment.TickCount64;
            if (total is > 0)
            {
                var pct = (int)(downloaded * 100 / total.Value);
                if (pct != lastReportedPercent && (pct == 100 || now - lastReportTicks >= 200))
                {
                    lastReportedPercent = pct;
                    lastReportTicks = now;
                    progress?.Report($"Downloading {label}… {pct}% ({downloaded / 1048576.0:F1} / {total.Value / 1048576.0:F1} MB)");
                }
            }
            else if (now - lastReportTicks >= 300)
            {
                lastReportTicks = now;
                progress?.Report($"Downloading {label}… {downloaded / 1048576.0:F1} MB");
            }
        }
        await output.FlushAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(expectedSha))
        {
            var actual = Convert.ToHexStringLower(sha.GetHashAndReset());
            var expected = expectedSha.Trim().ToLowerInvariant();
            if (!actual.Equals(expected, StringComparison.Ordinal))
                throw new InvalidDataException($"SHA-256 verification failed for {label}. Expected {expected}, got {actual}.");
        }
    }

    private static void ExtractZipSafely(string zipPath, string destinationDir, CancellationToken cancellationToken)
    {
        var fullRoot = Path.GetFullPath(destinationDir);
        Directory.CreateDirectory(fullRoot);
        var rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaxZipEntries)
            throw new InvalidDataException($"Archive contains {archive.Entries.Count:N0} entries, exceeding the safety limit.");

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name) && (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')))
                continue;

            var targetPath = Path.GetFullPath(Path.Combine(fullRoot, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Archive entry escapes destination folder: {entry.FullName}");

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
