using System.Text;

namespace ExeWorkbench.Core;

public enum WorkspaceSearchHitKind
{
    Text,
    Binary,
    InstallerScript,
    Filename
}

public sealed record WorkspaceSearchOptions(
    bool MatchCase = false,
    bool IgnoreSpaces = false,
    bool IncludeBinary = true,
    bool IncludeFilenames = true,
    bool IncludeSourceFile = true);

public sealed record WorkspaceSearchHit(
    WorkspaceFile File,
    int Line,
    int Column,
    string Excerpt,
    int ExcerptMatchOffset,
    int MatchLength,
    WorkspaceSearchHitKind Kind = WorkspaceSearchHitKind.Text,
    long ByteOffset = -1,
    string MatchEncoding = "UTF-8",
    bool IsSourceFile = false)
{
    public string Location => Kind switch
    {
        WorkspaceSearchHitKind.Binary => $"{File.RelativePath} @ 0x{ByteOffset:X} ({MatchEncoding})",
        WorkspaceSearchHitKind.Filename => $"{File.RelativePath} (filename)",
        _ => $"{File.RelativePath}:{Line}:{Column}"
    };

    public string DisplayPosition => Kind switch
    {
        WorkspaceSearchHitKind.Binary => $"0x{ByteOffset:X} · {MatchEncoding} · binary",
        WorkspaceSearchHitKind.Filename => "Filename match",
        WorkspaceSearchHitKind.InstallerScript => $"Line {Line}:{Column} · installer script",
        _ => $"{Line}:{Column}"
    };

    private int DisplayMatchLength => Math.Min(MatchLength, 400);
    public string BeforeMatch => Excerpt[..ExcerptMatchOffset];
    public string DisplayMatch => Excerpt.Substring(ExcerptMatchOffset, DisplayMatchLength);
    public string AfterMatch => Excerpt[(ExcerptMatchOffset + DisplayMatchLength)..];
}

public sealed record WorkspaceSearchResult(
    IReadOnlyList<WorkspaceSearchHit> Hits,
    long Matches,
    long MatchingLines,
    int MatchedFiles,
    int UnreadableFiles,
    long TextMatches = 0,
    long BinaryMatches = 0,
    long InstallerScriptMatches = 0,
    long FilenameMatches = 0)
{
    public long ContentMatches => TextMatches + BinaryMatches + InstallerScriptMatches;

    public string FormatSummary(WorkspaceSearchOptions options)
    {
        var parts = new List<string>();
        parts.Add($"{ContentMatches:N0} {(ContentMatches == 1 ? "match" : "matches")} in {MatchedFiles:N0} {(MatchedFiles == 1 ? "file" : "files")}");
        if (FilenameMatches > 0) parts.Add($"+ {FilenameMatches:N0} filename {(FilenameMatches == 1 ? "match" : "matches")}");
        var breakdown = new List<string>();
        if (TextMatches > 0) breakdown.Add($"{TextMatches:N0} text");
        if (BinaryMatches > 0) breakdown.Add($"{BinaryMatches:N0} binary");
        if (InstallerScriptMatches > 0) breakdown.Add($"{InstallerScriptMatches:N0} installer script");
        if (breakdown.Count > 1 || (breakdown.Count == 1 && (BinaryMatches > 0 || InstallerScriptMatches > 0)))
            parts.Add(string.Join(", ", breakdown));
        if (options.MatchCase) parts.Add("Case-sensitive");
        if (options.IgnoreSpaces) parts.Add("Ignoring spaces & symbols");
        if (!options.IncludeBinary) parts.Add("Text only");
        if (Matches > Hits.Count) parts.Add($"Showing the first {Hits.Count:N0}");
        if (UnreadableFiles > 0) parts.Add($"{UnreadableFiles:N0} files could not be read");
        return string.Join(" · ", parts);
    }
}

public static partial class WorkspaceSearch
{
    public const int DisplayLimit = 2000;
    private static readonly HashSet<string> ContainerExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".asar", ".7z", ".zip", ".cab", ".msi" };

    public static Task<WorkspaceSearchResult> FindAsync(AnalysisWorkspace workspace, IReadOnlyList<WorkspaceFile> files,
        string query, bool matchCase, CancellationToken cancellationToken, WorkspaceFile? draftFile = null, string? draft = null,
        bool ignoreSpaces = false) =>
        FindAsync(workspace, files, query, new WorkspaceSearchOptions(matchCase, ignoreSpaces, IncludeBinary: true, IncludeFilenames: true, IncludeSourceFile: true),
            cancellationToken, draftFile, draft);

    public static async Task<WorkspaceSearchResult> FindAsync(AnalysisWorkspace workspace, IReadOnlyList<WorkspaceFile> files,
        string query, WorkspaceSearchOptions options, CancellationToken cancellationToken,
        WorkspaceFile? draftFile = null, string? draft = null)
    {
        var matcher = new Matcher(query, options.MatchCase, options.IgnoreSpaces);
        var hits = new List<WorkspaceSearchHit>();
        long matches = 0;
        long textMatches = 0;
        long binaryMatches = 0;
        long scriptMatches = 0;
        long filenameMatches = 0;
        long matchingLines = 0;
        var matchedFiles = 0;
        var unreadable = 0;

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var contentHitsBefore = textMatches + binaryMatches + scriptMatches;
            var isScript = IsInstallerScript(file.RelativePath);

            if (options.IncludeFilenames)
                AddFilenameHits(file, isSourceFile: false);

            try
            {
                if (draft is not null && file.RelativePath.Equals(draftFile?.RelativePath, StringComparison.OrdinalIgnoreCase))
                {
                    using var reader = new StringReader(draft);
                    await ReadMatchesAsync(reader, file, isScript ? WorkspaceSearchHitKind.InstallerScript : WorkspaceSearchHitKind.Text);
                }
                else
                {
                    var fullPath = workspace.CurrentPath(file);
                    await using var input = OpenInput(fullPath);
                    var encoding = await ReadEncodingAsync(input, cancellationToken);
                    if (encoding is not null)
                    {
                        using var reader = new StreamReader(input, encoding, detectEncodingFromByteOrderMarks: false);
                        await ReadMatchesAsync(reader, file, isScript ? WorkspaceSearchHitKind.InstallerScript : WorkspaceSearchHitKind.Text);
                    }
                    else if (options.IncludeBinary && !IsExtractedContainer(workspace, file))
                    {
                        await ReadBinaryMatchesAsync(fullPath, file, isSourceFile: false);
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
            { unreadable++; }

            if (textMatches + binaryMatches + scriptMatches > contentHitsBefore) matchedFiles++;
        }

        // Also scan the root input PE binary (which lives outside Files/) so PE VersionInfo,
        // Authenticode cert publisher names, and root filename are included without duplication.
        if (options.IncludeSourceFile && File.Exists(workspace.Source))
        {
            var sourceFile = new WorkspaceFile(Path.GetFileName(workspace.Source), workspace.SourceSize);
            if (options.IncludeFilenames)
                AddFilenameHits(sourceFile, isSourceFile: true);

            if (options.IncludeBinary && ManagedReader.GetPeArchitecture(workspace.Source) is not null)
            {
                var before = binaryMatches;
                try
                {
                    await ReadBinaryMatchesAsync(workspace.Source, sourceFile, isSourceFile: true);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { unreadable++; }
                if (binaryMatches > before) matchedFiles++;
            }
        }

        return new WorkspaceSearchResult(hits, matches, matchingLines, matchedFiles, unreadable,
            textMatches, binaryMatches, scriptMatches, filenameMatches);

        void AddFilenameHits(WorkspaceFile file, bool isSourceFile)
        {
            var name = file.Name;
            foreach (var (position, matchLength) in matcher.Find(name))
            {
                matches++;
                filenameMatches++;
                if (hits.Count >= DisplayLimit) continue;
                hits.Add(new WorkspaceSearchHit(file, 0, position + 1, name, position, matchLength,
                    WorkspaceSearchHitKind.Filename, ByteOffset: -1, MatchEncoding: "Filename", IsSourceFile: isSourceFile));
            }
        }

        async Task ReadMatchesAsync(TextReader reader, WorkspaceFile file, WorkspaceSearchHitKind kind)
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
                    if (kind == WorkspaceSearchHitKind.InstallerScript) scriptMatches++;
                    else textMatches++;
                    if (hits.Count >= DisplayLimit) continue;
                    var (excerpt, offset, visibleLength) = MakeExcerpt(line, position, matchLength);
                    hits.Add(new WorkspaceSearchHit(file, lineNumber, position + 1, excerpt, offset, visibleLength,
                        kind, ByteOffset: -1, MatchEncoding: "UTF-8"));
                }
            }
        }

        Task ReadBinaryMatchesAsync(string fullPath, WorkspaceFile file, bool isSourceFile) =>
            BinaryStrings.ScanAsync(fullPath, entry =>
            {
                var matched = false;
                var stride = entry.Encoding.Equals("UTF-16LE", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
                foreach (var (position, matchLength) in matcher.Find(entry.Text))
                {
                    if (!matched) { matchingLines++; matched = true; }
                    matches++;
                    binaryMatches++;
                    if (hits.Count >= DisplayLimit) continue;
                    var (excerpt, offset, visibleLength) = MakeExcerpt(entry.Text, position, matchLength);
                    var hitOffset = entry.ByteOffset + (long)position * stride;
                    hits.Add(new WorkspaceSearchHit(file, 0, position + 1, excerpt, offset, visibleLength,
                        WorkspaceSearchHitKind.Binary, ByteOffset: hitOffset, MatchEncoding: entry.Encoding, IsSourceFile: isSourceFile));
                }
                return true;
            }, cancellationToken);
    }

    private static (string Excerpt, int Offset, int VisibleLength) MakeExcerpt(string line, int position, int matchLength)
    {
        var start = Math.Max(0, position - 50);
        var visibleMatch = Math.Min(matchLength, 400);
        var end = Math.Min(line.Length, position + visibleMatch + (matchLength == visibleMatch ? 70 : 0));
        var prefix = start > 0 ? "…" : "";
        var suffix = end < line.Length ? "…" : "";
        return (prefix + line[start..end] + suffix, position - start + prefix.Length, matchLength);
    }

    private static bool IsInstallerScript(string relativePath) =>
        relativePath.StartsWith("Installer script" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        relativePath.StartsWith("Installer script/", StringComparison.OrdinalIgnoreCase);

    private static bool IsExtractedContainer(AnalysisWorkspace workspace, WorkspaceFile file)
    {
        if (!ContainerExtensions.Contains(Path.GetExtension(file.RelativePath))) return false;
        var extractedDir = workspace.OriginalPath(file) + " contents";
        return Directory.Exists(extractedDir);
    }

    private static bool IsIgnoredInNormalizedSearch(char character) =>
        char.IsWhiteSpace(character) || character is '-' or '_' or '.';

    private static string NormalizeForSearch(string value)
    {
        var length = 0;
        foreach (var character in value)
            if (!IsIgnoredInNormalizedSearch(character)) length++;
        if (length == value.Length) return value;

        return string.Create(length, value, static (destination, source) =>
        {
            var index = 0;
            foreach (var character in source)
                if (!IsIgnoredInNormalizedSearch(character)) destination[index++] = character;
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
            _needle = ignoreSpaces ? NormalizeForSearch(query) : query;
            if (_needle.Length == 0) _needle = query;
            _comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        }

        public IEnumerable<(int Start, int Length)> Find(string line)
        {
            var haystack = _ignoreSpaces ? NormalizeForSearch(line) : line;
            if (haystack.Length < _needle.Length) yield break;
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
                    if (!IsIgnoredInNormalizedSearch(line[original++])) normalized++;
                while (original < line.Length && IsIgnoredInNormalizedSearch(line[original])) original++;
                var start = original;
                while (normalized < next)
                    if (!IsIgnoredInNormalizedSearch(line[original++])) normalized++;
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
