using System.Text.RegularExpressions;

namespace ExeWorkbench.Core.Plugins;

public sealed record EngineInstallSpec(
    string Type,
    string? Repo = null,
    string? Tag = null,
    string? Asset = null,
    string? Sha256 = null,
    string? Package = null);

public sealed record EngineOutputSpec(
    string Mode = "stdout",
    string Format = "text",
    string Extension = ".txt");

public sealed record EngineManifest(
    string Id,
    string Name,
    string Version,
    string Repository,
    string Description,
    string License,
    string[] Capabilities,
    string[] InputExtensions,
    string Entrypoint,
    string[] Args,
    EngineInstallSpec? Install = null,
    EngineOutputSpec? Output = null,
    int TimeoutSeconds = 180,
    long MaxOutputBytes = 16 * 1024 * 1024,
    string? FolderName = null,
    string? ExecutableName = null,
    bool IsBuiltIn = false)
{
    private static readonly Regex SafeId = new("^[a-z0-9][a-z0-9-]{0,47}$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> AllowedTokens = new(StringComparer.Ordinal) { "{input}", "{output}", "{workdir}", "{symbol}" };
    private static readonly Regex TokenPattern = new(@"\{[a-z]+\}", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> BlockedShells = new(StringComparer.OrdinalIgnoreCase)
    { "cmd", "cmd.exe", "powershell", "powershell.exe", "pwsh", "pwsh.exe", "bash", "sh", "wscript.exe", "cscript.exe" };

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || !SafeId.IsMatch(Id))
            throw new InvalidDataException($"Engine id '{Id}' must use lowercase letters, digits, or hyphens.");
        if (string.IsNullOrWhiteSpace(Name))
            throw new InvalidDataException("Engine name is required.");
        if (!string.IsNullOrWhiteSpace(Repository) &&
            (!Uri.TryCreate(Repository, UriKind.Absolute, out var repoUri) ||
             !repoUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"Engine repository must be an https:// URL: {Repository}");
        if (string.IsNullOrWhiteSpace(Entrypoint))
            throw new InvalidDataException("Engine entrypoint is required.");
        if (Path.IsPathRooted(Entrypoint) && !File.Exists(Entrypoint))
        {
            // Allow rooted paths for local custom CLI adapters, checked at run time.
        }
        else if (!Path.IsPathRooted(Entrypoint))
        {
            var segments = Entrypoint.Split(['/', '\\']);
            if (segments.Any(s => s is "" or "." or ".."))
                throw new InvalidDataException($"Unsafe engine entrypoint path: {Entrypoint}");
        }
        if (BlockedShells.Contains(Path.GetFileName(Entrypoint)))
            throw new InvalidDataException("Direct shell wrappers are not permitted as engine entrypoints.");
        if (Args is null) throw new InvalidDataException("Engine args array is required.");
        foreach (var arg in Args)
        {
            foreach (Match match in TokenPattern.Matches(arg))
            {
                if (!AllowedTokens.Contains(match.Value))
                    throw new InvalidDataException($"Unsupported argument placeholder '{match.Value}'. Allowed: {{input}}, {{output}}, {{workdir}}, {{symbol}}.");
            }
        }
        if (TimeoutSeconds is < 5 or > 1800)
            throw new InvalidDataException("TimeoutSeconds must be between 5 and 1800.");
        if (MaxOutputBytes is < 1024 or > 256L * 1024 * 1024)
            throw new InvalidDataException("MaxOutputBytes must be between 1 KiB and 256 MiB.");
        if (Install is { Type: "github-release-zip" or "github-release-file" })
        {
            if (string.IsNullOrWhiteSpace(Install.Repo) || !Install.Repo.Contains('/'))
                throw new InvalidDataException($"{Install.Type} install requires owner/repo.");
            if (string.IsNullOrWhiteSpace(Install.Asset))
                throw new InvalidDataException($"{Install.Type} install requires an asset filename.");
        }
        else if (Install is { Type: "npm-package" })
        {
            if (string.IsNullOrWhiteSpace(Install.Package))
                throw new InvalidDataException("npm-package install requires a package name.");
        }
        if (Output is { Mode: not ("stdout" or "file" or "directory") })
            throw new InvalidDataException($"Unsupported output mode '{Output.Mode}'.");
    }

    public bool SupportsFile(string path)
    {
        if (InputExtensions is null || InputExtensions.Length == 0) return false;
        var extension = Path.GetExtension(path);
        return InputExtensions.Any(item => item == "*" || item.Equals(extension, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed record EngineStatus(EngineManifest Manifest, bool Installed, string? ResolvedPath)
{
    public string StatusLabel => Installed ? "Installed" : "Not installed";
    public string CapabilitiesLabel => string.Join(", ", Manifest.Capabilities);
    public bool CanInstall => Manifest.Install is { Type: "github-release-zip" or "github-release-file" or "npm-package" };
    public string InstallSource => Manifest.Install switch
    {
        { Type: "github-release-zip" or "github-release-file", Repo: { } repo } => $"github.com/{repo}",
        { Type: "npm-package", Package: { } pkg } => $"npm: {pkg}",
        _ => Manifest.Repository
    };
}
