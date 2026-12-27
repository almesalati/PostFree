using System.Text.Json;
using System.Text.Json.Nodes;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>What <see cref="WorkspaceViewModel.ReplaceTextAsync"/> changes, or would change, in one item: the fields, such as <c>url</c> or <c>headers[0].value</c>.</summary>
public sealed record TextReplacement(TreeItem Item, IReadOnlyList<string> Fields);

/// <summary>Changes to many items at once, each one step in the git history. As in the Automation part: call on the UI thread, a refusal is an <see cref="InvalidOperationException"/>.</summary>
public sealed partial class WorkspaceViewModel
{
    /// <summary>Fields that hold an id or a fixed choice, not text. Names are left out too: a new name moves the file.</summary>
    static readonly HashSet<string> NotText = ["id", "name", "kind", "seq", "mode", "type", "method", "httpVersion", "version"];

    /// <summary>Passes every text of the items in <paramref name="scope"/> (null: all) through <paramref name="replace"/> and saves those that changed.</summary>
    /// <param name="check">Sees each changed item's JSON, before and after; throws to refuse the whole change. Runs on the pool.</param>
    internal async Task<IReadOnlyList<TextReplacement>> ReplaceTextAsync(Folder? scope, Func<string, string> replace, bool preview, string commitMessage, Action<TreeItem, JsonObject, JsonObject> check)
    {
        List<TreeItem> items = scope is null ? [.. Workspace.AllItems()] : [scope, .. Descendants(scope)];
        var seen = _mutations;
        var changed = await Task.Run(() =>
        {
            List<(TreeItem Live, TreeItem Fresh, List<string> Fields)> found = [];
            foreach (var item in items)
            {
                var node = JsonSerializer.SerializeToNode(item, item.GetType(), WorkspaceStore.Json)!.AsObject();
                List<string> fields = [];
                var before = node.DeepClone().AsObject();
                Walk(node, "", replace, fields);
                if (fields.Count == 0) continue;
                check(item, before, node);
                var fresh = (TreeItem)node.Deserialize(item.GetType(), WorkspaceStore.Json)!;
                fresh.Path = item.Path;
                found.Add((item, fresh, fields));
            }
            return found;
        });
        List<TextReplacement> result = [.. changed.Select(c => new TextReplacement(c.Live, c.Fields))];
        if (preview || changed.Count == 0) return result;
        if (seen != _mutations) throw new InvalidOperationException("The workspace changed meanwhile. Nothing was replaced; try again.");
        foreach (var (live, _, _) in changed) RefuseUnsaved(live);
        foreach (var (live, fresh, _) in changed) CopyInto(live, fresh);
        _mutations++; // a reload that is reading the files reads them again
        List<TreeItem> saved = [.. changed.Select(c => c.Fresh)];
        await Task.Run(() => saved.ForEach(SaveItem));
        foreach (var (live, _, _) in changed)
        {
            FindNode(live)?.Refresh();
            Publish(live, ChangeKind.Updated, remote: false);
        }
        Changed(commitMessage);
        return result;

        static void Walk(JsonNode? node, string path, Func<string, string> replace, List<string> fields)
        {
            switch (node)
            {
                case JsonObject o:
                    foreach (var (key, child) in o.ToList())
                        if (!NotText.Contains(key)) Visit(child, path.Length == 0 ? key : $"{path}.{key}", v => o[key] = v);
                    break;
                case JsonArray a:
                    for (var i = 0; i < a.Count; i++)
                    {
                        var at = i;
                        Visit(a[i], $"{path}[{i}]", v => a[at] = v);
                    }
                    break;
            }

            void Visit(JsonNode? child, string at, Action<string> set)
            {
                if (child is not JsonValue v || !v.TryGetValue<string>(out var text)) Walk(child, at, replace, fields);
                else if (replace(text) is var next && next != text)
                {
                    set(next);
                    fields.Add(at);
                }
            }
        }
    }

    /// <summary>Orders the folders and the requests of <paramref name="folder"/> (null: the collections), and with <paramref name="deep"/> of everything below it.</summary>
    internal async Task<int> SortAsync(Folder? folder, Comparison<TreeItem> order, bool deep)
    {
        List<IReadOnlyList<TreeItem>> groups = [];
        void Add(Folder f)
        {
            groups.Add([.. f.Folders]);
            groups.Add([.. f.Requests]);
            if (deep) f.Folders.ForEach(Add);
        }
        if (folder is not null) Add(folder);
        else
        {
            groups.Add([.. Workspace.Collections]);
            if (deep) Workspace.Collections.ForEach(Add);
        }
        var comparer = Comparer<TreeItem>.Create(order);
        List<(TreeItem Item, TreeItem Copy, int Seq)> moved = [.. groups.SelectMany(g => g.Order(comparer).Select((item, i) => (item, i))).Where(x => x.item.Seq != x.i).Select(x => (x.item, Detached(x.item), x.i))];
        if (moved.Count == 0) return 0;
        if (!await OffThread(() =>
            {
                foreach (var (_, copy, seq) in moved)
                {
                    copy.Seq = seq;
                    SaveItem(copy);
                }
            }))
            return 0;
        foreach (var (item, _, seq) in moved) item.Seq = seq;
        foreach (var (item, _, _) in moved.DistinctBy(m => (m.Item.Parent, m.Item is Folder))) SortSiblings(item);
        Committed(moved[0].Item, ChangeKind.Moved, $"Sort {folder?.Name ?? "collections"}");
        return moved.Count;
    }

    /// <summary>Brings a request, folder or environment back to its version at <paramref name="sha"/>, as History's Restore does.</summary>
    internal async Task RestoreAsync(object item, string sha)
    {
        if (item is TreeItem tree) RefuseUnsaved(tree);
        else RefuseUnsavedEnvironments();
        var path = RelativePathOf(item) ?? throw new InvalidOperationException("It has no file.");
        await CommitPendingAsync();
        if (await RunGitAsync(g => g.State().Uncommitted.Any(c => c.Path == path)))
            throw new InvalidOperationException("It has uncommitted changes, which this would overwrite. Commit or discard them first.");
        await RunGitAsync(g =>
        {
            g.Restore(sha, path);
            return true;
        });
        await ReloadFromDiskAsync(changed: [path]);
        Changed($"Restore {path} to {sha[..Math.Min(7, sha.Length)]}");
    }

    internal MonitorModel SaveMonitor(MonitorModel? existing, string name, Folder target, EnvironmentModel? env, int minutes, bool enabled)
    {
        var m = existing ?? Store.CreateMonitor(Workspace, name, target.Collection.Id);
        (m.Name, m.CollectionId, m.FolderId) = (name, target.Collection.Id, target.Parent is null ? null : target.Id);
        (m.EnvironmentId, m.IntervalMinutes, m.Enabled) = (env?.Id, minutes, enabled);
        Store.Save(m);
        MonitorChanged(m, ChangeKind.Updated);
        return m;
    }

    internal void DeleteMonitor(MonitorModel monitor)
    {
        Store.Delete(Workspace, monitor);
        MonitorChanged(monitor, ChangeKind.Deleted);
    }

    /// <summary>After a monitor was saved or deleted here: tells the sidebar, the toolbar badge and the Monitors window, and queues the auto-commit.</summary>
    internal void MonitorChanged(MonitorModel monitor, ChangeKind kind)
    {
        Publish(monitor, kind, remote: false);
        Changed($"{(kind == ChangeKind.Deleted ? "Delete" : "Update")} monitor {monitor.Name}");
    }

    void RefuseUnsaved(TreeItem item)
    {
        if (Tabs.Any(t => t.Item is TreeItem i && i.Id == item.Id && t.IsDirty))
            throw new InvalidOperationException($"\"{item.Name}\" has unsaved edits in PostFree. Save or discard them there first.");
    }
}
