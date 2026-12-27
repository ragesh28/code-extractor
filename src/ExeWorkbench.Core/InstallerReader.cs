using System.ComponentModel;
using System.Globalization;

namespace ExeWorkbench.Core;

internal static class InstallerReader
{
    internal const int MaximumEntries = 15000;
    internal const long MaximumFileSize = 512L * 1024 * 1024;
    internal const long MaximumFolderSize = 1024L * 1024 * 1024;
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan ExtractionTimeout = TimeSpan.FromMinutes(2);

    public static async Task<string?> ExtractAsync(string source, AnalysisWorkspace workspace, IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        return await ExtractAsync(source, Path.Combine(workspace.FilesRoot, "Extracted files"), workspace,
            progress, cancellationToken, topLevel: true);
    }

    internal static async Task<string?> ExtractAsync(string source, string root, AnalysisWorkspace workspace,
        IProgress<string>? progress, CancellationToken cancellationToken, bool topLevel = false)
    {
        if (ExternalTools.SevenZip is { } sevenZip)
        {
            var archive = await ListAsync(sevenZip, source, cancellationToken);
            if (archive is not null)
            {
                var isMsi = Path.GetExtension(source).Equals(".msi", StringComparison.OrdinalIgnoreCase);
                using var msi = isMsi ? MsiReader.Open(source) : null;
                var fileNames = msi?.PayloadNames();
                if (archive.Type.Equals("Cab", StringComparison.OrdinalIgnoreCase) && fileNames is null)
                {
                    var sibling = Directory.EnumerateFiles(Path.GetDirectoryName(source)!, "*.msi").FirstOrDefault();
                    using var siblingMsi = sibling is null ? null : MsiReader.Open(sibling);
                    fileNames = siblingMsi?.PayloadNames();
                }
                await ExtractArchiveAsync(sevenZip, source, root, archive, workspace.Notes, progress, cancellationToken, fileNames);
                if (isMsi)
                {
                    if (msi is not null) await msi.CollectDetailsAsync(workspace, topLevel ? workspace.FilesRoot : root, cancellationToken);
                    var cabinets = Directory.Exists(root)
                        ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(IsCabinet).Take(10).ToArray() : [];
                    foreach (var cab in cabinets)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var cabinet = await ListAsync(sevenZip, cab, cancellationToken);
                        if (cabinet is not null)
                            await ExtractArchiveAsync(sevenZip, cab, cab + " contents", cabinet, workspace.Notes, progress, cancellationToken, fileNames);
                    }
                    if (topLevel) workspace.Notes.Add("MSI names are restored from its File table when available. External cabinet files can be opened separately.");
                    return "Windows Installer (MSI)";
                }
                return archive.Type.Equals("Nsis", StringComparison.OrdinalIgnoreCase) ? "NSIS installer" : $"{archive.Type} archive";
            }
        }
        else workspace.Notes.Add("7-Zip is unavailable. Install the official Windows 7-Zip to open supported installers.");

        if (!topLevel || !Path.GetExtension(source).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return null;

        if (await PackageTools.TryInnoUnpackAsync(source, root, workspace, progress, cancellationToken))
            return "Inno Setup installer";
        if (ExternalTools.Inno is not { } inno) return null;
        var listing = await ExternalTools.CaptureAsync(inno,
            ["--list", "--list-sizes", "--silent", "--exclude-temp", "--color=0", "--progress=0", "--no-extract-unknown", "--", source],
            ListTimeout, cancellationToken);
        if (listing.ExitCode != 0) return null;

        var files = listing.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (files.Length is 0 or > MaximumEntries)
        {
            workspace.Notes.Add("Inno Setup was recognized, but its member list was empty or beyond the extraction limit.");
            return "Inno Setup installer";
        }
        long total = 0;
        foreach (var file in files)
        {
            var separator = file.IndexOf(' ');
            if (separator < 1 || !long.TryParse(file.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var size))
                throw new InvalidDataException("The Inno Setup file list could not be read.");
            if (size > MaximumFileSize || total > MaximumFolderSize - size)
                throw new InvalidDataException("The Inno Setup payload exceeds the extraction limit.");
            total += size;
            _ = WorkspacePaths.Resolve(root, file[(separator + 1)..]);
        }
        Directory.CreateDirectory(root);
        progress?.Report("Extracting Inno Setup files…");
        var result = await ExternalTools.CaptureAsync(inno, ["--extract", "--exclude-temp", "--silent", "--color=0", "--progress=0",
            "--no-extract-unknown", "--output-dir", root, "--", source],
            ExtractionTimeout, cancellationToken);
        if (result.ExitCode != 0) workspace.Notes.Add("Inno Setup extraction was incomplete. " + result.Error);
        return "Inno Setup installer";
    }

    private static async Task<Archive?> ListAsync(ToolCommand command, string source, CancellationToken cancellationToken)
    {
        var result = await ExternalTools.CaptureAsync(command, ["l", "-slt", "-sccUTF-8", "-p-", "--", source],
            ListTimeout, cancellationToken, outputLimit: 12 * 1024 * 1024);
        if (result.ExitCode != 0) return null;
        var lines = result.Output.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
        var header = Array.IndexOf(lines, "----------");
        if (header < 0) return null;
        var type = lines.Take(header).LastOrDefault(line => line.StartsWith("Type = ", StringComparison.Ordinal))?[7..];
        if (type is null or "PE" or "TE" or "ELF" or "COFF") return null;

        var entries = new List<ArchiveEntry>();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines.Skip(header + 1).Append(""))
        {
            var separator = line.IndexOf(" = ", StringComparison.Ordinal);
            if (separator > 0) fields.TryAdd(line[..separator], line[(separator + 3)..]);
            if (line.Length != 0) continue;
            if (fields.TryGetValue("Path", out var path) && fields.GetValueOrDefault("Folder") != "+" &&
                !(fields.GetValueOrDefault("Attributes") ?? "").StartsWith('D'))
            {
                var hasSize = long.TryParse(fields.GetValueOrDefault("Size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size);
                if (hasSize || type == "Nsis")
                    entries.Add(new ArchiveEntry(path, hasSize ? size : null, fields.GetValueOrDefault("Encrypted") == "+" ||
                        fields.ContainsKey("Symbolic Link") || fields.ContainsKey("Hard Link") || fields.GetValueOrDefault("Alternate Stream") == "+"));
            }
            fields.Clear();
        }
        return new Archive(type, entries);
    }

    private static async Task ExtractArchiveAsync(ToolCommand command, string source, string root, Archive archive,
        List<string> notes, IProgress<string>? progress, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? names = null)
    {
        if (archive.Entries.Count == 0)
        {
            notes.Add("The archive contains no readable file entries.");
            return;
        }
        var entries = archive.Entries;
        var sized = entries.Where(entry => entry.Size.HasValue).ToList();
        long extractedBytes = 0;
        if (sized.Count > 0 && (archive.Type is "Nsis" or "7z" or "Cab" or "Compound") &&
            await TryExtractBatchAsync(command, source, root, sized, progress, cancellationToken, names))
        {
            entries = entries.Where(entry => !entry.Size.HasValue).ToList();
            extractedBytes = sized.Sum(entry => entry.Size!.Value);
        }

        var duplicates = archive.Entries.GroupBy(entry => entry.Path.Replace('/', '\\'), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;
        var index = 0;
        foreach (var entry in entries.Take(MaximumEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Unsupported || entry.Size > MaximumFileSize || extractedBytes > MaximumFolderSize - entry.Size ||
                extractedBytes >= MaximumFolderSize || duplicates.Contains(entry.Path.Replace('/', '\\')))
            { skipped++; continue; }

            string destination;
            try
            {
                _ = WorkspacePaths.Resolve(root, entry.Path);
                destination = WorkspacePaths.Resolve(root, names?.GetValueOrDefault(Path.GetFileName(entry.Path)) ?? entry.Path);
            }
            catch (InvalidDataException) { skipped++; continue; }
            progress?.Report($"Extracting {++index} of {Math.Min(archive.Entries.Count, MaximumEntries)} · {Path.GetFileName(entry.Path)}");
            var created = false;
            try
            {
                await using (var output = WorkspacePaths.CreateFile(destination))
                {
                    created = true;
                    var result = await ExternalTools.RunAsync(command,
                        ["x", "-so", "-spd", "-ssc", "-y", "-p-", "-sccUTF-8", "--", source, entry.Path],
                        output, entry.Size ?? Math.Min(MaximumFileSize, MaximumFolderSize - extractedBytes), ExtractionTimeout, cancellationToken);
                    if (result.ExitCode != 0 || (entry.Size.HasValue && output.Length != entry.Size))
                        throw new InvalidDataException(result.Error.Length > 0 ? result.Error : "The extracted size differs from the archive listing.");
                    extractedBytes += output.Length;
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or UnauthorizedAccessException or Win32Exception)
            {
                if (created) File.Delete(destination);
                skipped++;
                if (skipped <= 3) notes.Add($"Could not extract {entry.Path}: {error.Message}");
            }
        }
        skipped += Math.Max(0, entries.Count - MaximumEntries);
        if (skipped > 0) notes.Add($"{skipped} archive entries were skipped due to names, protection, extraction errors, or size limits.");
    }

    private static async Task<bool> TryExtractBatchAsync(ToolCommand command, string source, string root,
        IReadOnlyList<ArchiveEntry> entries, IProgress<string>? progress, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? names)
    {
        // Batch extraction avoids replaying solid LZMA data for every member.
        if (entries.Count > MaximumEntries || entries.Any(entry => entry.Unsupported || entry.Size > MaximumFileSize) ||
            entries.Sum(entry => entry.Size) > MaximumFolderSize) return false;
        var token = Guid.NewGuid().ToString("N");
        var stage = root + "-" + token;
        var mapped = stage + "-mapped";
        var manifest = stage + ".txt";
        var expected = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var entry in entries)
            {
                if (!expected.TryAdd(WorkspacePaths.Resolve(stage, entry.Path), entry.Size!.Value)) return false;
            }
            foreach (var output in expected.Keys)
                for (var parent = Path.GetDirectoryName(output); parent != stage; parent = Path.GetDirectoryName(parent!)!)
                    if (expected.ContainsKey(parent!)) return false;
            Directory.CreateDirectory(stage);
            await File.WriteAllLinesAsync(manifest, entries.Select(entry => entry.Path), cancellationToken);
            progress?.Report($"Extracting {entries.Count:N0} files from {Path.GetFileName(source)}…");
            var result = await ExternalTools.CaptureAsync(command, ["x", "-y", "-p-", "-spd", "-ssc", "-bso0", "-bsp0",
                "-scsUTF-8", "-o" + stage, "-i@" + manifest, "--", source], ExtractionTimeout, cancellationToken);
            if (result.ExitCode != 0) return false;

            var directories = new Stack<string>();
            directories.Push(stage);
            while (directories.TryPop(out var directory))
            {
                foreach (var item in Directory.EnumerateFileSystemEntries(directory))
                {
                    var attributes = File.GetAttributes(item);
                    if (attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
                    if (attributes.HasFlag(FileAttributes.Directory)) directories.Push(item);
                    else if (!expected.Remove(item, out var size) || new FileInfo(item).Length != size) return false;
                }
            }
            if (expected.Count != 0) return false;
            if (names is null)
            {
                Directory.Move(stage, root);
            }
            else
            {
                Directory.CreateDirectory(mapped);
                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var path = WorkspacePaths.Resolve(mapped, names.GetValueOrDefault(Path.GetFileName(entry.Path)) ?? entry.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.Move(WorkspacePaths.Resolve(stage, entry.Path), path);
                }
                Directory.Move(mapped, root);
            }
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or Win32Exception or UnauthorizedAccessException)
        { return false; }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
            if (Directory.Exists(mapped)) Directory.Delete(mapped, recursive: true);
            File.Delete(manifest);
        }
    }

    private static bool IsCabinet(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> signature = stackalloc byte[4];
        return stream.Read(signature) == signature.Length && signature.SequenceEqual("MSCF"u8);
    }

    private sealed record Archive(string Type, List<ArchiveEntry> Entries);
    private sealed record ArchiveEntry(string Path, long? Size, bool Unsupported);
}
