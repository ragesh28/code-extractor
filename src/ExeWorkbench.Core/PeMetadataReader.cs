using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text;

namespace ExeWorkbench.Core;

public static class PeMetadataReader
{
    private const int RtVersion = 16;

    public static string? FormatReport(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var pe = new PEReader(stream);
            if (pe.PEHeaders.PEHeader is not { } header) return null;

            var report = new StringBuilder();
            report.AppendLine($"File: {Path.GetFileName(path)}");
            report.AppendLine($"Size: {stream.Length:N0} bytes");
            report.AppendLine($"Architecture: {pe.PEHeaders.CoffHeader.Machine}");
            report.AppendLine($"Format: {(header.Magic == PEMagic.PE32Plus ? "PE32+ (64-bit)" : "PE32 (32-bit)")}");
            report.AppendLine($"Subsystem: {header.Subsystem}");
            report.AppendLine($"Entry point RVA: 0x{header.AddressOfEntryPoint:X}");
            report.AppendLine($"Image base: 0x{header.ImageBase:X}");
            report.AppendLine($"Managed (.NET metadata): {(pe.HasMetadata ? "Yes" : "No")}");

            var versionStrings = ReadVersionStrings(pe);
            if (versionStrings.Count > 0)
            {
                report.AppendLine();
                report.AppendLine("== Version resource (RT_VERSION) ==");
                foreach (var (key, value) in versionStrings)
                    report.AppendLine($"{key}: {value}");
            }

            var pdbPaths = ReadPdbPaths(pe);
            if (pdbPaths.Count > 0)
            {
                report.AppendLine();
                report.AppendLine("== Debug symbols (CodeView RSDS) ==");
                foreach (var pdb in pdbPaths)
                    report.AppendLine(pdb);
            }

            var certInfo = ReadCertificateSummary(stream, header);
            if (certInfo.Count > 0)
            {
                report.AppendLine();
                report.AppendLine("== Authenticode signature directory ==");
                foreach (var line in certInfo)
                    report.AppendLine(line);
            }

            var imports = ReadImportDllNames(pe);
            if (imports.Count > 0)
            {
                report.AppendLine();
                report.AppendLine($"== Imported DLLs ({imports.Count}) ==");
                foreach (var dll in imports.Take(100))
                    report.AppendLine(dll);
            }

            report.AppendLine();
            report.AppendLine($"== Sections ({pe.PEHeaders.SectionHeaders.Length}) ==");
            foreach (var section in pe.PEHeaders.SectionHeaders)
                report.AppendLine($"{section.Name,-10} VA=0x{section.VirtualAddress:X8}  VSize={section.VirtualSize,11:N0}  Raw=0x{section.PointerToRawData:X8}  RSize={section.SizeOfRawData,11:N0}");

            return report.ToString().TrimEnd();
        }
        catch (Exception error) when (error is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static List<(string Key, string Value)> ReadVersionStrings(PEReader pe)
    {
        var results = new List<(string, string)>();
        var dir = pe.PEHeaders.PEHeader?.ResourceTableDirectory ?? default;
        if (dir.Size == 0 || !pe.PEHeaders.TryGetDirectoryOffset(dir, out var rootOffset)) return results;
        var image = pe.GetEntireImage();
        if (rootOffset < 0 || rootOffset >= image.Length) return results;
        var span = image.GetContent().AsSpan();

        var versionDirOffset = FindResourceEntry(span, rootOffset, rootOffset, RtVersion);
        if (versionDirOffset < 0) return results;
        var nameDirOffset = FirstSubDirectory(span, rootOffset, versionDirOffset);
        if (nameDirOffset < 0) return results;
        var dataEntryOffset = FirstDataEntry(span, rootOffset, nameDirOffset);
        if (dataEntryOffset < 0 || dataEntryOffset + 16 > span.Length) return results;

        var dataRva = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(dataEntryOffset, 4));
        var dataSize = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(dataEntryOffset + 4, 4));
        if (dataSize <= 0 || dataSize > 256 * 1024 || !TryRvaToOffset(pe, dataRva, out var dataOffset) ||
            dataOffset + dataSize > span.Length)
            return results;

        ParseVersionBlock(span.Slice(dataOffset, dataSize), results);
        return results;
    }

    private static void ParseVersionBlock(ReadOnlySpan<byte> data, List<(string, string)> results)
    {
        // Locate "StringFileInfo" UTF-16LE node inside VS_VERSIONINFO and read child String entries.
        ReadOnlySpan<byte> marker = "S\0t\0r\0i\0n\0g\0F\0i\0l\0e\0I\0n\0f\0o\0\0\0"u8;
        var idx = data.IndexOf(marker);
        if (idx < 6) return;
        var nodeStart = idx - 6;
        var nodeLength = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(nodeStart, 2));
        if (nodeStart + nodeLength > data.Length) nodeLength = (ushort)(data.Length - nodeStart);

        var pos = Align4(idx + marker.Length);
        var nodeEnd = nodeStart + nodeLength;
        while (pos + 6 <= nodeEnd)
        {
            var tableLen = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2));
            if (tableLen < 6 || pos + tableLen > nodeEnd) break;
            var tableEnd = pos + tableLen;
            var cursor = pos + 6;
            _ = ReadUtf16Z(data, ref cursor, tableEnd); // language-codepage key
            cursor = Align4(cursor);
            while (cursor + 6 <= tableEnd)
            {
                var entryLen = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(cursor, 2));
                var valLen = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(cursor + 2, 2));
                var type = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(cursor + 4, 2));
                if (entryLen < 6 || cursor + entryLen > tableEnd) break;
                var entryEnd = cursor + entryLen;
                var p = cursor + 6;
                var key = ReadUtf16Z(data, ref p, entryEnd);
                p = Align4(p);
                if (type == 1 && valLen > 0 && p < entryEnd)
                {
                    var maxChars = Math.Min((int)valLen, (entryEnd - p) / 2);
                    var value = Encoding.Unicode.GetString(data.Slice(p, maxChars * 2)).TrimEnd('\0');
                    if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrEmpty(value))
                        results.Add((key, value));
                }
                cursor = Align4(entryEnd);
            }
            pos = Align4(tableEnd);
        }
    }

    private static List<string> ReadPdbPaths(PEReader pe)
    {
        var results = new List<string>();
        try
        {
            foreach (var entry in pe.ReadDebugDirectory())
            {
                if (entry.Type != DebugDirectoryEntryType.CodeView) continue;
                var cv = pe.ReadCodeViewDebugDirectoryData(entry);
                if (!string.IsNullOrWhiteSpace(cv.Path)) results.Add(cv.Path);
            }
        }
        catch (BadImageFormatException) { }
        return results;
    }

    private static List<string> ReadCertificateSummary(FileStream stream, PEHeader header)
    {
        var lines = new List<string>();
        var table = header.CertificateTableDirectory;
        if (table.Size <= 8 || table.RelativeVirtualAddress <= 0) return lines;
        long offset = table.RelativeVirtualAddress;
        if (offset + table.Size > stream.Length) return lines;
        lines.Add($"Signed: Yes ({table.Size:N0} bytes at file offset 0x{offset:X})");
        var readSize = Math.Min(table.Size, 512 * 1024);
        stream.Position = offset;
        var data = new byte[readSize];
        var read = stream.Read(data, 0, data.Length);
        // Extract printable organization/publisher strings present in the PKCS#7 certificate blob.
        var pos = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (pos < read)
        {
            if (BinaryStrings.IsPrintableAscii(data[pos]))
            {
                var start = pos;
                while (pos < read && BinaryStrings.IsPrintableAscii(data[pos])) pos++;
                var len = pos - start;
                if (len is >= 4 and <= 120)
                {
                    var text = Encoding.ASCII.GetString(data, start, len);
                    if ((text.Contains("Inc", StringComparison.Ordinal) || text.Contains("LLC", StringComparison.Ordinal) ||
                         text.Contains("Corp", StringComparison.Ordinal) || text.Contains("Ltd", StringComparison.Ordinal) ||
                         text.Contains("DigiCert", StringComparison.Ordinal) || text.Contains("Sectigo", StringComparison.Ordinal) ||
                         text.Contains("GlobalSign", StringComparison.Ordinal) || text.Contains("Microsoft", StringComparison.Ordinal) ||
                         text.Contains("SSL.com", StringComparison.Ordinal) || text.Contains("Cert", StringComparison.OrdinalIgnoreCase)) &&
                        seen.Add(text))
                    {
                        lines.Add($"Certificate text: {text}");
                    }
                }
            }
            else pos++;
        }
        return lines;
    }

    private static List<string> ReadImportDllNames(PEReader pe)
    {
        var results = new List<string>();
        var dir = pe.PEHeaders.PEHeader?.ImportTableDirectory ?? default;
        if (dir.Size == 0 || !TryRvaToOffset(pe, dir.RelativeVirtualAddress, out var offset)) return results;
        var span = pe.GetEntireImage().GetContent().AsSpan();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < 512 && offset + (i + 1) * 20 <= span.Length; i++)
        {
            var entry = span.Slice(offset + i * 20, 20);
            var nameRva = BinaryPrimitives.ReadInt32LittleEndian(entry.Slice(12, 4));
            if (nameRva == 0) break;
            if (!TryRvaToOffset(pe, nameRva, out var nameOffset)) continue;
            var end = nameOffset;
            while (end < span.Length && span[end] != 0 && end - nameOffset < 256) end++;
            var dll = Encoding.ASCII.GetString(span.Slice(nameOffset, end - nameOffset));
            if (!string.IsNullOrWhiteSpace(dll) && seen.Add(dll)) results.Add(dll);
        }
        return results;
    }

    private static int FindResourceEntry(ReadOnlySpan<byte> span, int rootOffset, int dirOffset, int targetId)
    {
        if (dirOffset + 16 > span.Length) return -1;
        var named = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(dirOffset + 12, 2));
        var byId = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(dirOffset + 14, 2));
        var entryPos = dirOffset + 16;
        for (var i = 0; i < named + byId; i++)
        {
            var p = entryPos + i * 8;
            if (p + 8 > span.Length) return -1;
            var nameOrId = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(p, 4));
            var childOffset = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(p + 4, 4));
            if ((nameOrId & 0x80000000) == 0 && nameOrId == targetId && (childOffset & 0x80000000) != 0)
                return rootOffset + (int)(childOffset & 0x7FFFFFFF);
        }
        return -1;
    }

    private static int FirstSubDirectory(ReadOnlySpan<byte> span, int rootOffset, int dirOffset)
    {
        if (dirOffset + 24 > span.Length) return -1;
        var child = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(dirOffset + 20, 4));
        return (child & 0x80000000) != 0 ? rootOffset + (int)(child & 0x7FFFFFFF) : -1;
    }

    private static int FirstDataEntry(ReadOnlySpan<byte> span, int rootOffset, int dirOffset)
    {
        if (dirOffset + 24 > span.Length) return -1;
        var child = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(dirOffset + 20, 4));
        return (child & 0x80000000) == 0 ? rootOffset + (int)child : -1;
    }

    private static bool TryRvaToOffset(PEReader pe, int rva, out int offset)
    {
        offset = -1;
        foreach (var section in pe.PEHeaders.SectionHeaders)
        {
            var size = Math.Max(section.VirtualSize, section.SizeOfRawData);
            if (rva >= section.VirtualAddress && rva < section.VirtualAddress + size)
            {
                var rel = rva - section.VirtualAddress;
                if (rel < section.SizeOfRawData)
                {
                    offset = section.PointerToRawData + rel;
                    return true;
                }
            }
        }
        return false;
    }

    private static string ReadUtf16Z(ReadOnlySpan<byte> data, ref int pos, int end)
    {
        var start = pos;
        while (pos + 1 < end && (data[pos] != 0 || data[pos + 1] != 0)) pos += 2;
        var text = Encoding.Unicode.GetString(data.Slice(start, pos - start));
        if (pos + 1 < end) pos += 2;
        return text;
    }

    private static int Align4(int value) => (value + 3) & ~3;
}
