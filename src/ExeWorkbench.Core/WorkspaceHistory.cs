using System.Security.Cryptography;
using System.Text.Json;

namespace ExeWorkbench.Core;

internal static class WorkspaceHistory
{
    private const string RecordName = "analysis-v1.json";
    private static string WorkspacesRoot => Path.Combine(WorkspacePaths.LocalRoot, "Workspaces");
    private static readonly EnumerationOptions SafeEnumeration = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true
    };

    private sealed record Record(string Source, string Fingerprint, string? CompanionFingerprint, string Format,
        AnalysisReport[] Reports, LicenseFinding[] Licenses, string[] Notes);

    public static async Task<AnalysisWorkspace?> ReopenAsync(string source, string fingerprint, string? companionFingerprint,
        long sourceSize, CancellationToken token)
    {
        foreach (var folder in DirectoriesWithEdits())
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(folder, RecordName);
            if (!File.Exists(path)) continue;
            try
            {
                await using var input = File.OpenRead(path);
                var record = await JsonSerializer.DeserializeAsync<Record>(input, cancellationToken: token);
                if (record is null || !source.Equals(record.Source, StringComparison.OrdinalIgnoreCase) ||
                    fingerprint != record.Fingerprint || companionFingerprint != record.CompanionFingerprint ||
                    record.Reports is null || record.Licenses is null || record.Notes is null)
                    continue;
                var workspace = new AnalysisWorkspace(source, folder)
                    { Fingerprint = fingerprint, SourceSize = sourceSize, Format = record.Format, RestoredEdits = true };
                if (!Directory.Exists(workspace.FilesRoot)) continue;
                workspace.Reports.AddRange(record.Reports);
                workspace.Licenses.AddRange(record.Licenses);
                workspace.Notes.AddRange(record.Notes);
                return workspace;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return null;
    }

    public static async Task SaveAsync(AnalysisWorkspace workspace, string? companionFingerprint, CancellationToken token)
    {
        var path = Path.Combine(workspace.Root, RecordName);
        var temporary = path + ".tmp";
        try
        {
            await using (var output = WorkspacePaths.CreateFile(temporary))
                await JsonSerializer.SerializeAsync(output, new Record(workspace.Source, workspace.Fingerprint, companionFingerprint,
                    workspace.Format, [.. workspace.Reports], [.. workspace.Licenses], [.. workspace.Notes]), cancellationToken: token);
            File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }

    public static async Task RestoreLegacyEditsAsync(AnalysisWorkspace workspace, CancellationToken token)
    {
        // Older workspaces have no source identity. Verify the archived payload and each
        // corresponding original file before copying edits from an older extraction.
        const string payload = @"Extracted files\$PLUGINSDIR\app-64.7z";
        const string prefix = payload + @" contents\";
        var currentArchive = WorkspacePaths.Resolve(workspace.FilesRoot, payload);
        if (!File.Exists(currentArchive)) return;
        var candidates = DirectoriesWithEdits().Where(folder => !File.Exists(Path.Combine(folder, RecordName))).ToList();
        if (candidates.Count == 0) return;
        var expected = await HashAsync(currentArchive, token);
        if (expected is null) return;
        var recovered = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in candidates)
        {
            token.ThrowIfCancellationRequested();
            var files = Path.Combine(folder, "Files");
            var previousArchive = WorkspacePaths.Resolve(files, payload);
            var edits = Path.Combine(folder, "Edited copies");
            if (await HashAsync(previousArchive, token) != expected) continue;
            foreach (var path in Directory.EnumerateFiles(edits, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true
            }))
            {
                token.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(edits, path);
                if (!relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var edit = new FileInfo(path);
                if (recovered.TryGetValue(relative, out var existing) && existing.LastWriteTimeUtc >= edit.LastWriteTimeUtc) continue;
                var original = await HashAsync(WorkspacePaths.Resolve(workspace.FilesRoot, relative), token);
                if (original is not null && original == await HashAsync(WorkspacePaths.Resolve(files, relative), token))
                    recovered[relative] = edit;
            }
        }

        foreach (var (relative, edit) in recovered)
        {
            token.ThrowIfCancellationRequested();
            var destination = WorkspacePaths.Resolve(workspace.EditsRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(edit.FullName, destination);
            workspace.RestoredEdits = true;
        }
    }

    internal static async Task<string?> HashAsync(string path, CancellationToken token)
    {
        try
        {
            await using var input = File.OpenRead(path);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static IEnumerable<string> DirectoriesWithEdits() =>
        Directory.Exists(WorkspacesRoot)
            ? Directory.EnumerateDirectories(WorkspacesRoot, "*", SafeEnumeration)
                .Where(folder =>
                {
                    var edits = Path.Combine(folder, "Edited copies");
                    return Directory.Exists(edits) && Directory.EnumerateFileSystemEntries(edits, "*", SafeEnumeration).Any();
                })
                .OrderByDescending(folder => Directory.GetLastWriteTimeUtc(Path.Combine(folder, "Edited copies")))
            : [];
}
