using System.Text.Json;
using System.Text.RegularExpressions;

namespace ExeWorkbench.Core;

internal static partial class LicenseInspector
{
    public static bool IsNotice(string filename)
    {
        var stem = Path.GetFileNameWithoutExtension(filename).Replace("-", "").Replace("_", "").Replace(" ", "");
        if (stem.StartsWith("fileLicense", StringComparison.OrdinalIgnoreCase)) return true;
        return stem.StartsWith("license", StringComparison.OrdinalIgnoreCase) ||
               stem.StartsWith("licence", StringComparison.OrdinalIgnoreCase) ||
               stem.StartsWith("notice", StringComparison.OrdinalIgnoreCase) ||
               stem.StartsWith("thirdparty", StringComparison.OrdinalIgnoreCase) ||
               stem.StartsWith("copying", StringComparison.OrdinalIgnoreCase) ||
               stem.StartsWith("eula", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("copyright", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<IReadOnlyList<LicenseFinding>> FindNoticesAsync(AnalysisWorkspace workspace, CancellationToken cancellationToken)
    {
        var findings = new List<LicenseFinding>();
        foreach (var file in workspace.GetFiles().Where(file => IsNotice(Path.GetFileName(file.RelativePath)) ||
                     Path.GetExtension(file.RelativePath).Equals(".nuspec", StringComparison.OrdinalIgnoreCase) ||
                     Path.GetFileName(file.RelativePath).Equals("package.json", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(file => file.RelativePath.Count(character => character == Path.DirectorySeparatorChar)).Take(500))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var preview = await AnalysisWorkspace.PreviewAsync(workspace.OriginalPath(file), cancellationToken);
            var name = Path.GetFileName(file.RelativePath);
            if (name.Equals("LICENSES.chromium.html", StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new LicenseFinding("Multiple licenses", file.RelativePath, 1,
                    "Chromium credits include notices and license texts for multiple bundled projects. Open the credits file for the component terms.", "Chromium credits"));
                continue;
            }
            if (preview.Encoding is null)
            {
                if (IsNotice(Path.GetFileName(file.RelativePath)))
                    findings.Add(new LicenseFinding("License or notice file", file.RelativePath, 1,
                        "The file is available in the workspace. It exceeds the editor limit or requires an external reader.", "Filename"));
                continue;
            }
            var lines = preview.Text.Split('\n');
            var first = Array.FindIndex(lines, line => !string.IsNullOrWhiteSpace(line));
            if (first < 0) continue;

            if (IsNotice(name))
            {
                var electronMit = name.Equals("LICENSE.electron.txt", StringComparison.OrdinalIgnoreCase) &&
                    preview.Text.Contains("Permission is hereby granted, free of charge", StringComparison.Ordinal) &&
                    preview.Text.Contains("THE SOFTWARE IS PROVIDED \"AS IS\"", StringComparison.Ordinal);
                findings.Add(new LicenseFinding(electronMit ? "MIT" : "License or notice file", file.RelativePath, first + 1,
                    Shorten(string.Join('\n', lines.Skip(first).Take(6)).Trim()), electronMit ? "Bundled license text" : "Filename"));
            }

            if (Path.GetFileName(file.RelativePath).Equals("package.json", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var json = JsonDocument.Parse(preview.Text);
                    var manifest = json.RootElement;
                    if (manifest.ValueKind == JsonValueKind.Object && Value(manifest, "license") is { Length: > 0 } license)
                        findings.Add(new LicenseFinding(Shorten(license), file.RelativePath,
                            Math.Max(1, Array.FindIndex(lines, line => line.Contains("\"license\"", StringComparison.Ordinal)) + 1),
                            Shorten(Value(manifest, "name") + " · " + license), "Package declaration"));
                }
                catch (JsonException) { }
            }
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index].Trim();
                var identifier = SpdxIdentifier().Match(line);
                var expression = PackageLicense().Match(line);
                if (identifier.Success || expression.Success)
                    findings.Add(new LicenseFinding((identifier.Success ? identifier : expression).Groups[1].Value.Trim(),
                        file.RelativePath, index + 1, Shorten(line), "Declared license"));
            }
        }
        return findings;
    }

    public static async Task<IReadOnlyList<LicenseFinding>> ScanAsync(AnalysisWorkspace workspace, CancellationToken cancellationToken)
    {
        var scan = ExternalTools.ScanCode ?? throw new InvalidOperationException("ScanCode Toolkit is unavailable. Run tools/Install-Engines.ps1 -Engine ScanCode.");
        var report = Path.Combine(workspace.Root, "scancode-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var result = await ExternalTools.CaptureAsync(scan,
                ["--license", "--license-text", "--strip-root", "--processes", "2", "--quiet", "--json", report, workspace.FilesRoot],
                TimeSpan.FromMinutes(5), cancellationToken);
            if (!File.Exists(report)) throw new IOException(string.IsNullOrWhiteSpace(result.Error) ? "ScanCode did not produce a report." : result.Error);
            if (new FileInfo(report).Length > 64L * 1024 * 1024) throw new IOException("The ScanCode report exceeded 64 MB.");
            await using var input = File.OpenRead(report);
            using var document = await JsonDocument.ParseAsync(input, cancellationToken: cancellationToken);
            var findings = new List<LicenseFinding>();
            var files = workspace.GetFiles().Select(file => file.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var item in document.RootElement.GetProperty("files").EnumerateArray())
            {
                var path = Value(item, "path").Replace('/', '\\');
                if (!files.Contains(path) || !item.TryGetProperty("license_detections", out var detections)) continue;
                foreach (var detection in detections.EnumerateArray())
                {
                    var title = Value(detection, "license_expression_spdx");
                    if (title.Length == 0) title = Value(detection, "license_expression");
                    if (title.Length == 0) continue;
                    foreach (var match in detection.GetProperty("matches").EnumerateArray())
                    {
                        var line = match.TryGetProperty("start_line", out var lineNumber) && lineNumber.TryGetInt32(out var number) ? number : 1;
                        var evidence = Shorten(Value(match, "matched_text").Trim());
                        var score = match.TryGetProperty("score", out var matchScore) && matchScore.TryGetDouble(out var value) ? $" · match score {value:0.#}%" : "";
                        findings.Add(new LicenseFinding(title, path, line, evidence, "ScanCode" + score));
                    }
                }
            }
            if (result.ExitCode != 0) workspace.Notes.Add("ScanCode returned a partial report. Some files could not be analyzed.");
            return findings.DistinctBy(finding => (finding.Title, finding.RelativePath, finding.Line)).ToList();
        }
        finally { File.Delete(report); }
    }

    private static string Value(JsonElement element, string property) => element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string Shorten(string value) => value.Length <= 550 ? value : value[..550] + "…";

    [GeneratedRegex(@"\bSPDX-License-Identifier\s*:\s*([\w.()+-]+(?:\s+(?:AND|OR|WITH|[\w.()+-]+))*)", RegexOptions.IgnoreCase)]
    private static partial Regex SpdxIdentifier();

    [GeneratedRegex("""<license\s+type=["']expression["']\s*>([^<]+)</license>""", RegexOptions.IgnoreCase)]
    private static partial Regex PackageLicense();
}
