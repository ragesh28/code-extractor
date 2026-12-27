using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp.ProjectDecompiler;
using ICSharpCode.Decompiler.Metadata;

namespace ExeWorkbench.Core;

internal static class ManagedReader
{
    public static string? GetPeArchitecture(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            return pe.PEHeaders.PEHeader is null ? null : pe.PEHeaders.CoffHeader.Machine.ToString();
        }
        catch (BadImageFormatException) { return null; }
    }

    public static bool IsAssembly(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            return pe.HasMetadata && pe.GetMetadataReader().IsAssembly;
        }
        catch (BadImageFormatException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    public static string? FindCompanion(string launcher)
    {
        if (!Path.GetExtension(launcher).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        var dll = Path.ChangeExtension(launcher, ".dll");
        var config = Path.ChangeExtension(launcher, ".runtimeconfig.json");
        var dependencies = Path.ChangeExtension(launcher, ".deps.json");
        return (File.Exists(config) || File.Exists(dependencies)) && File.Exists(dll) && IsAssembly(dll) ? dll : null;
    }

    public static async Task<BundleResult?> ExtractBundleAsync(string path, AnalysisWorkspace workspace, CancellationToken cancellationToken)
    {
        if (new FileInfo(path).Length < 64) return null;
        using var map = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        using var view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        if (!SingleFileBundle.IsBundle(view, out var headerOffset)) return null;

        var bundle = SingleFileBundle.ReadManifest(view, headerOffset);
        var root = Path.Combine(workspace.FilesRoot, "Bundled files");
        var extracted = new List<(string Path, SingleFileBundle.FileType Type)>();
        long total = 0;
        var skipped = 0;
        foreach (var entry in bundle.Entries.Take(InstallerReader.MaximumEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var length = entry.CompressedSize == 0 ? entry.Size : entry.CompressedSize;
            if (entry.Size < 0 || length < 0 || entry.Offset < 0 || entry.Offset > headerOffset - length ||
                entry.Size > InstallerReader.MaximumFileSize || total > InstallerReader.MaximumFolderSize - entry.Size)
            { skipped++; continue; }

            var created = false;
            string? destination = null;
            try
            {
                destination = WorkspacePaths.Resolve(root, entry.RelativePath);
                await using (var output = WorkspacePaths.CreateFile(destination))
                {
                    created = true;
                    if (length > 0)
                    {
                        using var input = map.CreateViewStream(entry.Offset, length, MemoryMappedFileAccess.Read);
                        using var compressed = entry.CompressedSize == 0 ? null : new DeflateStream(input, CompressionMode.Decompress);
                        var written = await WorkspacePaths.CopyBoundedAsync((Stream?)compressed ?? input, output, entry.Size, cancellationToken);
                        if (written != entry.Size) throw new InvalidDataException("Bundle entry length did not match the manifest.");
                    }
                }
                total += entry.Size;
                extracted.Add((destination, entry.Type));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                if (created) File.Delete(destination!);
                skipped++;
            }
        }
        skipped += Math.Max(0, bundle.Entries.Length - InstallerReader.MaximumEntries);
        if (skipped > 0) workspace.Notes.Add($"{skipped} bundle members were skipped due to names, size limits, or extraction errors.");

        var expectedName = Path.GetFileNameWithoutExtension(path) + ".dll";
        var assemblies = extracted.Where(file => file.Type == SingleFileBundle.FileType.Assembly).Select(file => file.Path).ToList();
        var assembly = assemblies.FirstOrDefault(file => Path.GetFileName(file).Equals(expectedName, StringComparison.OrdinalIgnoreCase));
        if (assembly is null)
        {
            var configurations = extracted.Where(file => file.Type == SingleFileBundle.FileType.RuntimeConfigJson)
                .Select(file => Path.GetFileName(file.Path).Replace(".runtimeconfig.json", ".dll", StringComparison.OrdinalIgnoreCase));
            assembly = assemblies.FirstOrDefault(file => configurations.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase));
        }
        if (assembly is null && assemblies.Count == 1) assembly = assemblies[0];

        workspace.Reports.Add(new AnalysisReport(".NET bundle", $"Bundle format {bundle.MajorVersion}.{bundle.MinorVersion}\n" +
            $"Manifest entries: {bundle.FileCount}\nExtracted files: {extracted.Count}\nEntry assembly: {Path.GetFileName(assembly) ?? "Unknown"}"));
        return new BundleResult(assembly);
    }

    public static void Decompile(string assemblyPath, AnalysisWorkspace workspace, CancellationToken cancellationToken)
    {
        var parent = Path.Combine(workspace.FilesRoot, "Recovered C#");
        var staging = Path.Combine(workspace.Root, "ILSpy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            using var assembly = new PEFile(assemblyPath, PEStreamOptions.PrefetchEntireImage);
            var resolver = new UniversalAssemblyResolver(assemblyPath, throwOnError: false, assembly.DetectTargetFrameworkId(),
                null, PEStreamOptions.PrefetchMetadata);
            var settings = new DecompilerSettings { ThrowOnAssemblyResolveErrors = false };
            var decompiler = new WholeProjectDecompiler(settings, resolver, null, null, null);
            decompiler.DecompileProject(assembly, staging, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            Directory.CreateDirectory(parent);
            var projectName = Path.GetFileNameWithoutExtension(assemblyPath);
            for (var suffix = 1; ; suffix++)
            {
                var destination = WorkspacePaths.Resolve(parent, suffix == 1 ? projectName : $"{projectName} ({suffix})");
                try { Directory.Move(staging, destination); break; }
                catch (IOException) when (Directory.Exists(destination)) { }
            }
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
    }

    public static async Task CopySidecarsAsync(string source, AnalysisWorkspace workspace, CancellationToken cancellationToken)
    {
        var baseName = Path.GetFileNameWithoutExtension(source);
        var siblings = Directory.EnumerateFiles(Path.GetDirectoryName(source)!, "*", new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true
        }).Where(file =>
        {
            var name = Path.GetFileName(file);
            return name.Equals(baseName + ".runtimeconfig.json", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals(baseName + ".deps.json", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals(baseName + ".exe.config", StringComparison.OrdinalIgnoreCase) ||
                   LicenseInspector.IsNotice(name);
        }).Take(75);

        foreach (var file in siblings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (new FileInfo(file).Length > 4 * 1024 * 1024) continue;
            var destination = WorkspacePaths.Resolve(Path.Combine(workspace.FilesRoot, "Adjacent files"), Path.GetFileName(file));
            try
            {
                await using var input = File.OpenRead(file);
                await using var output = WorkspacePaths.CreateFile(destination);
                await WorkspacePaths.CopyBoundedAsync(input, output, 4 * 1024 * 1024, cancellationToken);
            }
            catch (IOException error) { workspace.Notes.Add($"Could not copy {Path.GetFileName(file)}: {error.Message}"); }
        }
    }

    internal sealed record BundleResult(string? AssemblyPath);
}
