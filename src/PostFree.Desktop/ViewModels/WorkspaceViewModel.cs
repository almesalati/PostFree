using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.ViewModels;

/// <summary>One open workspace: its tree, tabs, environments and the HttpEngine (cookie jar) it owns.</summary>
public sealed partial class WorkspaceViewModel : ObservableObject
{
    /// <summary>Sentinel for "no environment" in the selector.</summary>
    public static readonly EnvironmentModel NoEnvironment = new() { Name = "No environment" };

    /// <summary>Builds the workspace from files already read by <see cref="Load"/>. Call on the UI thread.</summary>
    public WorkspaceViewModel(LoadedWorkspace loaded)
    {
        Workspace = loaded.Workspace;
        Store = new WorkspaceStore(Workspace.Root);
        State = loaded.State;
        Engine = new HttpEngine(loaded.Cookies);
        Runner = new RequestRunner(Engine);
        SelectedEnvironment = Workspace.Environments.FirstOrDefault(e => e.Id == State.ActiveEnvironmentId) ?? NoEnvironment;
        Tabs.CollectionChanged += (_, e) =>
        {
            foreach (TabViewModel t in e.OldItems ?? Array.Empty<TabViewModel>()) t.OnClosed();
            SessionChanged();
        };
        VisibleRoots = Roots;
        RebuildTree();
        RefreshEnvironments();
        if (loaded.Notices.Count > 0) Notice = string.Join(" ", loaded.Notices);
        RestoreSession(loaded.Session);
    }

    public Workspace Workspace { get; }
    public WorkspaceStore Store { get; }
    public HttpEngine Engine { get; }
    public RequestRunner Runner { get; }
    public string Name => Workspace.Info.Name;

    public ObservableCollection<TreeNodeViewModel> Roots { get; } = [];

    /// <summary>What the tree shows: <see cref="Roots"/>, or the matching subset while searching.</summary>
    [ObservableProperty] public partial IList<TreeNodeViewModel> VisibleRoots { get; private set; } = [];
    public ObservableCollection<TabViewModel> Tabs { get; } = [];
    public ObservableCollection<EnvironmentModel> EnvironmentOptions { get; } = [];

    /// <summary>Active environment and env "current values" (incl. secrets), persisted in .postfree/state.json.</summary>
    public LocalState State { get; }

    [ObservableProperty] public partial TabViewModel? SelectedTab { get; set; }
    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial EnvironmentModel SelectedEnvironment { get; set; }

    /// <summary>Non-blocking message (e.g. a corrupt local file was set aside).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string Notice { get; set; } = "";

    public bool HasNotice
    {
        get => Notice.Length > 0;
        set { if (!value) Notice = ""; }
    }

    public EnvironmentModel? ActiveEnvironment => SelectedEnvironment == NoEnvironment ? null : SelectedEnvironment;

    public VariableContext CreateVariableContext(TreeItem item) =>
        VariableContext.For(Workspace, item, ActiveEnvironment,
            ActiveEnvironment is { } env ? State.CurrentValues(env.Id) : null);

    partial void OnSelectedTabChanged(TabViewModel? value)
    {
        _ = Perf.Rendered("tab switch → rendered", Perf.Now);
        SessionChanged();
    }

    public void RefreshEnvironments()
    {
        var selectedId = SelectedEnvironment.Id;
        EnvironmentOptions.Clear();
        EnvironmentOptions.Add(NoEnvironment);
        foreach (var e in Workspace.Environments) EnvironmentOptions.Add(e);
        SelectedEnvironment = EnvironmentOptions.FirstOrDefault(e => e.Id == selectedId) ?? NoEnvironment;
    }

    // ---- Search: debounced, matched off the UI thread, applied in one pass ----

    CancellationTokenSource? _filter;

    partial void OnSearchTextChanged(string value)
    {
        ScheduleFilter(value, immediate: false);
        SessionChanged();
    }

    async void ScheduleFilter(string text, bool immediate)
    {
        _filter?.Cancel();
        var cts = _filter = new CancellationTokenSource();
        try
        {
            if (!immediate) await Task.Delay(150, cts.Token);
            var t = Perf.Now;
            // Snapshot on the UI thread (DFS order, parent index), match on the pool, apply back here.
            var flat = new List<(TreeNodeViewModel Node, string Name, int Parent)>();
            void Walk(TreeNodeViewModel n, int parent)
            {
                var index = flat.Count;
                flat.Add((n, n.Name, parent));
                foreach (var c in n.Children) Walk(c, index);
            }
            foreach (var r in Roots) Walk(r, -1);
            var query = text.Trim();
            var (visible, expand) = await Task.Run(() => TreeFilter.Compute(flat.ConvertAll(f => (f.Name, f.Parent)), query), cts.Token);
            if (cts.IsCancellationRequested) return;
            for (var i = 0; i < flat.Count; i++)
            {
                var node = flat[i].Node;
                node.IsVisible = visible[i];
                if (expand[i]) node.IsExpanded = true;
                if (query.Length == 0) { if (node.Items != node.Children) node.Items = node.Children; }
                else if (node.Children.Count > 0) node.Items = [.. node.Children.Where(c => c.IsVisible)];
            }
            VisibleRoots = query.Length == 0 ? Roots : [.. Roots.Where(r => r.IsVisible)];
            _ = Perf.Rendered("search filter → rendered", t);
        }
        catch (OperationCanceledException) { }
    }

    // ---- Tree operations ----
    // Creating one item writes one small file, so it stays inline. Rename, move, duplicate and delete can touch hundreds of files:
    // their store calls run on the pool against detached stand-ins (an item's own fields, a parent's path and sibling seqs), so the
    // live model the UI reads is not touched there; the result is applied back here in one batch (one Committed: tree, messages,
    // mutation counter, auto-commit). Store.Mutated still fires per file for realtime, from the pool thread.

    void RevealAndRename(TreeItem item)
    {
        RebuildTree(item);
        if (FindNode(item) is not { } node) return;
        node.IsSelected = true;
        node.BeginRenameCommand.Execute(null);
    }

    public void NewCollection() => Try(() =>
    {
        var c = Store.CreateCollection(Workspace, "New Collection");
        Committed(c, ChangeKind.Created, "Add collection");
        RevealAndRename(c);
    });

    public void NewFolder(Folder parent) => Try(() =>
    {
        var f = Store.CreateFolder(parent, "New Folder");
        Committed(f, ChangeKind.Created, $"Add folder to {parent.Name}");
        RevealAndRename(f);
    });

    public void NewRequest(Folder parent, RequestKind kind) => Try(() =>
    {
        var req = Store.CreateRequest(parent, kind switch
        {
            RequestKind.GraphQL => "New GraphQL Request",
            RequestKind.WebSocket => "New WebSocket",
            RequestKind.Grpc => "New gRPC Request",
            _ => "New Request",
        }, kind);
        Committed(req, ChangeKind.Created, $"Add request to {parent.Name}");
        RevealAndRename(req);
        Open(req);
    });

    public void Rename(TreeNodeViewModel node, string name) => _ = RenameAsync(node.Item, name);

    internal async Task RenameAsync(TreeItem item, string name)
    {
        Perf.Command($"rename {item.Name}");
        var standIn = Detached(item);
        if (!await OffThread(() => Store.Rename(standIn, name))) return;
        (item.Name, item.Path) = (name, standIn.Path);
        if (item is Folder f) RebasePaths(f);
        Committed(item, ChangeKind.Renamed, $"Rename {name}");
    }

    public void Duplicate(TreeItem item) => _ = DuplicateAsync(item);

    internal async Task DuplicateAsync(TreeItem item)
    {
        Perf.Command($"duplicate {item.Name}");
        // The copy is a new subtree built under stand-ins; only the source's child lists need a snapshot taken here.
        Dictionary<Folder, (Folder[] Folders, RequestItem[] Requests)> shape = [];
        void Capture(Folder f)
        {
            shape[f] = ([.. f.Folders], [.. f.Requests]);
            foreach (var sub in f.Folders) Capture(sub);
        }
        if (item is Folder source) Capture(source);
        var parent = item.Parent;
        var standInParent = parent is null ? null : StandIn(parent);
        var scratch = new Workspace { Root = Workspace.Root, Info = Workspace.Info };
        scratch.Collections.AddRange(Workspace.Collections);
        TreeItem? copy = null;
        if (!await OffThread(() => copy = item switch
            {
                Folder { Parent: null } c => CopyFolder(c, Store.CreateCollection(scratch, c.Name + " Copy"), shape),
                Folder f => CopyFolder(f, Store.CreateFolder(standInParent!, f.Name + " Copy"), shape),
                RequestItem r => CopyRequest(r, standInParent!, r.Name + " Copy"),
                _ => throw new InvalidOperationException(),
            }))
            return;
        Attach(copy!, parent);
        Committed(copy, ChangeKind.Created, $"Duplicate {item.Name}");
        Reveal(copy!);
    }

    /// <summary>Pool thread: reads the source items (not their lists, see <paramref name="shape"/>) and writes the copies.</summary>
    Folder CopyFolder(Folder source, Folder target, Dictionary<Folder, (Folder[] Folders, RequestItem[] Requests)> shape)
    {
        target.Description = source.Description;
        target.Auth = Clone(source.Auth);
        target.Scripts = Clone(source.Scripts);
        target.Variables = Clone(source.Variables);
        Store.Save(target);
        var (folders, requests) = shape[source];
        foreach (var sub in folders) CopyFolder(sub, Store.CreateFolder(target, sub.Name), shape);
        foreach (var req in requests) CopyRequest(req, target, req.Name);
        return target;
    }

    RequestItem CopyRequest(RequestItem source, Folder parent, string name)
    {
        var created = Store.CreateRequest(parent, name, source.Kind);
        var copy = Clone(source);
        (copy.Id, copy.Name, copy.Seq, copy.Parent, copy.Path) = (created.Id, created.Name, created.Seq, parent, created.Path);
        parent.Requests[parent.Requests.IndexOf(created)] = copy;
        Store.Save(copy);
        return copy;
    }

    static T Clone<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, WorkspaceStore.Json), WorkspaceStore.Json)!;

    /// <summary>A copy of the item's own fields at its path, under a throwaway parent: store calls on it can't touch the model.</summary>
    static TreeItem Detached(TreeItem item)
    {
        var copy = item is Folder f ? Clone(f) : (TreeItem)Clone((RequestItem)item);
        (copy.Path, copy.Parent) = (item.Path, new Folder());
        return copy;
    }

    /// <summary>A folder's path and current children (for the next seq), so the store can add to it without touching the real one.</summary>
    static Folder StandIn(Folder folder)
    {
        var standIn = new Folder { Id = folder.Id, Path = folder.Path };
        standIn.Folders.AddRange(folder.Folders);
        standIn.Requests.AddRange(folder.Requests);
        return standIn;
    }

    void SaveItem(TreeItem item)
    {
        if (item is Folder f) Store.Save(f);
        else Store.Save((RequestItem)item);
    }

    public async Task DeleteAsync(TreeItem item)
    {
        var what = item switch { Folder { Parent: null } => "collection", Folder => "folder", _ => "request" };
        if (!await Dialogs.ConfirmAsync($"Delete {what}", $"Delete \"{item.Name}\"{(item is Folder ? " and everything in it" : "")}? This cannot be undone.", "Delete"))
            return;
        await DeleteCoreAsync(item);
    }

    internal async Task DeleteCoreAsync(TreeItem item)
    {
        Perf.Command($"delete {item.Name}");
        var standIn = Detached(item);
        if (!await OffThread(() => Store.Delete(new Workspace { Root = Workspace.Root, Info = Workspace.Info }, standIn))) return;
        if (item.Parent is null) Workspace.Collections.Remove((Folder)item);
        else Detach(item);
        Committed(item, ChangeKind.Deleted, $"Delete {item.Name}");
    }

    /// <summary>
    /// Drag/drop. Dropping on a folder's body moves the item into it; dropping on a request (or the top edge of a folder,
    /// <paramref name="before"/>) places it just before the target among the target's siblings.
    /// </summary>
    public void Drop(TreeItem dragged, TreeItem target, bool before) => _ = DropAsync(dragged, target, before);

    internal async Task DropAsync(TreeItem dragged, TreeItem target, bool before)
    {
        if (dragged == target) return;
        Folder? dest = null;
        var into = false;
        if (dragged is Folder { Parent: null })
        {
            if (target is not Folder { Parent: null }) return; // collections only reorder among themselves
        }
        else
        {
            into = !before && target is Folder;
            dest = into ? (Folder)target : target.Parent;
            if (dest is null) return; // "before a collection" for a non-collection: ignore
            if (dragged is Folder self && dest.Chain().Contains(self))
            {
                _ = Dialogs.ErrorAsync("Cannot move a folder into itself.");
                return;
            }
        }
        var moving = dest is not null && dragged.Parent != dest;
        var reorder = !into && dragged.GetType() == target.GetType();
        if (!moving && !reorder) return;
        Perf.Command($"move {dragged.Name}");

        // The final sibling order is decided here; the pool only writes files (seq changes, and the move itself).
        List<TreeItem> order = [.. (dragged switch { Folder { Parent: null } => Workspace.Collections, Folder => dest!.Folders, _ => (IEnumerable<TreeItem>)dest!.Requests }).Where(s => s != dragged)];
        if (reorder) order.Insert(order.IndexOf(target), dragged);
        List<(TreeItem Item, int Seq)> reseq = reorder ? [.. order.Select((s, i) => (s, i)).Where(x => x.s.Seq != x.i || (moving && x.s == dragged))] : [];
        var standIn = Detached(dragged);
        var standInDest = moving ? StandIn(dest!) : null;
        if (!await OffThread(() =>
            {
                if (moving) Store.Move(standIn, standInDest!);
                foreach (var (item, seq) in reseq)
                {
                    var copy = item == dragged ? standIn : Detached(item);
                    copy.Seq = seq;
                    SaveItem(copy);
                }
            }))
            return;
        if (moving)
        {
            if (dragged.Parent is null) Workspace.Collections.Remove((Folder)dragged);
            else Detach(dragged);
            (dragged.Path, dragged.Seq) = (standIn.Path, standIn.Seq);
            if (dragged is Folder f) RebasePaths(f);
            Attach(dragged, dest);
        }
        foreach (var (item, seq) in reseq) item.Seq = seq;
        SortSiblings(dragged);
        Committed(dragged, ChangeKind.Moved, $"Move {dragged.Name}");
        Reveal(dragged);
    }

    /// <summary>Runs store work on the pool; failures become an error dialog and false (the model is then unchanged).</summary>
    async Task<bool> OffThread(Action work)
    {
        try
        {
            await Task.Run(work);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _ = Dialogs.ErrorAsync(ex.Message);
            return false;
        }
    }

    // ---- Tabs ----

    public void Open(TreeItem item)
    {
        _ = Perf.Rendered("tab open → rendered", Perf.Now);
        var tab = Tabs.FirstOrDefault(t => t.Item is TreeItem i && i.Id == item.Id);
        if (tab is null)
        {
            tab = item switch
            {
                RequestItem r => new RequestTabViewModel(this, r),
                Folder f => new FolderTabViewModel(this, f),
                _ => throw new InvalidOperationException(),
            };
            Tabs.Add(tab);
        }
        SelectedTab = tab;
    }

    public void OpenEnvironments()
    {
        var tab = Tabs.OfType<EnvironmentsTabViewModel>().FirstOrDefault();
        if (tab is null) Tabs.Add(tab = new EnvironmentsTabViewModel(this));
        SelectedTab = tab;
    }

    public async Task CloseTabAsync(TabViewModel tab)
    {
        if (tab.IsDirty)
        {
            var save = await Dialogs.AskSaveAsync(tab.Title);
            if (save is null) return;
            if (save == true) tab.Save();
        }
        Tabs.Remove(tab);
    }

    /// <summary>
    /// A tab whose item was deleted remotely keeps its edits as a new item: in the old parent if it still exists,
    /// else the first collection, else a new "Recovered" collection.
    /// </summary>
    internal T Recreate<T>(T detached) where T : TreeItem
    {
        var parent = detached.Parent is { } p && FindItem(p.Id) is Folder live ? live : null;
        TreeItem created = detached switch
        {
            RequestItem r => Store.CreateRequest(parent ?? Workspace.Collections.FirstOrDefault() ?? Store.CreateCollection(Workspace, "Recovered"), r.Name, r.Kind),
            Folder when parent is null => Store.CreateCollection(Workspace, detached.Name),
            Folder => Store.CreateFolder(parent!, detached.Name),
            _ => throw new InvalidOperationException(),
        };
        Committed(created, ChangeKind.Created, $"Recreate {detached.Name}");
        return (T)created;
    }

    /// <summary>Store operations hit the file system; surface failures instead of crashing.</summary>
    void Try(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _ = Dialogs.ErrorAsync(ex.Message);
        }
    }
}

/// <summary>Sidebar search over a flattened tree (DFS order; each entry's parent index, -1 for roots).</summary>
public static class TreeFilter
{
    /// <summary>
    /// A node shows if it matches, an ancestor matches (a matching folder shows all its children), or a descendant shows.
    /// Non-matching folders with a visible descendant get expanded.
    /// </summary>
    public static (bool[] Visible, bool[] Expand) Compute(IReadOnlyList<(string Name, int Parent)> nodes, string text)
    {
        var n = nodes.Count;
        var matched = new bool[n];
        var descendant = new bool[n];
        var visible = new bool[n];
        var expand = new bool[n];
        for (var i = 0; i < n; i++)
        {
            var parent = nodes[i].Parent;
            matched[i] = text.Length == 0 || (parent >= 0 && matched[parent]) || nodes[i].Name.Contains(text, StringComparison.OrdinalIgnoreCase);
        }
        for (var i = n - 1; i >= 0; i--)
        {
            visible[i] = matched[i] || descendant[i];
            expand[i] = !matched[i] && descendant[i];
            if (visible[i] && nodes[i].Parent >= 0) descendant[nodes[i].Parent] = true;
        }
        return (visible, expand);
    }
}
