using PostFree.Core.Ssh;

namespace PostFree.Core.Storage;

/// <summary>
/// The remote hosts' files under hosts/ (layout in Ssh/HostModel.cs): folders as directories with a group.json, hosts as .host.json,
/// label colours in labels.json. Same rules as the databases (WorkspaceStore.Databases.cs): one file per item, LF, atomic writes,
/// unchanged bytes skipped, <see cref="Mutated"/> raised; callers read the tree again after a write (<see cref="LoadHosts"/>).
/// </summary>
public sealed partial class WorkspaceStore
{
    public const string HostsDir = "hosts", HostExt = ".host.json", HostLabelsFile = "labels.json";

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
        foreach (var file in Directory.EnumerateFiles(group.Path, "*" + HostExt).Order(StringComparer.Ordinal))
        {
            if (TryRead(file, tree.Notices, ids, (HostModel h) => h.Id) is not { } host) continue;
            (host.Path, host.Group) = (file, group);
            group.Hosts.Add(host);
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

    /// <summary>Deletes a host folder (and everything in it) or a host file.</summary>
    public void DeleteHostItem(string path) => DeleteDatabaseItem(path);
}
