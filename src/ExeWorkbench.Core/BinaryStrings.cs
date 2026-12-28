using System.Text;

namespace ExeWorkbench.Core;

public sealed record BinaryStringEntry(long ByteOffset, string Encoding, string Text);

public static class BinaryStrings
{
    public const int DefaultMinLength = 4;
    public const int MaxRunLength = 8192;
    public const long DefaultMaxScanBytes = 512L * 1024 * 1024;
    private const int ChunkSize = 1024 * 1024;

    public static bool IsPrintableAscii(byte value) => value is >= 0x20 and <= 0x7E;

    public static async Task ScanAsync(string path, Func<BinaryStringEntry, bool> onString,
        CancellationToken cancellationToken, int minLength = DefaultMinLength, long maxBytes = DefaultMaxScanBytes)
    {
        var length = new FileInfo(path).Length;
        var limit = Math.Min(length, maxBytes);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 65536, useAsync: true);

        var buffer = new byte[ChunkSize];
        var ascii = new RunBuffer(maxRunLength: MaxRunLength, encoding: "ASCII");
        var utf16Even = new RunBuffer(maxRunLength: MaxRunLength, encoding: "UTF-16LE");
        var utf16Odd = new RunBuffer(maxRunLength: MaxRunLength, encoding: "UTF-16LE");
        long filePos = 0;
        byte pendingLowByte = 0;
        var hasPending = false;
        var stopped = false;

        while (filePos < limit && !stopped)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var toRead = (int)Math.Min(buffer.Length, limit - filePos);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken);
            if (read == 0) break;

            for (var i = 0; i < read; i++)
            {
                var abs = filePos + i;
                var b = buffer[i];

                // ASCII run
                if (IsPrintableAscii(b))
                {
                    if (!ascii.Append(abs, (char)b))
                    {
                        if (!Flush(ascii)) { stopped = true; break; }
                        ascii.Append(abs, (char)b);
                    }
                }
                else if (ascii.Length > 0 && !Flush(ascii)) { stopped = true; break; }

                // UTF-16LE pairs across both even and odd alignments
                if (hasPending)
                {
                    var pairStart = abs - 1;
                    var isEven = (pairStart & 1) == 0;
                    var target = isEven ? utf16Even : utf16Odd;
                    if (b == 0 && IsPrintableAscii(pendingLowByte))
                    {
                        if (!target.Append(pairStart, (char)pendingLowByte))
                        {
                            if (!Flush(target)) { stopped = true; break; }
                            target.Append(pairStart, (char)pendingLowByte);
                        }
                    }
                    else if (target.Length > 0 && !Flush(target)) { stopped = true; break; }
                }

                pendingLowByte = b;
                hasPending = true;
            }

            filePos += read;
        }

        if (!stopped)
        {
            if (Flush(ascii) && Flush(utf16Even))
                Flush(utf16Odd);
        }

        bool Flush(RunBuffer run)
        {
            if (run.Length >= minLength)
            {
                var entry = new BinaryStringEntry(run.StartOffset, run.Encoding, run.Consume());
                return onString(entry);
            }
            run.Clear();
            return true;
        }
    }

    public static async Task<string> ReadStringsPreviewAsync(string path, CancellationToken cancellationToken,
        int maxEntries = 2500, int minLength = DefaultMinLength, long maxScanBytes = 64L * 1024 * 1024)
    {
        var info = new FileInfo(path);
        var builder = new StringBuilder();
        builder.AppendLine($"Binary strings · {info.Name} ({info.Length:N0} bytes)");
        builder.AppendLine($"Showing up to {maxEntries:N0} ASCII / UTF-16LE strings (min length {minLength})");
        if (info.Length > maxScanBytes)
            builder.AppendLine($"Scan capped at first {maxScanBytes / (1024 * 1024)} MiB for preview.");
        builder.AppendLine();

        var count = 0;
        var truncated = false;
        await ScanAsync(path, entry =>
        {
            if (count >= maxEntries)
            {
                truncated = true;
                return false;
            }
            builder.AppendLine($"0x{entry.ByteOffset:X8}  [{entry.Encoding,-8}]  {entry.Text}");
            count++;
            return true;
        }, cancellationToken, minLength, maxScanBytes);

        if (count == 0) builder.AppendLine("No printable ASCII or UTF-16LE strings found.");
        else if (truncated) builder.AppendLine($"\r\n… truncated after {count:N0} strings. Use Workspace Search (Ctrl+F) to search the full file.");
        return builder.ToString();
    }

    public static async Task<string> ReadContextAsync(string path, long offset, string encoding,
        CancellationToken cancellationToken, int windowBytes = 320)
    {
        var length = new FileInfo(path).Length;
        var start = Math.Max(0, offset - windowBytes / 2);
        var count = (int)Math.Min(windowBytes, length - start);
        if (count <= 0) return "";
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 4096, useAsync: true);
        stream.Position = start;
        var data = new byte[count];
        await stream.ReadExactlyAsync(data, cancellationToken);

        var text = new StringBuilder();
        if (encoding.Equals("UTF-16LE", StringComparison.OrdinalIgnoreCase))
        {
            var align = (int)((offset - start) & 1);
            for (var i = align; i + 1 < data.Length; i += 2)
            {
                var value = (ushort)(data[i] | (data[i + 1] << 8));
                text.Append(value is >= 0x20 and <= 0x7E ? (char)value : '.');
            }
        }
        else
        {
            foreach (var b in data)
                text.Append(IsPrintableAscii(b) ? (char)b : '.');
        }
        return text.ToString();
    }

    private sealed class RunBuffer(int maxRunLength, string encoding)
    {
        private readonly char[] _chars = new char[maxRunLength];
        public string Encoding { get; } = encoding;
        public long StartOffset { get; private set; }
        public int Length { get; private set; }

        public bool Append(long offset, char ch)
        {
            if (Length >= _chars.Length) return false;
            if (Length == 0) StartOffset = offset;
            _chars[Length++] = ch;
            return true;
        }

        public string Consume()
        {
            var value = new string(_chars, 0, Length);
            Length = 0;
            return value;
        }

        public void Clear() => Length = 0;
    }
}
