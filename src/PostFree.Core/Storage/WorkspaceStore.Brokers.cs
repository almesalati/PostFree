using System.Text.Json;
using PostFree.Core.Brokers;

namespace PostFree.Core.Storage;

/// <summary>
/// The message brokers' files under brokers/ (layout in Brokers/BrokerModel.cs): one <c>.broker.json</c> per broker, in group
/// directories (<c>group.json</c>, as the databases' groups) that nest. Same rules as the rest of the workspace (LF, atomic writes,
/// unchanged bytes skipped, <see cref="Mutated"/> raised for realtime). Callers read the list again after a write
/// (<see cref="LoadBrokers"/>), as the databases do.
/// </summary>
public sealed partial class WorkspaceStore
{
    public const string BrokersDir = "brokers", BrokerExt = ".broker.json";

    public string BrokersPath => System.IO.Path.Combine(Root, BrokersDir);

    /// <summary>Is <paramref name="fullPath"/> a file or group directory inside brokers/?</summary>
    public bool IsBrokersPath(string fullPath)
    {
        var rel = System.IO.Path.GetRelativePath(BrokersPath, fullPath);
        return rel != "." && rel != ".." && !rel.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) && !System.IO.Path.IsPathRooted(rel);
    }

    /// <summary>Reads brokers/. A file that can't be parsed, or repeats an id, becomes a notice and is skipped.</summary>
    public BrokerList LoadBrokers()
    {
        var list = new BrokerList();
        list.Root.Path = BrokersPath;
        if (Directory.Exists(BrokersPath)) LoadBrokerGroup(list.Root, list, []);
        return list;
    }

    void LoadBrokerGroup(BrokerGroup group, BrokerList list, HashSet<Guid> ids)
    {
        foreach (var dir in Directory.EnumerateDirectories(group.Path).Order(StringComparer.Ordinal))
        {
            var file = System.IO.Path.Combine(dir, GroupFile);
            if (!File.Exists(file) || TryRead(file, list.Notices, ids, (BrokerGroup g) => g.Id) is not { } sub) continue;
            (sub.Path, sub.Parent) = (dir, group);
            group.Groups.Add(sub);
        }
        group.Groups.Sort((a, b) => BySeq(a.Seq, a.Name, b.Seq, b.Name));
        foreach (var file in Directory.EnumerateFiles(group.Path, "*" + BrokerExt).Order(StringComparer.Ordinal))
        {
            if (TryRead(file, list.Notices, ids, (BrokerModel b) => b.Id) is not { } broker) continue;
            (broker.Path, broker.Group) = (file, group);
            group.Brokers.Add(broker);
        }
        group.Brokers.Sort((a, b) => BySeq(a.Seq, a.Name, b.Seq, b.Name));
        foreach (var sub in group.Groups) LoadBrokerGroup(sub, list, ids);
        list.Brokers.AddRange(group.Brokers);
    }

    /// <summary>
    /// Writes the broker into <paramref name="dir"/> (a group's directory); null keeps it where it is (brokers/ for a new one).
    /// A rename or move moves the file.
    /// </summary>
    public void Save(BrokerModel broker, string? dir = null)
    {
        dir ??= broker.Path.Length > 0 ? System.IO.Path.GetDirectoryName(broker.Path)! : BrokersPath;
        broker.Path = Place(broker.Path, dir, broker.Name, BrokerExt);
        Write(broker.Path, broker);
    }

    /// <summary>
    /// Writes the group into <paramref name="parentDir"/> (brokers/ for a top-level group). A new group gets a fresh directory; a
    /// renamed or moved one moves its directory, with everything in it.
    /// </summary>
    public void Save(BrokerGroup group, string parentDir)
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

    /// <summary>Deletes a broker file, or a group directory with everything in it.</summary>
    public void DeleteBroker(string path) => DeleteDatabaseItem(path);
}
