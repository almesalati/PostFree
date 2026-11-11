using PostFree.Core.Ssh;

namespace PostFree.Core.Storage;

/// <summary>
/// The remote hosts' files under hosts/ (layout in Ssh/HostModel.cs): folders as directories with a group.json, hosts as .host.json,
/// label colours in labels.json. Same rules as the databases (WorkspaceStore.Databases.cs): one file per item, LF, atomic writes,
/// unchanged bytes skipped, <see cref="Mutated"/> raised; callers read the tree again after a write (<see cref="LoadHosts"/>).
/// </summary>
public sealed partial class WorkspaceStore
{
    public const string HostsDir = "hosts", HostExt = ".host.json", HostLabelsFile = "labels.json", SnippetsDir = "snippets", SnippetExt = ".snippet.json";

    /// <summary>hosts/snippets/: the saved command snippets.</summary>
    public string SnippetsPath => System.IO.Path.Combine(HostsPath, SnippetsDir);

    public string HostsPath => System.IO.Path.Combine(Root, HostsDir);

    /// <summary>Is <paramref name="fullPath"/> (a file or directory) inside hosts/?</summary>
    public bool IsHostsPath(string fullPath)
    {
        var rel = System.IO.Path.GetRelativePath(HostsPath, fullPath);
        return rel != "." && rel != ".." && !rel.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) && !System.IO.Path.IsPathRooted(rel);
    }

    /// <summary>Reads hosts/. A file that can't be parsed, or repeats an id, becomes a notice and is skipped.</summary>
    public HostTree LoadHosts()
    {
        var tree = new HostTree();
        tree.Root.Path = HostsPath;
        if (!Directory.Exists(HostsPath)) return tree;
        var labels = System.IO.Path.Combine(HostsPath, HostLabelsFile);
        if (File.Exists(labels))
        {
            try { tree.Labels = Read<HostLabels>(labels); }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException or InvalidDataException) { tree.Notices.Add($"{Rel(labels)}: {ex.Message}"); }
        }
        LoadHostGroup(tree.Root, tree, []);
        if (Directory.Exists(SnippetsPath))
        {
            HashSet<Guid> ids = [];
            foreach (var file in Directory.EnumerateFiles(SnippetsPath, "*" + SnippetExt, SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                if (TryRead(file, tree.Notices, ids, (HostSnippet s) => s.Id) is { } snippet)
                {
                    snippet.Path = file;
                    snippet.Folder = System.IO.Path.GetRelativePath(SnippetsPath, System.IO.Path.GetDirectoryName(file)!) is var rel && rel != "." ? rel.Replace('\\', '/') : "";
                    tree.Snippets.Add(snippet);
                }
            // By folder (a folder's snippets before its subfolders'), then name.
            tree.Snippets.Sort((a, b) => string.Compare(a.Folder, b.Folder, StringComparison.OrdinalIgnoreCase) is var c and not 0 ? c
                : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        }
        return tree;
    }

    void LoadHostGroup(HostGroup group, HostTree tree, HashSet<Guid> ids)
    {
        foreach (var dir in Directory.EnumerateDirectories(group.Path).Order(StringComparer.Ordinal))
        {
            var file = System.IO.Path.Combine(dir, GroupFile);
            if (!File.Exists(file) || TryRead(file, tree.Notices, ids, (HostGroup g) => g.Id) is not { } sub) continue;
            (sub.Path, sub.Parent) = (dir, group);
            group.Groups.Add(sub);
            LoadHostGroup(sub, tree, ids);
        }
        // The tree is read again after every write: the files in parallel, then their results in order (ids and notices stay deterministic).
        var files = Directory.EnumerateFiles(group.Path, "*" + HostExt).Order(StringComparer.Ordinal).ToArray();
        var read = new (HostModel? Host, string? Error)[files.Length];
        Parallel.For(0, files.Length, i =>
        {
            try { read[i] = (Read<HostModel>(files[i]), null); }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException or InvalidDataException) { read[i] = (null, ex.Message); }
        });
        for (var i = 0; i < files.Length; i++)
        {
            if (read[i] is not { Host: { } host }) tree.Notices.Add($"{Rel(files[i])}: {read[i].Error}");
            else if (!ids.Add(host.Id)) tree.Notices.Add($"{Rel(files[i])}: duplicate id {host.Id}, skipped.");
            else
            {
                (host.Path, host.Group) = (files[i], group);
                group.Hosts.Add(host);
            }
        }
        group.Groups.Sort((a, b) => BySeq(a.Seq, a.Name, b.Seq, b.Name));
        group.Hosts.Sort((a, b) => BySeq(a.Seq, a.Name, b.Seq, b.Name));
    }

    /// <summary>Writes the folder into <paramref name="parentDir"/> (hosts/ for a top-level one); a rename or move moves its directory.</summary>
    public void Save(HostGroup group, string parentDir)
    {
        Directory.CreateDirectory(parentDir);
        var target = UniquePath(parentDir, group.Name, "", except: group.Path);
        if (group.Path.Length > 0 && !string.Equals(group.Path, target, StringComparison.Ordinal) && Directory.Exists(group.Path))
        {
            MoveDirectory(group.Path, target);
            Mutated?.Invoke(StoreMutation.Moved, target, group.Path);
        }
        group.Path = target;
        Directory.CreateDirectory(target);
        Write(System.IO.Path.Combine(target, GroupFile), group);
    }

    /// <summary>Writes the host into <paramref name="dir"/> (its folder's directory); a rename or move moves the file.</summary>
    public void Save(HostModel host, string dir)
    {
        host.Path = Place(host.Path, dir, host.Name, HostExt);
        Write(host.Path, host);
    }

    /// <summary>Writes hosts/labels.json (colours sorted by label, so the file diffs cleanly).</summary>
    public void Save(HostLabels labels)
    {
        Directory.CreateDirectory(HostsPath);
        var sorted = new HostLabels { Colors = labels.Colors.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary() };
        Write(System.IO.Path.Combine(HostsPath, HostLabelsFile), sorted);
    }

    /// <summary>
    /// Writes a snippet into its <see cref="HostSnippet.Folder"/> under hosts/snippets/; a rename or a new folder moves the file, and a
    /// folder left empty goes.
    /// </summary>
    /// <exception cref="ArgumentException">The folder isn't a usable path (<see cref="HostSnippet.CleanFolder"/>).</exception>
    public void Save(HostSnippet snippet)
    {
        var folder = CleanFolder(snippet.Folder) ?? throw new ArgumentException($"'{snippet.Folder}' isn't a folder name.", nameof(snippet));
        var old = snippet.Path;
        (snippet.Path, snippet.Folder) = (Place(old, FolderDir(SnippetsPath, folder), snippet.Name, SnippetExt), folder);
        Write(snippet.Path, snippet);
        if (old.Length > 0) PruneEmptyFolders(System.IO.Path.GetDirectoryName(old)!, SnippetsPath);
    }

    /// <summary>Deletes a snippet; a folder it leaves empty goes too.</summary>
    public void DeleteSnippet(string path)
    {
        DeleteDatabaseItem(path);
        PruneEmptyFolders(System.IO.Path.GetDirectoryName(path)!, SnippetsPath);
    }

    /// <summary>Deletes a host folder (and everything in it) or a host file.</summary>
    public void DeleteHostItem(string path) => DeleteDatabaseItem(path);
}
