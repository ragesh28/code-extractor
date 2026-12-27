using System.Globalization;
using System.Text;

namespace ExeWorkbench.Core;

public sealed record WorkspaceFile(string RelativePath, long Size)
{
    public string Name => Path.GetFileName(RelativePath);
}
public sealed record FilePreview(string Text, Encoding? Encoding);
public sealed record LicenseFinding(string Title, string RelativePath, int Line, string Evidence, string Engine)
{
    public string Name => Path.GetFileName(RelativePath);
}
public sealed record AnalysisReport(string Name, string Text);

public sealed class AnalysisWorkspace(string source, string root)
{
    public const int EditorTextLimit = 4 * 1024 * 1024;
    public string Source { get; } = source;
    public string Root { get; } = root;
    public string FilesRoot => Path.Combine(Root, "Files");
    public string EditsRoot => Path.Combine(Root, "Edited copies");
    public string Format { get; internal set; } = "Unrecognized";
    public string Fingerprint { get; internal set; } = "";
    public long SourceSize { get; internal set; }
    public bool RestoredEdits { get; internal set; }
    public List<AnalysisReport> Reports { get; } = [];
    public List<LicenseFinding> Licenses { get; } = [];
    public List<string> Notes { get; } = [];

    public IReadOnlyList<WorkspaceFile> GetFiles() => Directory.EnumerateFiles(FilesRoot, "*", new EnumerationOptions
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    }).Select(path => new WorkspaceFile(Path.GetRelativePath(FilesRoot, path), new FileInfo(path).Length))
      .OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();

    public string OriginalPath(WorkspaceFile file) => WorkspacePaths.Resolve(FilesRoot, file.RelativePath);

    public string CurrentPath(WorkspaceFile file)
    {
        var editedPath = WorkspacePaths.Resolve(EditsRoot, file.RelativePath);
        return File.Exists(editedPath) ? editedPath : OriginalPath(file);
    }

    public Task<string> SaveCopyAsync(WorkspaceFile file, string text, Encoding encoding) =>
        SaveCopyAsync(file, async stream =>
        {
            await using var writer = new StreamWriter(stream, encoding, leaveOpen: true);
            await writer.WriteAsync(text);
        }, CancellationToken.None);

    internal async Task<string> SaveCopyAsync(WorkspaceFile file, Func<Stream, Task> write, CancellationToken cancellationToken)
    {
        var destination = WorkspacePaths.Resolve(EditsRoot, file.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = WorkspacePaths.CreateFile(temporary))
                await write(output);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
            return destination;
        }
        finally { File.Delete(temporary); }
    }

    public async Task<string> ExportAsync(string parent, CancellationToken cancellationToken)
    {
        var exportName = Path.GetFileNameWithoutExtension(Source) + " - recovered files";
        var staging = Path.Combine(parent, ".ExeWorkbench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            foreach (var file in GetFiles())
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var input = File.OpenRead(CurrentPath(file));
                await using var output = WorkspacePaths.CreateFile(WorkspacePaths.Resolve(staging, file.RelativePath));
                await input.CopyToAsync(output, cancellationToken);
            }
            for (var suffix = 1; ; suffix++)
            {
                var destination = Path.Combine(parent, suffix == 1 ? exportName : $"{exportName} ({suffix})");
                try { Directory.Move(staging, destination); return destination; }
                catch (IOException) when (Directory.Exists(destination) || File.Exists(destination)) { }
            }
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
    }

    public static async Task<FilePreview> PreviewAsync(string path, CancellationToken cancellationToken = default)
    {
        const int maxPreview = EditorTextLimit;
        await using var input = File.OpenRead(path);
        var previewSize = (int)Math.Min(input.Length, input.Length > maxPreview ? 65536 : maxPreview);
        var data = new byte[previewSize];
        await input.ReadExactlyAsync(data, cancellationToken);
        if (TryDecode(data, complete: input.Length <= maxPreview) is { } text)
            return input.Length <= maxPreview ? text : new FilePreview(
                "Read-only text preview · first 64 KiB of this file\r\n\r\n" + text.Text, null);

        var display = new StringBuilder(input.Length > maxPreview
            ? "This file exceeds the 4 MB editor limit. The first 256 bytes are shown.\r\n\r\n"
            : "Binary preview · first 256 bytes\r\n\r\n");
        for (var offset = 0; offset < Math.Min(256, data.Length); offset += 16)
        {
            var count = Math.Min(16, data.Length - offset);
            var bytes = data.AsSpan(offset, count);
            var hex = string.Join(' ', Convert.ToHexString(bytes).Chunk(2).Select(pair => new string(pair)));
            display.AppendLine($"{offset:X8}    {hex,-47}    {new string(bytes.ToArray().Select(b => b is >= 32 and <= 126 ? (char)b : '.').ToArray())}");
        }
        return new FilePreview(display.ToString(), null);
    }

    internal static FilePreview? TryDecode(byte[] data, bool complete = true)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        // Check the longer BOMs first. Preserve the detected encoding when saving edits.
        Encoding[] encodings = [new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
            new UTF8Encoding(true, true), new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true)];
        var encoding = encodings.FirstOrDefault(candidate => data.AsSpan().StartsWith(candidate.GetPreamble()));
        try
        {
            if (encoding is not null)
                return ValidateText(Decode(encoding, data.AsSpan(encoding.GetPreamble().Length), complete), encoding);
            encoding = new UTF8Encoding(false, true);
            return ValidateText(Decode(encoding, data, complete), encoding);
        }
        catch (DecoderFallbackException)
        {
            if (encoding?.GetPreamble().Length > 0) return null;
            encoding = Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            try { return ValidateText(encoding.GetString(data), encoding); }
            catch (DecoderFallbackException) { return null; }
        }
    }

    private static string Decode(Encoding encoding, ReadOnlySpan<byte> data, bool complete)
    {
        if (complete) return encoding.GetString(data);
        var buffer = new char[encoding.GetMaxCharCount(data.Length)];
        var written = encoding.GetDecoder().GetChars(data, buffer, flush: false);
        return new string(buffer, 0, written);
    }

    private static FilePreview? ValidateText(string text, Encoding encoding)
    {
        if (text.Contains('\0') || text.Count(ch => char.IsControl(ch) && ch is not ('\r' or '\n' or '\t' or '\f')) > text.Length / 100)
            return null;
        return new FilePreview(text, encoding);
    }
}

internal static class WorkspacePaths
{
    public static readonly string LocalRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ExeWorkbench");

    public static string NewWorkspace() => Directory.CreateDirectory(Path.Combine(LocalRoot, "Workspaces",
        DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public static string Resolve(string root, string relative)
    {
        var parts = relative.Split(['/', '\\']);
        if (parts.Any(part => part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || IsDeviceName(part)))
            throw new InvalidDataException($"Unsafe file name: {relative}");
        return Path.Combine(root, Path.Combine(parts));
    }

    private static bool IsDeviceName(string part)
    {
        var name = part.Split('.')[0].TrimEnd().ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
             "123456789¹²³".Contains(name[3]));
    }

    public static FileStream CreateFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
    }

    public static async Task<long> CopyBoundedAsync(Stream source, Stream target, long limit, CancellationToken cancellationToken)
    {
        var buffer = new byte[65536];
        long total = 0;
        int count;
        while ((count = await source.ReadAsync(buffer, cancellationToken)) != 0)
        {
            total += count;
            if (total > limit) throw new InvalidDataException("An extracted file exceeded its listed size.");
            await target.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
        }
        return total;
    }
}
