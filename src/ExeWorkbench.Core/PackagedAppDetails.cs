using System.Text.Json;

namespace ExeWorkbench.Core;

public sealed record PackagedAppDetails(string Text, WorkspaceFile? MainPage)
{
    public static PackagedAppDetails Read(AnalysisWorkspace workspace, IReadOnlyList<WorkspaceFile> files,
        WorkspaceFile? manifest, WorkspaceFile? entry)
    {
        var lines = new List<string>();
        if (manifest is { Size: <= 1024 * 1024 })
        {
            try
            {
                using var stream = File.OpenRead(workspace.OriginalPath(manifest));
                using var json = JsonDocument.Parse(stream);
                var root = json.RootElement;
                Add("Product", ReadField(root, "productName"));
                Add("Package", ReadField(root, "name"));
                Add("Author", ReadField(root, "author"));
                Add("Version", ReadField(root, "version"));
                Add("Description", ReadField(root, "description"));
                Add("Homepage", ReadField(root, "homepage"));
                Add("Repository", ReadField(root, "repository"));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }

        var summary = workspace.Reports.FirstOrDefault(report => report.Name == "File summary");
        var includeDescription = lines.Count == 0;
        if (summary is not null)
            lines.AddRange(summary.Text.Split('\n', StringSplitOptions.TrimEntries).Where(line =>
                line.StartsWith("Company (version resource): ", StringComparison.Ordinal) ||
                line.StartsWith("File version: ", StringComparison.Ordinal) ||
                (includeDescription && line.StartsWith("Description: ", StringComparison.Ordinal))));
        if (lines.Count == 0) Add("File", Path.GetFileName(workspace.Source));

        WorkspaceFile? mainPage = null;
        if (manifest is not null)
        {
            var prefix = Path.GetDirectoryName(manifest.RelativePath) + Path.DirectorySeparatorChar;
            mainPage = files.FirstOrDefault(file => file.RelativePath.Equals(
                prefix + @"out\renderer\main-window\index.html", StringComparison.OrdinalIgnoreCase));
            mainPage ??= files.FirstOrDefault(file => file.RelativePath.Equals(prefix + "index.html", StringComparison.OrdinalIgnoreCase));
            Add("Manifest saved at", workspace.OriginalPath(manifest));
        }
        if (entry is not null) Add("Code entry", entry.RelativePath);
        if (mainPage is not null) Add("Main page", mainPage.RelativePath);
        return new PackagedAppDetails(string.Join(Environment.NewLine, lines), mainPage);

        void Add(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) lines.Add($"{label} · {value}");
        }
    }

    private static string? ReadField(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Object)
            return ReadField(value, "name") ?? ReadField(value, "url");
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
