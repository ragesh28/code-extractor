using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Text;

namespace ExeWorkbench.Core;

internal static class NsisHeaderReader
{
    private const int MaximumHeaderBytes = 16 * 1024 * 1024;
    private const int MaximumOutputBytes = 8 * 1024 * 1024;
    private const uint CompressedFlag = 0x80000000;
    private static ReadOnlySpan<byte> Magic => [0xEF, 0xBE, 0xAD, 0xDE, (byte)'N', (byte)'u', (byte)'l', (byte)'l', (byte)'s', (byte)'o', (byte)'f', (byte)'t', (byte)'I', (byte)'n', (byte)'s', (byte)'t'];

    public static async Task<int> ExtractAllAsync(string source, AnalysisWorkspace workspace, CancellationToken cancellationToken)
    {
        var extracted = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scriptRoot = Path.Combine(workspace.FilesRoot, "Installer script");

        if (File.Exists(source) && Path.GetExtension(source).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            if (await TryExtractOneAsync(source, scriptRoot, Path.GetFileName(source), seen, workspace.Notes, cancellationToken))
                extracted++;
        }

        if (Directory.Exists(workspace.FilesRoot))
        {
            var executables = Directory.EnumerateFiles(workspace.FilesRoot, "*.exe", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true
            }).Take(200).ToList();

            foreach (var exe in executables)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var label = Path.GetFileName(exe);
                if (await TryExtractOneAsync(exe, scriptRoot, label, seen, workspace.Notes, cancellationToken))
                    extracted++;
            }
        }

        return extracted;
    }

    public static IReadOnlyList<string>? ReadStrings(string exePath, out string? note)
    {
        note = null;
        try
        {
            using var stream = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var headerOffset = FindHeaderOffset(stream);
            if (headerOffset < 0) return null;

            stream.Position = headerOffset;
            Span<byte> first = stackalloc byte[32];
            if (stream.Read(first) < first.Length) return null;

            var headerLength = BinaryPrimitives.ReadUInt32LittleEndian(first.Slice(20, 4));
            var archiveLength = BinaryPrimitives.ReadUInt32LittleEndian(first.Slice(24, 4));
            var blockWord = BinaryPrimitives.ReadUInt32LittleEndian(first.Slice(28, 4));
            if (headerLength is 0 or > MaximumHeaderBytes || archiveLength == 0) return null;

            var isCompressed = (blockWord & CompressedFlag) != 0;
            var blockSize = blockWord & ~CompressedFlag;
            if (blockSize == 0 || blockSize > MaximumHeaderBytes || blockSize > stream.Length - stream.Position)
            {
                note = "NSIS header uses solid or unsupported compression; script strings were skipped.";
                return null;
            }

            var block = new byte[blockSize];
            stream.ReadExactly(block);

            byte[] header;
            if (isCompressed)
            {
                try
                {
                    using var input = new MemoryStream(block);
                    using var deflate = new DeflateStream(input, CompressionMode.Decompress);
                    using var output = new MemoryStream((int)Math.Min(headerLength, MaximumHeaderBytes));
                    CopyExactBounded(deflate, output, MaximumHeaderBytes);
                    header = output.ToArray();
                }
                catch (InvalidDataException)
                {
                    note = "NSIS script header is not Deflate-compressed (possibly LZMA or BZip2); script strings were skipped.";
                    return null;
                }
            }
            else
            {
                header = block;
            }

            if (header.Length < 68) return null;
            var flags = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
            var stringsOffset = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4 + 3 * 8, 4));
            var langTablesOffset = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4 + 4 * 8, 4));
            if (stringsOffset <= 0 || stringsOffset >= header.Length ||
                langTablesOffset <= stringsOffset || langTablesOffset > header.Length)
            {
                // Fallback: extract printable UTF-16LE runs across the decompressed header.
                return ExtractFallbackStrings(header, isUnicode: true);
            }

            var table = header.AsSpan(stringsOffset, langTablesOffset - stringsOffset);
            var isUnicode = LooksUnicode(table);
            _ = flags;
            return isUnicode ? ParseUtf16Table(table) : ParseAnsiTable(table);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            note = $"Could not read NSIS header from {Path.GetFileName(exePath)}: {error.Message}";
            return null;
        }
    }

    private static async Task<bool> TryExtractOneAsync(string exePath, string scriptRoot, string baseLabel,
        HashSet<string> usedNames, List<string> notes, CancellationToken cancellationToken)
    {
        var strings = ReadStrings(exePath, out var note);
        if (note is not null) notes.Add(note);
        if (strings is null || strings.Count == 0) return false;

        Directory.CreateDirectory(scriptRoot);
        var fileName = UniqueName(baseLabel + ".nsis-strings.txt", usedNames);
        var destination = WorkspacePaths.Resolve(scriptRoot, fileName);

        await using var output = WorkspacePaths.CreateFile(destination);
        await using var writer = new StreamWriter(output, new UTF8Encoding(false));
        long written = 0;
        foreach (var entry in strings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lineBytes = Encoding.UTF8.GetByteCount(entry) + Environment.NewLine.Length;
            if (written + lineBytes > MaximumOutputBytes) break;
            await writer.WriteLineAsync(entry);
            written += lineBytes;
        }
        await writer.FlushAsync(cancellationToken);
        return true;
    }

    private static string UniqueName(string candidate, HashSet<string> used)
    {
        var clean = string.Concat(candidate.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        if (used.Add(clean)) return clean;
        var stem = Path.GetFileNameWithoutExtension(clean);
        var ext = Path.GetExtension(clean);
        for (var i = 2; ; i++)
        {
            var next = $"{stem} ({i}){ext}";
            if (used.Add(next)) return next;
        }
    }

    private static long FindHeaderOffset(FileStream stream)
    {
        // First check the exact PE overlay boundary where NSIS appends its firstheader.
        long overlayStart = 0;
        try
        {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            foreach (var section in pe.PEHeaders.SectionHeaders)
            {
                var end = (long)section.PointerToRawData + section.SizeOfRawData;
                if (end > overlayStart) overlayStart = end;
            }
        }
        catch (BadImageFormatException) { return -1; }

        Span<byte> probe = stackalloc byte[20];
        if (overlayStart > 0 && overlayStart + 32 <= stream.Length)
        {
            stream.Position = overlayStart;
            if (stream.Read(probe) == probe.Length && probe.Slice(4, 16).SequenceEqual(Magic))
                return overlayStart;
        }

        // Fall back to scanning the first 2 MiB after the PE sections for aligned NSIS signatures.
        var scanLimit = Math.Min(stream.Length, overlayStart + 2 * 1024 * 1024);
        var buffer = new byte[65536];
        for (var pos = Math.Max(0, overlayStart); pos + 32 <= scanLimit; pos += buffer.Length - 32)
        {
            stream.Position = pos;
            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, scanLimit - pos));
            for (var i = 0; i + 28 <= read; i += 4)
            {
                if (buffer.AsSpan(i + 4, 16).SequenceEqual(Magic))
                    return pos + i;
            }
            if (pos + read >= scanLimit) break;
        }
        return -1;
    }

    private static bool LooksUnicode(ReadOnlySpan<byte> table)
    {
        var sample = table[..Math.Min(table.Length, 4096)];
        var oddZeroes = 0;
        var pairs = sample.Length / 2;
        for (var i = 1; i < sample.Length; i += 2)
            if (sample[i] == 0) oddZeroes++;
        return pairs > 0 && oddZeroes > pairs / 4;
    }

    private static List<string> ParseUtf16Table(ReadOnlySpan<byte> table)
    {
        var results = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i + 1 < table.Length; i += 2)
        {
            var code = BinaryPrimitives.ReadUInt16LittleEndian(table.Slice(i, 2));
            if (code == 0)
            {
                Flush(current, results);
                continue;
            }
            // Skip NSIS variable/language/shell-constant escape tokens (0x0001..0x0004 followed by 1 UTF-16 code unit).
            if (code is >= 1 and <= 4)
            {
                i += 2;
                continue;
            }
            if (code >= 0x20 || code == '\t')
                current.Append((char)code);
        }
        Flush(current, results);
        return results;
    }

    private static List<string> ParseAnsiTable(ReadOnlySpan<byte> table)
    {
        var results = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < table.Length; i++)
        {
            var b = table[i];
            if (b == 0)
            {
                Flush(current, results);
                continue;
            }
            if (b is >= 1 and <= 4)
            {
                i++;
                continue;
            }
            if (b is >= 0x20 and <= 0x7E || b == '\t')
                current.Append((char)b);
        }
        Flush(current, results);
        return results;
    }

    private static List<string> ExtractFallbackStrings(ReadOnlySpan<byte> header, bool isUnicode) =>
        isUnicode ? ParseUtf16Table(header) : ParseAnsiTable(header);

    private static void Flush(StringBuilder current, List<string> results)
    {
        if (current.Length > 0)
        {
            var text = current.ToString();
            if (!string.IsNullOrWhiteSpace(text)) results.Add(text);
            current.Clear();
        }
    }

    private static void CopyExactBounded(Stream source, Stream destination, int maxBytes)
    {
        var buffer = new byte[16384];
        var total = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes) throw new InvalidDataException("NSIS header exceeded maximum size.");
            destination.Write(buffer, 0, read);
        }
    }
}
