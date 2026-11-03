using System.Text.Json;
using PostFree.Core.Brokers;

namespace PostFree.Core.Storage;

/// <summary>
/// The message brokers' files under brokers/ (layout in Brokers/BrokerModel.cs): one <c>.broker.json</c> per broker, same rules as
/// the rest of the workspace (LF, atomic writes, unchanged bytes skipped, <see cref="Mutated"/> raised for realtime). Callers read
/// the list again after a write (<see cref="LoadBrokers"/>), as the databases do.
/// </summary>
// NOTE: brokers/ is flat (no groups): a workspace rarely holds more than a handful of brokers. If it does, the databases'
// group.json directories (WorkspaceStore.Databases.cs) are the layout to follow.
public sealed partial class WorkspaceStore
{
    public const string BrokersDir = "brokers", BrokerExt = ".broker.json";

    public string BrokersPath => System.IO.Path.Combine(Root, BrokersDir);

    /// <summary>Is <paramref name="fullPath"/> a file inside brokers/?</summary>
    public bool IsBrokersPath(string fullPath)
    {
        var rel = System.IO.Path.GetRelativePath(BrokersPath, fullPath);
        return rel != "." && rel != ".." && !rel.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) && !System.IO.Path.IsPathRooted(rel);
    }

    /// <summary>Reads brokers/. A file that can't be parsed, or repeats an id, becomes a notice and is skipped.</summary>
    public BrokerList LoadBrokers()
    {
        var list = new BrokerList();
        if (!Directory.Exists(BrokersPath)) return list;
        HashSet<Guid> ids = [];
        foreach (var file in Directory.EnumerateFiles(BrokersPath, "*" + BrokerExt).Order(StringComparer.Ordinal))
        {
            try
            {
                var broker = Read<BrokerModel>(file);
                if (!ids.Add(broker.Id)) { list.Notices.Add($"{Rel(file)}: duplicate id {broker.Id}, skipped."); continue; }
                broker.Path = file;
                list.Brokers.Add(broker);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                list.Notices.Add($"{Rel(file)}: {ex.Message}");
            }
        }
        list.Brokers.Sort((a, b) => BySeq(a.Seq, a.Name, b.Seq, b.Name));
        return list;
    }

    /// <summary>Writes the broker into brokers/; a rename moves the file.</summary>
    public void Save(BrokerModel broker)
    {
        broker.Path = Place(broker.Path, BrokersPath, broker.Name, BrokerExt);
        Write(broker.Path, broker);
    }

    /// <summary>Deletes a broker file.</summary>
    public void DeleteBroker(string path)
    {
        if (!File.Exists(path)) return;
        File.Delete(path);
        Mutated?.Invoke(StoreMutation.Deleted, path, null);
    }
}
