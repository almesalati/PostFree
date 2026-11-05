using System.IO.Compression;

namespace PostFree.Core.Plugins;

/// <summary>Caps applied to a package before anything is written.</summary>
public sealed record PluginPackageLimits
{
    public int MaxEntries { get; init; } = 5_000;
    public long MaxTotalBytes { get; init; } = 512L * 1024 * 1024;
    public int MaxManifestBytes { get; init; } = 1024 * 1024;
}

/// <summary>What a package holds, for the consent dialog. <see cref="Manifest"/> is null when the manifest itself is bad.</summary>
public sealed record PluginInspection
{
    public PluginManifest? Manifest { get; init; }
    public IReadOnlyList<PluginManifestError> Errors { get; init; } = [];
    /// <summary>To show the user; they do not stop an install.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public int FileCount { get; init; }
    public long TotalBytes { get; init; }
    public bool IsValid => Errors.Count == 0;
}

/// <summary>Reads <c>.pfplugin</c> files: zips with <c>plugin.json</c> and the entry assembly at the root. Nothing in a package is trusted:
/// every entry is checked before any is written, and the bytes are counted again while extracting because a zip's declared sizes can lie.</summary>
public static class PluginPackage
{
    public const string Extension = ".pfplugin";

    // NOTE: there is no signing, so every package gets this warning; signature checks would replace it with a verified publisher.
    internal const string UnsignedWarning = "This plugin is not signed, so its publisher is unverified. Plugins run with your full permissions: install it only if you trust where it came from.";

    /// <summary>Validates a package without installing it, so a consent dialog can show the manifest. Nothing is written. Never throws for a bad package.</summary>
    public static Task<PluginInspection> InspectAsync(string packagePath, PluginPackageLimits? limits = null, CancellationToken ct = default) => Task.Run(() =>
    {
        var caps = limits ?? new();
        try
        {
            using var zip = Open(packagePath, caps, out var problem);
            return zip is null ? Failed(problem!) : Inspect(zip, caps);
        }
        catch (Exception ex) when (IsBadPackage(ex))
        {
            return Failed("Cannot read the package: " + ex.Message);
        }
    }, ct);

    /// <summary>Zips a build output to <paramref name="packagePath"/>, which must not be inside it, and inspects the result, so a folder is judged as its package will be.
    /// Empty folders are left out, and a link is refused rather than followed, because the installer refuses links. Never throws for a bad folder.</summary>
    public static Task<PluginInspection> PackFolderAsync(string folder, string packagePath, PluginPackageLimits? limits = null, CompressionLevel compression = CompressionLevel.Optimal, CancellationToken ct = default) => Task.Run(() =>
    {
        var caps = limits ?? new();
        try
        {
            var root = new DirectoryInfo(folder);
            if (!root.Exists) return Failed($"The folder '{folder}' does not exist.");
            List<PluginManifestError> links = [];
            List<(FileInfo File, string Name)> files = [];
            long total = 0;
            var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            Stack<DirectoryInfo> pending = new([root]);
            while (pending.TryPop(out var directory))
                foreach (var item in directory.EnumerateFileSystemInfos("*", options))
                {
                    ct.ThrowIfCancellationRequested();
                    var name = Path.GetRelativePath(root.FullName, item.FullName).Replace('\\', '/');
                    if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) links.Add(new($"package entry '{name}'", "symbolic links are not allowed."));
                    else if (item is DirectoryInfo inner) pending.Push(inner);
                    else if (item is FileInfo file)
                    {
                        files.Add((file, name));
                        total += file.Length;
                    }
                }
            if (links.Count > 0) return new PluginInspection { Errors = links };
            // Checked before zipping, because a folder this large is a mistake that should not take minutes to report. The messages are the ones Inspect gives a package.
            if (files.Count > caps.MaxEntries) return Failed($"The package has {files.Count} entries; the limit is {caps.MaxEntries}.");
            if (total > caps.MaxTotalBytes) return Failed($"It unpacks to {total} bytes; the limit is {caps.MaxTotalBytes}.");

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(packagePath))!);
            using (var zip = ZipFile.Open(packagePath, ZipArchiveMode.Create))
                foreach (var (file, name) in files)
                {
                    ct.ThrowIfCancellationRequested();
                    zip.CreateEntryFromFile(file.FullName, name, compression);
                }
            using var written = Open(packagePath, caps, out var problem);
            return written is null ? Failed(problem!) : Inspect(written, caps);
        }
        catch (Exception ex) when (IsBadPackage(ex))
        {
            return Failed("Cannot pack the folder: " + ex.Message);
        }
    }, ct);

    internal static bool IsBadPackage(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException;

    internal static PluginInspection Failed(string message) => new() { Errors = [new("package", message)] };

    /// <summary>Opens the archive, holding the file against writes so that what was validated is what gets extracted. Null with a reason if it is too large.</summary>
    internal static ZipArchive? Open(string packagePath, PluginPackageLimits limits, out string? problem)
    {
        problem = null;
        var file = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            // Checked first: reading the central directory allocates per entry, and it cannot be larger than the file.
            if (file.Length > limits.MaxTotalBytes)
            {
                problem = $"The package is larger than the {limits.MaxTotalBytes} byte limit.";
                file.Dispose();
                return null;
            }
            return new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: false);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    internal static PluginInspection Inspect(ZipArchive zip, PluginPackageLimits limits)
    {
        var entries = zip.Entries;
        if (entries.Count > limits.MaxEntries) return Failed($"The package has {entries.Count} entries; the limit is {limits.MaxEntries}.");

        List<PluginManifestError> errors = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        var files = 0;
        ZipArchiveEntry? manifestEntry = null;
        foreach (var entry in entries)
        {
            var problem = EntryPathProblem(entry.FullName) ?? (IsLink(entry) ? "symbolic links are not allowed." : null);
            if (problem is not null)
            {
                errors.Add(new($"package entry '{entry.FullName}'", problem));
                continue;
            }
            var path = entry.FullName.Replace('\\', '/');
            var isDirectory = path.EndsWith('/');
            if (isDirectory) path = path[..^1];
            // Two names for one file (differing by case on Windows): which lands depends on the order, so what was inspected may not be what runs.
            if (!seen.Add(path)) errors.Add(new($"package entry '{entry.FullName}'", "appears twice."));
            if (isDirectory) continue;
            files++;
            total += entry.Length;
            if (path == PluginManifest.FileName) manifestEntry = entry;
        }
        if (total > limits.MaxTotalBytes) errors.Add(new("package", $"It unpacks to {total} bytes; the limit is {limits.MaxTotalBytes}."));
        if (manifestEntry is null)
        {
            errors.Add(new("package", $"There is no {PluginManifest.FileName} at the root."));
            return new() { Errors = errors, FileCount = files, TotalBytes = total };
        }
        if (manifestEntry.Length > limits.MaxManifestBytes)
        {
            errors.Add(new(PluginManifest.FileName, $"Larger than the {limits.MaxManifestBytes} byte limit."));
            return new() { Errors = errors, FileCount = files, TotalBytes = total };
        }

        using var buffer = new MemoryStream((int)manifestEntry.Length);
        using (var source = manifestEntry.Open()) CopyCounted(source, buffer, manifestEntry.Length);
        var parsed = PluginManifest.Parse(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        errors.AddRange(parsed.Errors);
        if (parsed.Manifest is { } manifest && !entries.Any(e => e.FullName == manifest.EntryAssembly))
            errors.Add(new("entryAssembly", $"'{manifest.EntryAssembly}' is not in the package."));
        return new() { Manifest = parsed.Manifest, Errors = errors, Warnings = [UnsignedWarning], FileCount = files, TotalBytes = total };
    }

    /// <summary>Writes every entry under an existing empty folder. The archive must have passed <see cref="Inspect"/>.</summary>
    internal static void Extract(ZipArchive zip, string target, PluginPackageLimits limits, CancellationToken ct)
    {
        var root = Path.GetFullPath(target);
        var rootPrefix = root + Path.DirectorySeparatorChar;
        var remaining = limits.MaxTotalBytes;
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var relative = entry.FullName.Replace('\\', '/');
            var path = Path.GetFullPath(Path.Combine(root, relative));
            if (!path.StartsWith(rootPrefix, StringComparison.Ordinal)) throw new InvalidDataException($"'{entry.FullName}' is outside the plugin's folder.");
            if (relative.EndsWith('/'))
            {
                Directory.CreateDirectory(path);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var source = entry.Open();
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            remaining -= CopyCounted(source, output, Math.Min(entry.Length, remaining));
        }
    }

    /// <summary>Copies at most <paramref name="max"/> bytes and fails on more, whatever the zip's headers declared.</summary>
    internal static long CopyCounted(Stream source, Stream output, long max)
    {
        Span<byte> buffer = stackalloc byte[16 * 1024];
        long copied = 0;
        for (int read; (read = source.Read(buffer)) > 0; copied += read)
        {
            if (copied + read > max) throw new InvalidDataException("An entry unpacks to more than its declared size.");
            output.Write(buffer[..read]);
        }
        return copied;
    }

    /// <summary>Why an entry name is unsafe, or null. Judged the same on every platform, so a package does not mean different things on different machines.</summary>
    internal static string? EntryPathProblem(string name)
    {
        if (name.Length == 0) return "the name is empty.";
        var path = name.Replace('\\', '/');
        if (path[0] == '/' || (path.Length >= 2 && path[1] == ':')) return "absolute paths are not allowed.";
        if (path.EndsWith('/')) path = path[..^1];
        foreach (var segment in path.Split('/'))
        {
            if (segment is "" or "." or "..") return "the path must stay inside the plugin's folder.";
            if (segment[^1] is '.' or ' ') return "a name must not end with a dot or a space.";
            if (segment.AsSpan().IndexOfAny(":*?\"<>|") >= 0 || segment.Any(char.IsControl)) return "the name has characters that are not allowed.";
            if (IsReservedDeviceName(segment)) return "the name is reserved by the system.";
        }
        return null;
    }

    internal static bool IsReservedDeviceName(string segment)
    {
        var dot = segment.IndexOf('.');
        return (dot < 0 ? segment : segment[..dot]).ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL"
            or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9"
            or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9";
    }

    /// <summary>The Unix file type lives in the top bits of a zip entry's external attributes, the Windows reparse-point flag in the low ones.</summary>
    static bool IsLink(ZipArchiveEntry entry)
    {
        const int unixTypeMask = unchecked((int)0xF0000000), unixSymlink = unchecked((int)0xA0000000), windowsReparsePoint = 0x400;
        return (entry.ExternalAttributes & unixTypeMask) == unixSymlink || (entry.ExternalAttributes & windowsReparsePoint) != 0;
    }
}
