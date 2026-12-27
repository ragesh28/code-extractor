using System.Text;

namespace ExeWorkbench.Core;

public sealed record WorkspaceSearchHit(WorkspaceFile File, int Line, int Column, string Excerpt, int ExcerptMatchOffset, int MatchLength)
{
    public string Location => $"{File.RelativePath}:{Line}:{Column}";
    public string Label => $"{Path.GetFileName(File.RelativePath)} · {Line}:{Column}";
}

public sealed record WorkspaceSearchResult(IReadOnlyList<WorkspaceSearchHit> Hits, long MatchingLines, int MatchedFiles, int UnreadableFiles);

public static class WorkspaceSearch
{
    public const int DisplayLimit = 1000;

    public static async Task<WorkspaceSearchResult> FindAsync(AnalysisWorkspace workspace, IReadOnlyList<WorkspaceFile> files,
        string query, bool matchCase, CancellationToken cancellationToken, WorkspaceFile? draftFile = null, string? draft = null,
        bool ignoreSpaces = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var needle = ignoreSpaces ? WithoutSpaces(query) : query;
        var hits = new List<WorkspaceSearchHit>();
        long matchingLines = 0;
        var matchedFiles = 0;
        var unreadable = 0;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var before = matchingLines;
            try
            {
                if (draft is not null && file.RelativePath.Equals(draftFile?.RelativePath, StringComparison.OrdinalIgnoreCase))
                {
                    using var reader = new StringReader(draft);
                    await ReadMatchesAsync(reader, file);
                }
                else
                {
                    await using var input = File.OpenRead(workspace.CurrentPath(file));
                    var sample = new byte[(int)Math.Min(16 * 1024, input.Length)];
                    await input.ReadExactlyAsync(sample, cancellationToken);
                    var text = AnalysisWorkspace.TryDecode(sample, complete: sample.Length == input.Length);
                    if (text?.Encoding is null) continue;
                    input.Position = 0;
                    using var reader = new StreamReader(input, text.Encoding, detectEncodingFromByteOrderMarks: true);
                    await ReadMatchesAsync(reader, file);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
            { unreadable++; }
            if (matchingLines > before) matchedFiles++;
        }

        return new WorkspaceSearchResult(hits, matchingLines, matchedFiles, unreadable);

        async Task ReadMatchesAsync(TextReader reader, WorkspaceFile file)
        {
            var lineNumber = 0;
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lineNumber++;
                var position = (ignoreSpaces ? WithoutSpaces(line) : line).IndexOf(needle, comparison);
                if (position < 0) continue;
                matchingLines++;
                if (hits.Count >= DisplayLimit) continue;
                var matchLength = needle.Length;
                if (ignoreSpaces)
                    (position, matchLength) = MatchSpan(line, position, matchLength);
                var start = Math.Max(0, position - 50);
                var length = Math.Min(line.Length - start, Math.Min(matchLength, 400) + 120);
                var prefix = start > 0 ? "…" : "";
                var suffix = start + length < line.Length ? "…" : "";
                hits.Add(new WorkspaceSearchHit(file, lineNumber, position + 1, prefix + line.Substring(start, length) + suffix,
                    position - start + prefix.Length, matchLength));
            }
        }
    }

    private static string WithoutSpaces(string value)
    {
        var length = 0;
        foreach (var character in value)
            if (!char.IsWhiteSpace(character)) length++;
        if (length == value.Length) return value;

        return string.Create(length, value, static (destination, source) =>
        {
            var index = 0;
            foreach (var character in source)
                if (!char.IsWhiteSpace(character)) destination[index++] = character;
        });
    }

    private static (int Start, int Length) MatchSpan(string line, int position, int length)
    {
        var start = -1;
        var remaining = position;
        for (var index = 0; index < line.Length; index++)
        {
            if (char.IsWhiteSpace(line[index])) continue;
            if (remaining > 0)
            {
                remaining--;
                continue;
            }
            if (start < 0) start = index;
            if (--length == 0) return (start, index - start + 1);
        }
        throw new InvalidOperationException("The normalized match could not be located in the file.");
    }
}
