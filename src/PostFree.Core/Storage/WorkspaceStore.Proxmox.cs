using PostFree.Core.Proxmox;

namespace PostFree.Core.Storage;

/// <summary>
/// The Proxmox VE connections' files under proxmox/ (layout in Proxmox/PveModel.cs): one <c>.pve.json</c> per connection, in group
/// directories (<c>group.json</c>) that nest, as the brokers'. Same rules as the rest of the workspace (LF, atomic writes, unchanged
/// bytes skipped, <see cref="Mutated"/> raised for realtime). Callers read the list again after a write (<see cref="LoadProxmox"/>).
/// The cloud-init profiles are in proxmox/cloud-init/ (<c>.cloudinit.json</c>; that directory has no group.json, so it isn't a group).
/// </summary>
public sealed partial class WorkspaceStore
{
    public const string ProxmoxDir = "proxmox", PveExt = ".pve.json", CloudInitDir = "cloud-init", CloudInitExt = ".cloudinit.json";

    public string ProxmoxPath => System.IO.Path.Combine(Root, ProxmoxDir);
    public string CloudInitPath => System.IO.Path.Combine(ProxmoxPath, CloudInitDir);

    /// <summary>Is <paramref name="fullPath"/> a file or group directory inside proxmox/?</summary>
    public bool IsProxmoxPath(string fullPath)
    {
        var rel = System.IO.Path.GetRelativePath(ProxmoxPath, fullPath);
        return rel != "." && rel != ".." && !rel.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) && !System.IO.Path.IsPathRooted(rel);
    }

    /// <summary>Reads proxmox/. A file that can't be parsed, or repeats an id, becomes a notice and is skipped.</summary>
    public PveList LoadProxmox()
    {
        var list = new PveList();
        list.Root.Path = ProxmoxPath;
        if (Directory.Exists(ProxmoxPath)) LoadPveGroup(list.Root, list, []);
        if (Directory.Exists(CloudInitPath))
        {
            HashSet<Guid> ids = [];
            foreach (var file in Directory.EnumerateFiles(CloudInitPath, "*" + CloudInitExt).Order(StringComparer.Ordinal))
                if (TryRead(file, list.Notices, ids, (PveCloudProfile p) => p.Id) is { } profile)
                {
                    profile.Path = file;
                    list.Profiles.Add(profile);
                }
            list.Profiles.Sort((a, b) => BySeq(a.Seq, a.Name, b.Seq, b.Name));
        }
        return list;
    }

    /// <summary>Writes a cloud-init profile into proxmox/cloud-init/; a rename moves the file.</summary>
    public void Save(PveCloudProfile profile)
    {
        profile.Path = Place(profile.Path, CloudInitPath, profile.Name, CloudInitExt);
        Write(profile.Path, profile);
    }

    void LoadPveGroup(PveGroup group, PveList list, HashSet<Guid> ids)
    {
        foreach (var dir in Directory.EnumerateDirectories(group.Path).Order(StringComparer.Ordinal))
        {
            var file = System.IO.Path.Combine(dir, GroupFile);
            if (!File.Exists(file) || TryRead(file, list.Notices, ids, (PveGroup g) => g.Id) is not { } sub) continue;
            (sub.Path, sub.Parent) = (dir, group);
            group.Groups.Add(sub);
        }
        group.Groups.Sort((a, b) => BySeq(a.Seq, a.Name, b.Seq, b.Name));
        foreach (var file in Directory.EnumerateFiles(group.Path, "*" + PveExt).Order(StringComparer.Ordinal))
        {
            if (TryRead(file, list.Notices, ids, (PveConnection c) => c.Id) is not { } connection) continue;
            (connection.Path, connection.Group) = (file, group);
            group.Connections.Add(connection);
        }
        group.Connections.Sort((a, b) => BySeq(a.Seq, a.Name, b.Seq, b.Name));
        foreach (var sub in group.Groups) LoadPveGroup(sub, list, ids);
        list.Connections.AddRange(group.Connections);
    }

    /// <summary>
    /// Writes the connection into <paramref name="dir"/> (a group's directory); null keeps it where it is (proxmox/ for a new one).
    /// A rename or move moves the file.
    /// </summary>
    public void Save(PveConnection connection, string? dir = null)
    {
        dir ??= connection.Path.Length > 0 ? System.IO.Path.GetDirectoryName(connection.Path)! : ProxmoxPath;
        connection.Path = Place(connection.Path, dir, connection.Name, PveExt);
        Write(connection.Path, connection);
    }

    /// <summary>
    /// Writes the group into <paramref name="parentDir"/> (proxmox/ for a top-level group). A new group gets a fresh directory; a
    /// renamed or moved one moves its directory, with everything in it.
    /// </summary>
    public void Save(PveGroup group, string parentDir)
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

    /// <summary>Deletes a connection file, or a group directory with everything in it.</summary>
    public void DeleteProxmox(string path) => DeleteDatabaseItem(path);
}
