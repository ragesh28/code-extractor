using System.Buffers.Binary;
using System.Text.Json;

namespace ExeWorkbench.Core;

internal static class AsarReader
{
    public static async Task<string> ExtractAsync(string source, string destination, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(source, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 65536, useAsync: true);
        var archiveSize = stream.Length;
        if (archiveSize < 16) throw new InvalidDataException("ASAR archive is too small.");

        var prefix = new byte[16];
        await stream.ReadExactlyAsync(prefix, cancellationToken);
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(4, 4));
        var jsonSize = BinaryPrimitives.ReadUInt32LittleEndian(prefix.AsSpan(12, 4));
        if (jsonSize == 0 || jsonSize > 64 * 1024 * 1024 || headerSize > archiveSize)
            throw new InvalidDataException("ASAR header is invalid or exceeds limits.");

        var headerBytes = new byte[jsonSize];
        await stream.ReadExactlyAsync(headerBytes, cancellationToken);
        var dataOffset = 8L + headerSize;

        using var doc = JsonDocument.Parse(headerBytes);
        Directory.CreateDirectory(destination);
        var count = 0;
        var skipped = 0;
        long totalBytes = 0;
        var entries = new List<(string Relative, long Offset, long Size)>();

        Collect(doc.RootElement, "");
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (count >= InstallerReader.MaximumEntries || entry.Size > InstallerReader.MaximumFileSize ||
                totalBytes > InstallerReader.MaximumFolderSize - entry.Size ||
                entry.Offset < 0 || dataOffset + entry.Offset + entry.Size > archiveSize)
            {
                skipped++;
                continue;
            }
            string outputPath;
            try { outputPath = WorkspacePaths.Resolve(destination, entry.Relative); }
            catch (InvalidDataException) { skipped++; continue; }

            try
            {
                await using var output = WorkspacePaths.CreateFile(outputPath);
                if (entry.Size > 0)
                {
                    stream.Position = dataOffset + entry.Offset;
                    await CopyExactAsync(stream, output, entry.Size, cancellationToken);
                }
                count++;
                totalBytes += entry.Size;
            }
            catch (IOException) { skipped++; }
        }

        return JsonSerializer.Serialize(new { count, bytes = totalBytes, skipped, engine = "built-in" });

        void Collect(JsonElement node, string prefixPath)
        {
            if (!node.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object) return;
            foreach (var property in files.EnumerateObject())
            {
                var rel = string.IsNullOrEmpty(prefixPath) ? property.Name : $"{prefixPath}/{property.Name}";
                var item = property.Value;
                if (item.TryGetProperty("files", out _))
                {
                    Collect(item, rel);
                    continue;
                }
                if (item.TryGetProperty("link", out _) ||
                    (item.TryGetProperty("unpacked", out var unpacked) && unpacked.ValueKind == JsonValueKind.True))
                {
                    skipped++;
                    continue;
                }
                if (!item.TryGetProperty("size", out var sizeElement) || !sizeElement.TryGetInt64(out var size) || size < 0)
                {
                    skipped++;
                    continue;
                }
                if (!item.TryGetProperty("offset", out var offsetElement))
                {
                    skipped++;
                    continue;
                }
                var parsed = offsetElement.ValueKind == JsonValueKind.String
                    ? long.TryParse(offsetElement.GetString(), out var offStr) ? offStr : -1
                    : offsetElement.TryGetInt64(out var offNum) ? offNum : -1;
                if (parsed < 0) { skipped++; continue; }
                entries.Add((rel, parsed, size));
            }
        }
    }

    private static async Task CopyExactAsync(Stream input, Stream output, long size, CancellationToken cancellationToken)
    {
        var buffer = new byte[65536];
        var remaining = size;
        while (remaining > 0)
        {
            var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken);
            if (read == 0) throw new EndOfStreamException("ASAR archive ended unexpectedly.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            remaining -= read;
        }
    }
}
