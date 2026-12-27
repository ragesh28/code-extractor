using System.Text.Json;

namespace ExeWorkbench.Core;

public sealed record LicenseComponent(string Name, string Scope, string? SourceRoot, IReadOnlyList<LicenseFinding> Evidence, bool IsApplication)
{
    public string Summary
    {
        get
        {
            var terms = Evidence.Where(finding => finding.Title != "License or notice file")
                .Select(finding => finding.Title).Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToArray();
            if (terms.Length == 0) return Scope + " · See evidence";
            return Scope + " · " + string.Join(", ", terms.Take(3)) + (terms.Length > 3 ? " …" : "");
        }
    }
}

public static class LicenseCatalog
{
    private const string NoticeTitle = "License or notice file";
    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx", ".cs", ".c", ".cpp", ".h", ".py", ".html", ".css" };

    public static IReadOnlyList<LicenseComponent> Group(IEnumerable<LicenseFinding> findings) =>
        findings.GroupBy(finding => ComponentFor(finding.RelativePath))
            .OrderBy(group => group.Key.Order).ThenBy(group => group.Key.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new LicenseComponent(group.Key.Name, group.Key.Scope, group.Key.Root, EvidenceFor(group), group.Key.Order == 0)).ToList();

    public static WorkspaceFile? FindAppManifest(IReadOnlyList<WorkspaceFile> files) =>
        files.FirstOrDefault(file => file.RelativePath.EndsWith(@"\app.asar contents\package.json", StringComparison.OrdinalIgnoreCase)) ??
        files.FirstOrDefault(file => file.RelativePath.EndsWith(@"\resources\app\package.json", StringComparison.OrdinalIgnoreCase)) ??
        files.FirstOrDefault(file => file.RelativePath.Equals(@"Electron files\package.json", StringComparison.OrdinalIgnoreCase));

    public static WorkspaceFile? FindSource(AnalysisWorkspace workspace, IReadOnlyList<WorkspaceFile> files, string root)
    {
        var prefix = root + Path.DirectorySeparatorChar;
        var entries = files.Where(file => file.RelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            !file.RelativePath[prefix.Length..].Split(Path.DirectorySeparatorChar).Contains("node_modules", StringComparer.OrdinalIgnoreCase)).ToList();
        var manifest = entries.FirstOrDefault(file => file.RelativePath.Equals(prefix + "package.json", StringComparison.OrdinalIgnoreCase));
        if (manifest is { Size: <= 1024 * 1024 })
        {
            try
            {
                using var input = File.OpenRead(workspace.OriginalPath(manifest));
                using var json = JsonDocument.Parse(input);
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("main", out var main) && main.ValueKind == JsonValueKind.String)
                {
                    var entry = main.GetString()!.Replace('/', Path.DirectorySeparatorChar);
                    if (entry.StartsWith(@".\", StringComparison.Ordinal)) entry = entry[2..];
                    var match = entries.FirstOrDefault(file => file.RelativePath.Equals(prefix + entry, StringComparison.OrdinalIgnoreCase) && IsSource(file));
                    if (match is not null) return match;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }

        return entries.Where(IsSource)
            .OrderBy(file => Path.GetExtension(file.RelativePath) is ".html" or ".css")
            .ThenBy(file => file.RelativePath.Count(character => character == Path.DirectorySeparatorChar)).FirstOrDefault();
    }

    private static bool IsSource(WorkspaceFile file) =>
        SourceExtensions.Contains(Path.GetExtension(file.RelativePath)) && !LicenseInspector.IsNotice(Path.GetFileName(file.RelativePath));

    private static IReadOnlyList<LicenseFinding> EvidenceFor(IEnumerable<LicenseFinding> findings) =>
        findings.GroupBy(finding => finding.RelativePath, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .SelectMany(group =>
            {
                var specific = group.Where(item => item.Title != NoticeTitle).ToList();
                if (specific.Count == 0) return group.Take(1);
                return specific.DistinctBy(item => (item.Title, item.Line));
            }).ToList();

    private static (int Order, string Name, string Scope, string? Root) ComponentFor(string path)
    {
        var parts = path.Split(Path.DirectorySeparatorChar);
        var modules = Array.FindLastIndex(parts, part => part.Equals("node_modules", StringComparison.OrdinalIgnoreCase));
        if (modules >= 0 && modules + 2 < parts.Length)
        {
            var end = parts[modules + 1].StartsWith('@') && modules + 3 < parts.Length ? modules + 3 : modules + 2;
            return (4, string.Join('/', parts[(modules + 1)..end]), "Bundled dependency", Path.Combine(parts[..end]));
        }

        var filename = parts[^1];
        if (filename.Equals("LICENSE.electron.txt", StringComparison.OrdinalIgnoreCase)) return (1, "Electron", "Runtime notice", null);
        if (filename.Equals("LICENSES.chromium.html", StringComparison.OrdinalIgnoreCase)) return (1, "Chromium", "Browser engine notices", null);
        if (parts.Contains("Installer notices", StringComparer.OrdinalIgnoreCase)) return (2, "Installer notices", "Installer evidence", null);
        var app = Array.FindLastIndex(parts, part => part.Equals("app.asar contents", StringComparison.OrdinalIgnoreCase) ||
            part.Equals("Electron files", StringComparison.OrdinalIgnoreCase));
        for (var index = 1; app < 0 && index < parts.Length - 1; index++)
            if (parts[index - 1].Equals("resources", StringComparison.OrdinalIgnoreCase) &&
                parts[index].Equals("app", StringComparison.OrdinalIgnoreCase))
                app = index;
        if (app >= 0)
            return (0, "Packaged application", "Application files", Path.Combine(parts[..(app + 1)]));
        return (3, "Package notices", "Recovered files", null);
    }
}
