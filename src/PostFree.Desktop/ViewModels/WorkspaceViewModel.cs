using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;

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
        Engine = new HttpEngine(loaded.Cookies) { WorkspaceRoot = Workspace.Root };
        if (AppSettings.Current is { } settings) PreferencesViewModel.ApplyTo(Engine, settings.Preferences);
        Runner = new RequestRunner(Engine) { Prompt = AskPromptsAsync };
        SelectedEnvironment = Workspace.Environments.FirstOrDefault(e => e.Id == State.ActiveEnvironmentId) ?? NoEnvironment;
        Tabs.CollectionChanged += (_, e) =>
        {
            foreach (TabViewModel t in e.OldItems ?? Array.Empty<TabViewModel>()) t.OnClosed();
            // A closed selected tab hands the selection to its right neighbour (else the last tab) among the shown ones, never stays selected.
            if (SelectedTab is { } selected && !Tabs.Contains(selected))
                SelectedTab = Tabs.Skip(e.OldStartingIndex).FirstOrDefault(Sidebar.InTabScope) ?? Tabs.LastOrDefault(Sidebar.InTabScope);
            SessionChanged();
        };
        RebuildTree();
        RefreshEnvironments();
        StartInfrastructure();
        StartDatabases();
        StartBrokers();
        StartProxmox();
        StartScripts();
        StartHosts();
        StartAnsible();
        if (loaded.Notices.Count > 0) Notice = string.Join(" ", loaded.Notices);
        RestoreSession(loaded.Session);
    }

    public Workspace Workspace { get; }
    public WorkspaceStore Store { get; }
    public HttpEngine Engine { get; }
    public RequestRunner Runner { get; }
    /// <summary>The Console panel: every send of this session (<see cref="ConsoleViewModel"/>).</summary>
    public ConsoleViewModel Console { get; } = new();
    public string Name => Workspace.Info.Name;

    public ObservableCollection<TreeNodeViewModel> Roots { get; } = [];
    public ObservableCollection<TabViewModel> Tabs { get; } = [];
    public RowList<EnvironmentModel> EnvironmentOptions { get; } = [];

    /// <summary>Active environment and env "current values" (incl. secrets), persisted in .postfree/state.json.</summary>
    public LocalState State { get; }

    /// <summary>What this user pinned to the top of the panes (local state only).</summary>
    public Pins Pins => field ??= new Pins(this);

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

    /// <param name="env">Defaults to the active environment.</param>
    public VariableContext CreateVariableContext(TreeItem item, EnvironmentModel? env = null)
    {
        env = EnvironmentFor(item, env);
        var vars = VariableContext.For(Workspace, item, env, State.CurrentValues(env?.Id ?? LocalState.NoEnvironmentScope));
        vars.Overlay(vars.Globals, State.CurrentValues(LocalState.GlobalsScope));
        vars.Overlay(vars.Collection, State.CurrentValues(item.Collection.Id));
        vars.StoredTokens = State.GetToken;
        return vars;
    }

    /// <summary><paramref name="env"/> (default: the active one; <see cref="NoEnvironment"/>: none) when it applies to <paramref name="item"/>'s collection, else none.</summary>
    public EnvironmentModel? EnvironmentFor(TreeItem item, EnvironmentModel? env = null)
    {
        env ??= ActiveEnvironment;
        return env is not null && env != NoEnvironment && env.AppliesTo(item.Collection) ? env : null;
    }

    /// <summary>The collection the environment picker offers environments for: the last selected request or folder tab's (null at first: all).</summary>
    public Folder? EnvironmentScope { get; private set; }

    partial void OnSelectedTabChanged(TabViewModel? value)
    {
        Perf.Frame("tab switch → next frame", Perf.Now);
        _ = Perf.Rendered("tab switch → rendered", Perf.Now);
        SessionChanged();
        if (value?.Item is not TreeItem item) return;
        var was = ActiveEnvironment; // before the refresh drops one locked to another collection
        if (EnvironmentScope != item.Collection)
        {
            EnvironmentScope = item.Collection;
            RefreshEnvironments();
        }
        FollowDefaultEnvironment(item.Collection, was);
    }

    /// <summary>Before choices moved to <see cref="LocalState.EnvironmentChoiceScope"/>: the default in the collection's own scope.</summary>
    const string LegacyDefaultKey = "defaultEnvironment";

    static string DefaultKey(Folder collection) => collection.Id + ":default";

    /// <summary>The environment a collection switches to when one of its requests is opened (this computer's choice; null: none).</summary>
    public EnvironmentModel? DefaultEnvironmentOf(Folder collection) =>
        (State.CurrentValue(LocalState.EnvironmentChoiceScope, DefaultKey(collection)) ?? State.CurrentValue(collection.Id, LegacyDefaultKey)) is { } text
        && Guid.TryParse(text, out var id) ? Workspace.Environments.FirstOrDefault(e => e.Id == id) : null;

    public void SetDefaultEnvironment(Folder collection, EnvironmentModel? env)
    {
        State.Remove(collection.Id, LegacyDefaultKey);
        if (env is null) State.Remove(LocalState.EnvironmentChoiceScope, DefaultKey(collection));
        else State.Set(LocalState.EnvironmentChoiceScope, DefaultKey(collection), env.Id.ToString());
        SaveState();
        FollowDefaultEnvironment(collection, ActiveEnvironment);
    }

    /// <summary>
    /// The environment last picked while <paramref name="collection"/>'s requests were open (<see cref="NoEnvironment"/> for none), so
    /// each collection keeps its own; null when never picked there, or when that one is gone or no longer applies.
    /// </summary>
    public EnvironmentModel? LastEnvironmentOf(Folder collection) =>
        State.CurrentValue(LocalState.EnvironmentChoiceScope, collection.Id.ToString()) switch
        {
            null => null,
            "" => NoEnvironment,
            var text => Guid.TryParse(text, out var id) && Workspace.Environments.FirstOrDefault(e => e.Id == id) is { } env && env.AppliesTo(collection) ? env : null,
        };

    /// <summary>Set while the picker follows a tab to its collection: only the user's own picks are remembered per collection.</summary>
    bool _followingScope;

    /// <summary>Remembers the pick for the collection the picker shows (<see cref="LastEnvironmentOf"/>).</summary>
    void RememberEnvironmentChoice()
    {
        if (_followingScope || EnvironmentScope is not { } collection || !Workspace.Collections.Contains(collection)) return;
        var value = ActiveEnvironment?.Id.ToString() ?? "";
        if (State.CurrentValue(LocalState.EnvironmentChoiceScope, collection.Id.ToString()) == value) return;
        State.Set(LocalState.EnvironmentChoiceScope, collection.Id.ToString(), value);
        SaveState();
    }

    /// <summary>
    /// Switches to the collection's default environment, else to the one last picked there (each collection keeps its own); else
    /// away from one locked to another collection, to the first locked to this one (or none). Says so, except for a remembered pick.
    /// </summary>
    void FollowDefaultEnvironment(Folder collection, EnvironmentModel? was)
    {
        var remembered = false;
        EnvironmentModel? env;
        if (DefaultEnvironmentOf(collection) is { } d && d.AppliesTo(collection)) env = d;
        else if (LastEnvironmentOf(collection) is { } last) (env, remembered) = (last, true);
        else env = was is not null && !was.AppliesTo(collection)
            ? Workspace.Environments.Where(e => e.CollectionId == collection.Id).OrderBy(e => e.Display, StringComparer.CurrentCultureIgnoreCase).FirstOrDefault() ?? NoEnvironment
            : null;
        if (env is null || (was ?? NoEnvironment).Id == env.Id) return;
        _followingScope = true;
        try
        {
            if (SelectedEnvironment.Id != env.Id) SetActiveEnvironment(env == NoEnvironment ? null : env);
        }
        finally
        {
            _followingScope = false;
        }
        if (remembered) return;
        Notice = env == NoEnvironment ? $"No environment: the active one is locked to another collection than {collection.Name}."
            : $"Switched to {env.Display}, the environment of {collection.Name}.";
    }

    /// <summary>The name of the collection <paramref name="env"/> is locked to ("" when it isn't; "missing collection" when that's gone).</summary>
    public string CollectionNameOf(EnvironmentModel env) => env.CollectionId is not { } id ? ""
        : Workspace.Collections.FirstOrDefault(c => c.Id == id)?.Name ?? "missing collection";

    /// <summary>The collection of the last request or folder tab, while it still exists: new environments are locked to it.</summary>
    public Folder? ScopeCollection => EnvironmentScope is { } c && Workspace.Collections.Contains(c) ? c : null;

    public void RefreshEnvironments()
    {
        var selectedId = SelectedEnvironment.Id;
        // Only those that apply to the selected tab's collection; pinned ones first (Pins), then those locked to the collection,
        // then the rest in their folders' order; one notification for the whole list.
        var scope = ScopeCollection;
        // Not the user's picks: the picker re-selecting while its list is replaced, or dropping one that doesn't apply here.
        var following = _followingScope;
        _followingScope = true;
        try
        {
            EnvironmentOptions.ReplaceAll(Workspace.Environments.Where(e => scope is null || e.AppliesTo(scope))
                .OrderBy(e => Pins.IsPinned(Pins.Environment(e.Id)) ? 0 : e.CollectionId is null ? 2 : 1).Prepend(NoEnvironment).ToList());
            SelectedEnvironment = EnvironmentOptions.FirstOrDefault(e => e.Id == selectedId) ?? NoEnvironment;
        }
        finally
        {
            _followingScope = following;
        }
    }

    // ---- Search: debounced, matched off the UI thread, applied as one row list (WorkspaceViewModel.Sidebar.cs) ----

    partial void OnSearchTextChanged(string value)
    {
        // Typing waits out the debounce; clearing (Esc, the clear button, the last backspace) shows the whole tree at once.
        ScheduleFilter(value, immediate: value.Trim().Length == 0);
        SessionChanged();
    }

    // ---- Tree operations ----
    // Store calls run on the pool against detached stand-ins (an item's own fields, a parent's path and sibling seqs), so the
    // live model the UI reads is not touched there; the result is applied back here in one batch (one Committed: tree, messages,
    // mutation counter, auto-commit). Store.Mutated still fires per file for realtime, from the pool thread.

    void RevealAndRename(TreeItem item)
    {
        RebuildTree(item);
        if (FindNode(item) is not { } node) return;
        node.IsSelected = true;
        node.BeginRenameCommand.Execute(null);
    }

    /// <summary>One create at a time: each picks its seq and unique file name after the previous one is on disk and in the model.</summary>
    readonly SemaphoreSlim _createGate = new(1, 1);

    /// <summary>
    /// Writes the new item on the pool (into a stand-in parent / scratch workspace), then attaches it to the live model and
    /// shows it in rename mode (or only reveals it, <paramref name="rename"/> false). Null if the write failed (the error was shown).
    /// </summary>
    internal async Task<T?> CreateAsync<T>(Folder? parent, string commitMessage, Func<Workspace, Folder?, T> create, bool rename = true) where T : TreeItem
    {
        await _createGate.WaitAsync();
        try
        {
            var standIn = parent is null ? null : StandIn(parent);
            var scratch = new Workspace { Root = Workspace.Root, Info = Workspace.Info };
            scratch.Collections.AddRange(Workspace.Collections);
            T? created = null;
            if (!await OffThread(() => created = create(scratch, standIn))) return null;
            var t = Perf.Now;
            Attach(created!, parent);
            Committed(created, ChangeKind.Created, commitMessage);
            if (rename) RevealAndRename(created!);
            else Reveal(created!); // Committed already synced the tree
            Perf.Log("new item → tree, rename (UI thread)", t);
            return created;
        }
        finally { _createGate.Release(); }
    }

    public void NewCollection() => _ = NewCollectionAsync();

    internal Task<Folder?> NewCollectionAsync()
    {
        Perf.Command("new collection");
        return CreateAsync(null, "Add collection", (ws, _) => Store.CreateCollection(ws, "New Collection"));
    }

    public void NewFolder(Folder parent) => _ = NewFolderAsync(parent);

    internal Task<Folder?> NewFolderAsync(Folder parent)
    {
        Perf.Command("new folder");
        return CreateAsync(parent, $"Add folder to {parent.Name}", (_, p) => Store.CreateFolder(p!, "New Folder"));
    }

    public void NewRequest(Folder parent, RequestKind kind) => _ = NewRequestAsync(parent, kind);

    internal async Task<RequestItem?> NewRequestAsync(Folder parent, RequestKind kind)
    {
        Perf.Command("new request");
        var name = kind switch
        {
            RequestKind.GraphQL => "New GraphQL Request",
            RequestKind.WebSocket => "New WebSocket",
            RequestKind.Grpc => "New gRPC Request",
            RequestKind.Sse => "New SSE Stream",
            RequestKind.SocketIo => "New Socket.IO",
            RequestKind.Mqtt => "New MQTT Connection",
            _ => "New Request",
        };
        var req = await CreateAsync(parent, $"Add request to {parent.Name}", (_, p) => Store.CreateRequest(p!, name, kind));
        if (req is not null) Open(req);
        return req;
    }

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

    /// <summary>Copies a request, folder or collection, with the unsaved edits of its open tabs; null when it failed.</summary>
    internal async Task<TreeItem?> DuplicateAsync(TreeItem item)
    {
        Perf.Command($"duplicate {item.Name}");
        var shape = Shape(item);
        var edited = EditedRequests();
        var parent = item.Parent;
        var standInParent = parent is null ? null : StandIn(parent);
        var scratch = new Workspace { Root = Workspace.Root, Info = Workspace.Info };
        scratch.Collections.AddRange(Workspace.Collections);
        TreeItem? copy = null;
        if (!await OffThread(() => copy = item switch
            {
                Folder { Parent: null } c => CopyFolder(c, Store.CreateCollection(scratch, c.Name + " Copy"), shape, edited),
                Folder f => CopyFolder(f, Store.CreateFolder(standInParent!, f.Name + " Copy"), shape, edited),
                RequestItem r => CopyRequest(edited.GetValueOrDefault(r.Id) ?? r, standInParent!, r.Name + " Copy"),
                _ => throw new InvalidOperationException(),
            }))
            return null;
        Attach(copy!, parent);
        Committed(copy, ChangeKind.Created, $"Duplicate {item.Name}");
        Reveal(copy!);
        return copy;
    }

    /// <summary>UI thread: the open tabs' unsaved requests by id. A copy is what the user sees, not the file behind a dirty tab.</summary>
    Dictionary<Guid, RequestItem> EditedRequests() =>
        Tabs.OfType<RequestTabViewModel>().Where(t => t.IsDirty).ToDictionary(t => t.ItemModel.Id, t => t.BuildRequest());

    /// <summary>
    /// UI thread: snapshot of a folder subtree's child lists. Copies are built under stand-ins on the pool,
    /// so only the source's lists (which the UI may mutate meanwhile) need capturing here.
    /// </summary>
    static Dictionary<Folder, (Folder[] Folders, RequestItem[] Requests)> Shape(TreeItem item)
    {
        Dictionary<Folder, (Folder[] Folders, RequestItem[] Requests)> shape = [];
        void Capture(Folder f)
        {
            shape[f] = ([.. f.Folders], [.. f.Requests]);
            foreach (var sub in f.Folders) Capture(sub);
        }
        if (item is Folder source) Capture(source);
        return shape;
    }

    /// <summary>Pool thread: reads the source items (not their lists, see <paramref name="shape"/>) and writes the copies.</summary>
    Folder CopyFolder(Folder source, Folder target, Dictionary<Folder, (Folder[] Folders, RequestItem[] Requests)> shape,
        Dictionary<Guid, RequestItem> edited)
    {
        target.Description = source.Description;
        target.Auth = Clone(source.Auth);
        target.Scripts = Clone(source.Scripts);
        target.Variables = Clone(source.Variables);
        Store.Save(target);
        var (folders, requests) = shape[source];
        foreach (var sub in folders) CopyFolder(sub, Store.CreateFolder(target, sub.Name), shape, edited);
        foreach (var req in requests) CopyRequest(edited.GetValueOrDefault(req.Id) ?? req, target, req.Name);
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
        if (!await Ui.ConfirmAsync($"Delete {what}", $"Delete \"{item.Name}\"{(item is Folder ? " and everything in it" : "")}? This cannot be undone.", "Delete", danger: true))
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
                _ = Ui.AlertAsync("PostFree", "Cannot move a folder into itself.");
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
            _ = Ui.AlertAsync("PostFree", ex.Message);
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

    /// <summary>The workspace home: its collections. One per workspace; opening it again focuses it.</summary>
    public void OpenHome()
    {
        var tab = Tabs.OfType<WorkspaceHomeViewModel>().FirstOrDefault();
        if (tab is null) Tabs.Add(tab = new WorkspaceHomeViewModel(this));
        SelectedTab = tab;
    }

    /// <summary>The Developer tools tab; one per workspace, opening it again focuses it.</summary>
    public ToolsTabViewModel OpenTools()
    {
        var tab = Tabs.OfType<ToolsTabViewModel>().FirstOrDefault();
        if (tab is null) Tabs.Add(tab = new ToolsTabViewModel(this));
        SelectedTab = tab;
        return tab;
    }

    /// <summary>The Assistant tab, hosting the app's assistant; one per workspace.</summary>
    public AssistantTabViewModel OpenAssistant(AssistantViewModel assistant)
    {
        var tab = Tabs.OfType<AssistantTabViewModel>().FirstOrDefault();
        if (tab is null) Tabs.Add(tab = new AssistantTabViewModel(this, assistant));
        SelectedTab = tab;
        return tab;
    }

    public void OpenEnvironments()
    {
        var tab = Tabs.OfType<EnvironmentsTabViewModel>().FirstOrDefault();
        if (tab is null) Tabs.Add(tab = new EnvironmentsTabViewModel(this));
        SelectedTab = tab;
    }

    /// <summary>The Variables tab on a collection's variables, or the globals (null).</summary>
    public void EditVariables(Folder? collection)
    {
        OpenEnvironments();
        if (SelectedTab is EnvironmentsTabViewModel tab) tab.Edit(collection is null ? tab.GlobalSet : tab.Collections.FirstOrDefault(c => c.Collection == collection));
    }

    public async Task CloseTabAsync(TabViewModel tab)
    {
        if (tab.IsDirty)
        {
            var save = await Ui.ChooseAsync("Unsaved changes", $"Save changes to \"{tab.Title}\" before closing?", "Save", "Don't save");
            if (save is null) return;
            if (save == true && !await tab.SaveForCloseAsync()) return; // cancelled or failed: the tab stays open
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
            _ = Ui.AlertAsync("PostFree", ex.Message);
        }
    }
}
