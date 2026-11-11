using System.IO.Compression;
using System.Text.Json;

namespace PostFree.Core.Storage;

/// <summary>What an import of a bundle did: files added, replaced (same id or path, when asked to) and skipped, and those written.</summary>
public sealed record BundleImportResult(int Added, int Replaced, int Skipped, IReadOnlyList<string> Written);

/// <summary>
/// PostFree bundles: a zip of workspace files at their workspace paths ('/') plus a <see cref="BundleManifest"/>, to hand items to
/// another workspace without git. They hold what the files hold, so no secrets (those live in .postfree/, never bundled).
/// Importing matches by id: an item (request, environment, connection, broker, host, snippet…) whose id this workspace already has
/// is skipped, or replaced in place when asked; a folder or group whose id exists here takes the bundle's contents wherever it
/// lives here (renamed or moved); everything else lands at the bundle's path. Files without an id (scripts, playbooks) match by path.
/// </summary>
public sealed partial class WorkspaceStore
{
    public const string BundleManifest = "postfree-bundle.json";

    /// <summary>The top-level folders a bundle may hold files of.</summary>
    static readonly string[] BundleRoots = ["collections", "environments", "monitors", DatabasesDir, BrokersDir, ProxmoxDir, HostsDir, ScriptsDir, AnsibleDir];

    /// <summary>Files that stand for their directory (a collection or folder, a group): matched by id to a directory here.</summary>
    static bool IsContainerFile(string name) => name is FolderFile or GroupFile;

    /// <summary>
    /// Writes a bundle of <paramref name="paths"/> (workspace files or folders: a folder brings everything in it) to
    /// <paramref name="output"/>. Returns the number of files in it.
    /// </summary>
    /// <exception cref="ArgumentException">A path outside the workspace's item folders, or in .postfree/.</exception>
    public int WriteBundle(IEnumerable<string> paths, Stream output)
    {
        SortedSet<string> files = new(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var full = System.IO.Path.GetFullPath(path);
            if (Directory.Exists(full))
                foreach (var f in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories)) files.Add(BundlePath(f));
            else if (File.Exists(full)) files.Add(BundlePath(full));
        }
        files.RemoveWhere(f => f.Split('/').Any(part => part.StartsWith('.')));
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        using (var manifest = zip.CreateEntry(BundleManifest).Open())
        using (var w = new Utf8JsonWriter(manifest, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("format", "postfree-bundle");
            w.WriteNumber("version", 1);
            w.WriteNumber("files", files.Count);
            w.WriteEndObject();
        }
        foreach (var f in files)
        {
            using var entry = zip.CreateEntry(f, CompressionLevel.Optimal).Open();
            using var source = File.OpenRead(System.IO.Path.Combine(Root, f));
            source.CopyTo(entry);
        }
        return files.Count;
    }

    /// <summary>The workspace path ('/') of a file inside one of the bundle roots.</summary>
    string BundlePath(string fullPath)
    {
        var rel = System.IO.Path.GetRelativePath(Root, fullPath).Replace('\\', '/');
        if (rel.StartsWith("..", StringComparison.Ordinal) || System.IO.Path.IsPathRooted(rel) || !BundleRoots.Contains(rel.Split('/')[0]))
            throw new ArgumentException($"{rel} isn't a workspace item and can't go in a bundle.", nameof(fullPath));
        return rel;
    }

    /// <summary>Whether <paramref name="zipPath"/> is a PostFree bundle (a zip with the manifest).</summary>
    public static bool IsBundle(string zipPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            return zip.GetEntry(BundleManifest) is not null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Imports a bundle (see the class remarks). <paramref name="replace"/>: items this workspace already has take the bundle's version.</summary>
    /// <exception cref="InvalidDataException">Not a bundle, or an entry outside the workspace's item folders.</exception>
    public BundleImportResult ImportBundle(Stream input, bool replace)
    {
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.GetEntry(BundleManifest) is null) throw new InvalidDataException("This zip isn't a PostFree bundle (it has no postfree-bundle.json).");
        List<(string Path, byte[] Bytes)> entries = [];
        foreach (var e in zip.Entries)
        {
            if (e.FullName == BundleManifest || e.FullName.EndsWith('/')) continue;
            var path = e.FullName.Replace('\\', '/');
            var parts = path.Split('/');
            if (System.IO.Path.IsPathRooted(path) || parts.Any(p => p is "" or "." or ".." || p.StartsWith('.')) || !BundleRoots.Contains(parts[0]) || parts.Length < 2)
                throw new InvalidDataException($"The bundle has a file outside the workspace's item folders: {path}");
            using var s = e.Open();
            using var m = new MemoryStream();
            s.CopyTo(m);
            entries.Add((path, m.ToArray()));
        }

        // Ids already here: of container files (by directory) and of item files, read only in the roots the bundle touches.
        var touched = entries.Select(e => e.Path.Split('/')[0]).ToHashSet(StringComparer.Ordinal);
        Dictionary<Guid, string> containers = [], items = [];
        foreach (var root in touched)
        {
            var dir = System.IO.Path.Combine(Root, root);
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories))
                if (IdOf(File.ReadAllBytes(file)) is { } id)
                    (IsContainerFile(System.IO.Path.GetFileName(file)) ? containers : items).TryAdd(id, BundlePath(file));
        }

        // Bundle directory → directory here: a container whose id exists maps to where it lives; the rest follow their parent.
        Dictionary<string, string> dirs = new(StringComparer.Ordinal);
        foreach (var (path, bytes) in entries.Where(e => IsContainerFile(e.Path[(e.Path.LastIndexOf('/') + 1)..])).OrderBy(e => e.Path.Count(c => c == '/')))
            if (IdOf(bytes) is { } id && containers.TryGetValue(id, out var local))
                dirs[DirOf(path)] = DirOf(local);
        string Mapped(string dir)
        {
            if (dirs.TryGetValue(dir, out var m)) return m;
            var slash = dir.LastIndexOf('/');
            return slash < 0 ? dir : Mapped(dir[..slash]) + dir[slash..];
        }

        int added = 0, replaced = 0, skipped = 0;
        List<string> written = [];
        void Put(string rel, byte[] bytes, bool isNew)
        {
            var full = System.IO.Path.Combine(Root, rel);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            if (WriteAtomic(full, bytes)) Mutated?.Invoke(StoreMutation.Written, full, null);
            written.Add(rel);
            if (isNew) added++;
            else replaced++;
        }
        foreach (var (path, bytes) in entries)
        {
            var name = path[(path.LastIndexOf('/') + 1)..];
            var id = name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? IdOf(bytes) : null;
            if (id is { } container && IsContainerFile(name) && containers.TryGetValue(container, out var existingContainer))
            {
                if (replace) Put(existingContainer, bytes, isNew: false);
                else skipped++;
                continue;
            }
            if (id is { } itemId && items.TryGetValue(itemId, out var existing))
            {
                if (replace) Put(existing, bytes, isNew: false);
                else skipped++;
                continue;
            }
            var target = Mapped(DirOf(path)) + "/" + name;
            if (File.Exists(System.IO.Path.Combine(Root, target)))
            {
                if (id is not null) target = Unused(target); // another item of that name here: keep both
                else if (!replace) { skipped++; continue; }
                else { Put(target, bytes, isNew: false); continue; }
            }
            Put(target, bytes, isNew: true);
        }
        return new(added, replaced, skipped, written);

        static string DirOf(string path) => path[..path.LastIndexOf('/')];
    }

    /// <summary>"name (2).ext" (or 3, 4…) next to a taken <paramref name="rel"/>.</summary>
    string Unused(string rel)
    {
        var dir = rel[..rel.LastIndexOf('/')];
        var file = rel[(rel.LastIndexOf('/') + 1)..];
        var dot = file.IndexOf('.');
        var (stem, ext) = dot < 0 ? (file, "") : (file[..dot], file[dot..]);
        for (var n = 2; ; n++)
        {
            var candidate = $"{dir}/{stem} ({n}){ext}";
            if (!File.Exists(System.IO.Path.Combine(Root, candidate))) return candidate;
        }
    }

    /// <summary>The top-level <c>id</c> of a JSON file, or null (not JSON, no id).</summary>
    static Guid? IdOf(byte[] bytes)
    {
        try
        {
            var reader = new Utf8JsonReader(bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? bytes.AsSpan(3) : bytes);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isId = reader.ValueTextEquals("id"u8);
                reader.Read();
                if (isId) return reader.TokenType == JsonTokenType.String && reader.TryGetGuid(out var g) ? g : null;
                reader.Skip();
            }
        }
        catch (JsonException) { }
        return null;
    }
}
