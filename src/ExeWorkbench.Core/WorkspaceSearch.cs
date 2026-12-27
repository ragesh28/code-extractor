using System.Text;

namespace ExeWorkbench.Core;

public sealed record WorkspaceSearchHit(WorkspaceFile File, int Line, int Column, string Excerpt, int ExcerptMatchOffset, int MatchLength)
{
    public string Location => $"{File.RelativePath}:{Line}:{Column}";
    private int DisplayMatchLength => Math.Min(MatchLength, 400);
    public string BeforeMatch => Excerpt[..ExcerptMatchOffset];
    public string DisplayMatch => Excerpt.Substring(ExcerptMatchOffset, DisplayMatchLength);
    public string AfterMatch => Excerpt[(ExcerptMatchOffset + DisplayMatchLength)..];
}

public sealed record WorkspaceSearchResult(IReadOnlyList<WorkspaceSearchHit> Hits, long Matches, long MatchingLines, int MatchedFiles, int UnreadableFiles);

public static partial class WorkspaceSearch
{
    public const int DisplayLimit = 1000;

    public static async Task<WorkspaceSearchResult> FindAsync(AnalysisWorkspace workspace, IReadOnlyList<WorkspaceFile> files,
        string query, bool matchCase, CancellationToken cancellationToken, WorkspaceFile? draftFile = null, string? draft = null,
        bool ignoreSpaces = false)
    {
        var matcher = new Matcher(query, matchCase, ignoreSpaces);
        var hits = new List<WorkspaceSearchHit>();
        long matches = 0;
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
                    await using var input = OpenInput(workspace.CurrentPath(file));
                    var encoding = await ReadEncodingAsync(input, cancellationToken);
                    if (encoding is null) continue;
                    using var reader = new StreamReader(input, encoding, detectEncodingFromByteOrderMarks: false);
                    await ReadMatchesAsync(reader, file);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
            { unreadable++; }
            if (matchingLines > before) matchedFiles++;
        }

        return new WorkspaceSearchResult(hits, matches, matchingLines, matchedFiles, unreadable);

        async Task ReadMatchesAsync(TextReader reader, WorkspaceFile file)
        {
            var lineNumber = 0;
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lineNumber++;
                var matched = false;
                foreach (var (position, matchLength) in matcher.Find(line))
                {
                    if (!matched) { matchingLines++; matched = true; }
                    matches++;
                    if (hits.Count >= DisplayLimit) continue;
                    var start = Math.Max(0, position - 50);
                    var visibleMatch = Math.Min(matchLength, 400);
                    var end = Math.Min(line.Length, position + visibleMatch + (matchLength == visibleMatch ? 70 : 0));
                    var prefix = start > 0 ? "…" : "";
                    var suffix = end < line.Length ? "…" : "";
                    hits.Add(new WorkspaceSearchHit(file, lineNumber, position + 1, prefix + line[start..end] + suffix,
                        position - start + prefix.Length, matchLength));
                }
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

    private sealed class Matcher
    {
        private readonly string _needle;
        private readonly bool _ignoreSpaces;
        private readonly StringComparison _comparison;

        public Matcher(string query, bool matchCase, bool ignoreSpaces)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(query);
            _ignoreSpaces = ignoreSpaces;
            _needle = ignoreSpaces ? WithoutSpaces(query) : query;
            _comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        }

        public IEnumerable<(int Start, int Length)> Find(string line)
        {
            var haystack = _ignoreSpaces ? WithoutSpaces(line) : line;
            var next = 0;
            var original = 0;
            var normalized = 0;
            while (next <= haystack.Length - _needle.Length)
            {
                var position = haystack.IndexOf(_needle, next, _comparison);
                if (position < 0) yield break;
                next = position + _needle.Length;
                if (ReferenceEquals(haystack, line))
                {
                    yield return (position, _needle.Length);
                    continue;
                }
                while (normalized < position)
                    if (!char.IsWhiteSpace(line[original++])) normalized++;
                while (char.IsWhiteSpace(line[original])) original++;
                var start = original;
                while (normalized < next)
                    if (!char.IsWhiteSpace(line[original++])) normalized++;
                yield return (start, original - start);
            }
        }
    }

    private static FileStream OpenInput(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.Read | FileShare.Delete, 65536, useAsync: true);

    private static async Task<Encoding?> ReadEncodingAsync(FileStream input, CancellationToken cancellationToken)
    {
        var sample = new byte[(int)Math.Min(16 * 1024, input.Length)];
        await input.ReadExactlyAsync(sample, cancellationToken);
        input.Position = 0;
        return AnalysisWorkspace.TryDecode(sample, complete: sample.Length == input.Length)?.Encoding;
    }
}
