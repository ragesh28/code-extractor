using System.Text;

namespace ExeWorkbench.Core;

public sealed record WorkspaceReplacement(WorkspaceFile File, long Count, string SavedPath)
{
    public string Label => $"{Path.GetFileName(File.RelativePath)} · {Count:N0} replaced";
}

public sealed record WorkspaceReplaceResult(IReadOnlyList<WorkspaceReplacement> Files, string? FirstError, int FailedFiles, bool Canceled);

public static partial class WorkspaceSearch
{
    public static async Task<WorkspaceReplaceResult> ReplaceAllAsync(AnalysisWorkspace workspace, IReadOnlyList<WorkspaceFile> files,
        string query, string replacement, bool matchCase, bool ignoreSpaces, CancellationToken cancellationToken)
    {
        var matcher = new Matcher(query, matchCase, ignoreSpaces);
        var changed = new List<WorkspaceReplacement>();
        string? firstError = null;
        var failures = 0;
        foreach (var file in files)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsInstallerScript(file.RelativePath)) continue;
                await using var input = OpenInput(workspace.CurrentPath(file));
                var encoding = await ReadEncodingAsync(input, cancellationToken);
                if (encoding is null) continue;

                using (var reader = new StreamReader(input, encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: true))
                {
                    if (!await HasChangeAsync(reader, matcher, replacement, cancellationToken)) continue;
                }

                input.Position = 0;
                long count = 0;
                var savedPath = await workspace.SaveCopyAsync(file, async output =>
                {
                    // The input may be the edited copy that SaveCopyAsync will overwrite.
                    // Close its read handle before returning to the atomic move.
                    using var reader = new StreamReader(input, encoding, detectEncodingFromByteOrderMarks: false);
                    await using var writer = new StreamWriter(output, encoding, leaveOpen: true);
                    count = await RewriteAsync(reader, writer, matcher, replacement, cancellationToken);
                }, cancellationToken);
                changed.Add(new WorkspaceReplacement(file, count, savedPath));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            { return new WorkspaceReplaceResult(changed, firstError, failures, Canceled: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException or EncoderFallbackException)
            {
                failures++;
                firstError ??= $"{file.RelativePath} · {error.Message}";
            }
        }
        return new WorkspaceReplaceResult(changed, firstError, failures, Canceled: false);
    }

    private static async Task<bool> HasChangeAsync(TextReader reader, Matcher matcher, string replacement, CancellationToken cancellationToken)
    {
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            foreach (var (start, length) in matcher.Find(line))
                if (!line.AsSpan(start, length).SequenceEqual(replacement.AsSpan())) return true;
        }
        return false;
    }

    private static async Task<long> RewriteAsync(TextReader reader, TextWriter writer, Matcher matcher, string replacement,
        CancellationToken cancellationToken)
    {
        var buffer = new char[16384];
        var line = new StringBuilder();
        long changes = 0;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) != 0)
        {
            var segment = 0;
            for (var index = 0; index < read; index++)
            {
                if (buffer[index] is not ('\r' or '\n')) continue;
                line.Append(buffer, segment, index - segment);
                await WriteLineContentAsync();
                await writer.WriteAsync(buffer.AsMemory(index, 1), cancellationToken);
                segment = index + 1;
            }
            line.Append(buffer, segment, read - segment);
        }
        await WriteLineContentAsync();
        return changes;

        async Task WriteLineContentAsync()
        {
            if (line.Length == 0) return;
            var text = line.ToString();
            var offset = 0;
            foreach (var (start, length) in matcher.Find(text))
            {
                if (text.AsSpan(start, length).SequenceEqual(replacement.AsSpan())) continue;
                await writer.WriteAsync(text.AsMemory(offset, start - offset), cancellationToken);
                await writer.WriteAsync(replacement.AsMemory(), cancellationToken);
                offset = start + length;
                changes++;
            }
            await writer.WriteAsync(text.AsMemory(offset), cancellationToken);
            line.Clear();
        }
    }
}
