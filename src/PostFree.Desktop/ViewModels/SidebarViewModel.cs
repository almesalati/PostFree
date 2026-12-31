using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Model;
using PostFree.Core.Server;
using PostFree.Core.Storage;
using PostFree.Core.Text;

namespace PostFree.Desktop.ViewModels;

public enum SidebarSort { Manual, Name, Method }

/// <summary>
/// Sidebar of one workspace. The tree is shown as a flat, virtualized list of rows (<see cref="Rows"/>): expansion, search,
/// filters, sort and the active collection all produce a new node list, which re-points the list's long-lived row slots and adds or
/// removes slots only at the end. The list panel keeps its containers. Also: environments, recently sent requests and monitors.
/// </summary>
public sealed partial class SidebarViewModel : ObservableObject, IRecipient<WorkspaceChanged>
{
    readonly WorkspaceViewModel _ws;
    CancellationTokenSource? _rebuild;
    bool _rowsPending, _applying, _showFollowed;
    TreeNodeViewModel? _followed; // the active tab's row, selected by FollowTab
    TreeItem? _clipboard;
    MonitorScheduler? _scheduler;

    public SidebarViewModel(WorkspaceViewModel ws)
    {
        _ws = ws;
        WeakReferenceMessenger.Default.Register(this);
        foreach (var f in MethodFilters.Concat(KindFilters)) f.PropertyChanged += (_, _) => FiltersChanged();
        ws.Tabs.CollectionChanged += OnTabsChanged;
        ws.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(WorkspaceViewModel.SelectedEnvironment)) RefreshEnvironments();
            else if (e.PropertyName == nameof(WorkspaceViewModel.SelectedTab)) FollowTab();
        };
        RefreshEnvironments();
        ws.Pins.Changed += key =>
        {
            if (!key.StartsWith(Pins.EnvironmentKind, StringComparison.Ordinal)) return;
            ws.RefreshEnvironments();
            RefreshEnvironments();
        };
        _ = SeedHistoryAsync();
        RefreshMonitors(); // again once the workspace is shown and its scheduler started (MainViewModel)
        RowsChanged();
    }

    /// <summary>What the tree list shows, in order.</summary>
    public SidebarRows Rows { get; } = [];

    /// <summary>The Environments section's rows: folders (open unless collapsed) and environments, indented.</summary>
    public RowList<SidebarEnvironmentRow> Environments { get; } = [];
    public ObservableCollection<SidebarHistoryEntry> History { get; } = [];
    public ObservableCollection<SidebarMonitor> Monitors { get; } = [];

    /// <summary>Raised after the rows were rebuilt so the view can scroll <c>node</c> into view and focus it.</summary>
    public event Action<TreeNodeViewModel>? RevealRequested;

    /// <summary>The active tab's row was selected: the view scrolls to it if the list shows it, and leaves the focus where it is.</summary>
    public event Action<TreeNodeViewModel>? FollowedTab;

    public TreeNodeViewModel? Selected => Rows.FirstOrDefault(r => r.IsSelected)?.Node;

    // ---- Sort and filters ----

    [ObservableProperty] public partial SidebarSort Sort { get; set; }
    partial void OnSortChanged(SidebarSort value) => RowsChanged();

    public IReadOnlyList<SidebarFilter> MethodFilters { get; } = [.. "GET POST PUT PATCH DELETE HEAD OPTIONS".Split(' ').Select(m => new SidebarFilter(m))];
    public IReadOnlyList<SidebarFilter> KindFilters { get; } = [new("HTTP", RequestKind.Http), new("GraphQL", RequestKind.GraphQL), new("WebSocket", RequestKind.WebSocket), new("gRPC", RequestKind.Grpc), new("SSE", RequestKind.Sse), new("Socket.IO", RequestKind.SocketIo), new("MQTT", RequestKind.Mqtt)];

    [ObservableProperty] public partial bool UnsavedOnly { get; set; }
    partial void OnUnsavedOnlyChanged(bool value) => FiltersChanged();

    public bool IsFiltered => UnsavedOnly || MethodFilters.Any(f => f.IsChecked) || KindFilters.Any(f => f.IsChecked);

    void FiltersChanged()
    {
        OnPropertyChanged(nameof(IsFiltered));
        RowsChanged();
    }

    [RelayCommand]
    void ClearFilters()
    {
        foreach (var f in MethodFilters.Concat(KindFilters)) f.IsChecked = false;
        UnsavedOnly = false;
    }

    [RelayCommand] void SetSort(SidebarSort sort) => Sort = sort;

    [RelayCommand] void ClearSearch() => _ws.SearchText = "";

    /// <summary>Search and filters look in every collection, not just the active one.</summary>
    [ObservableProperty] public partial bool SearchAll { get; set; }
    partial void OnSearchAllChanged(bool value) { if (Filtering) RowsChanged(); }

    bool Filtering => _ws.SearchText.Trim().Length > 0 || IsFiltered;

    // ---- Active collection: the tree shows one collection (or all of them) ----

    /// <summary>Palette payload for "All collections".</summary>
    public static readonly object AllCollections = new();

    Guid? _activeId;

    /// <summary>The tree shows every collection (the old view, for moving items between collections).</summary>
    [ObservableProperty] public partial bool ShowAll { get; private set; }
    partial void OnShowAllChanged(bool value) => OnPropertyChanged(nameof(IsRenamingActive));

    /// <summary>
    /// The picker's name is replaced by its rename box. Only in the single-collection view: with all collections shown the
    /// collection's own row holds the rename box and the picker keeps its caption.
    /// </summary>
    public bool IsRenamingActive => !ShowAll && ActiveCollection is { IsEditing: true };

    /// <summary>A node entered or left rename mode; after a rename the picker re-reads the collection's name from the model.</summary>
    public void EditingChanged(TreeNodeViewModel node)
    {
        OnPropertyChanged(nameof(IsRenamingActive));
        if (!node.IsEditing && node.IsCollection) OnPropertyChanged(nameof(ActiveCollection));
    }

    /// <summary>The collection the tree is scoped to: the last chosen one, else the first. Null when there are none.</summary>
    public TreeNodeViewModel? ActiveCollection => _ws.Roots.FirstOrDefault(r => r.Item.Id == _activeId) ?? _ws.Roots.FirstOrDefault();

    /// <summary>The active collection's folder (null in the all-collections view): where "new" and paste go by default.</summary>
    public Folder? ActiveFolder => ShowAll ? null : ActiveCollection?.Item as Folder;

    /// <summary>Picker caption: the active collection's request count (all collections: every request). A bare number, as on folder
    /// rows, so a narrow sidebar keeps room for the name.</summary>
    public int ActiveCount => ShowAll ? _ws.Workspace.Collections.Sum(CountRequests) : ActiveCollection?.Item is Folder f ? CountRequests(f) : 0;

    public static int CountRequests(Folder f) => f.Requests.Count + f.Folders.Sum(CountRequests);

    public static string RequestsText(int count) => count == 1 ? "1 request" : $"{count} requests";

    /// <summary>Scopes the tree to <paramref name="collection"/>; null shows all collections. Saved in the session.</summary>
    public void SelectCollection(Folder? collection)
    {
        if (collection is not null) _activeId = collection.Id;
        ShowAll = collection is null;
        OnPropertyChanged(nameof(ActiveCollection));
        OnPropertyChanged(nameof(ActiveCount));
        _ws.SessionChanged();
        RowsChanged();
        EnvironmentScopeChanged();
        TabScopeChanged();
    }

    /// <summary>The session's choice; an unknown id falls back to the first collection.</summary>
    public void RestoreActive(Guid? id, bool all)
    {
        _activeId = id;
        ShowAll = all;
        OnPropertyChanged(nameof(ActiveCollection));
        RowsChanged();
        EnvironmentScopeChanged();
        TabScopeChanged();
    }

    /// <summary>For the session file: the active collection's id and whether all collections are shown.</summary>
    public (Guid? Id, bool All) ActiveState => (ActiveCollection?.Item.Id, ShowAll);

    /// <summary>Ctrl+Alt+Down / Up: the next / previous collection (from the all-collections view: the first / last).</summary>
    public void CycleCollection(int delta)
    {
        var roots = _ws.Roots;
        if (roots.Count == 0) return;
        var at = ShowAll ? (delta > 0 ? -1 : roots.Count) : roots.IndexOf(ActiveCollection!);
        SelectCollection((Folder)roots[((at + delta) % roots.Count + roots.Count) % roots.Count].Item);
    }

    /// <summary>App-wide: the sidebar follows the active tab: its collection and its row.</summary>
    public bool FollowActiveTab
    {
        get => AppSettings.Current?.SidebarFollowsTab ?? true;
        set
        {
            if (AppSettings.Current is not { } settings || settings.SidebarFollowsTab == value) return;
            settings.SidebarFollowsTab = value;
            settings.Save();
            OnPropertyChanged();
        }
    }

    // ---- Tabs of the active collection ----

    /// <summary>App-wide: only the active collection's requests and folders show as tabs. The others stay open, hidden, and opening
    /// one switches the sidebar to its collection.</summary>
    public bool ScopeTabs
    {
        get => AppSettings.Current?.TabsFollowCollection ?? false;
        set
        {
            if (AppSettings.Current is not { } settings || settings.TabsFollowCollection == value) return;
            settings.TabsFollowCollection = value;
            settings.Save();
            OnPropertyChanged();
            if (value) FollowTab(); // the selected tab stays: its collection becomes the active one
            TabScopeChanged();
        }
    }

    /// <summary>Which tabs show changed.</summary>
    public event Action? ShownTabsChanged;

    /// <summary>Collection → its item whose tab was selected last (ids: a closed tab isn't kept alive).</summary>
    readonly Dictionary<Guid, Guid> _lastItem = [];

    /// <summary>Whether the tab belongs to what the sidebar shows; true for tabs of no collection and items that were deleted.</summary>
    public bool InTabScope(TabViewModel tab) => !ScopeTabs || ShowAll || tab.Item is not TreeItem item || _ws.FindItem(item.Id) != item
        || item.Collection.Id == ActiveCollection?.Item.Id;

    void TabScopeChanged()
    {
        // The selected tab is out of the new scope: the collection's last used tab, else its first, else a tab of no collection.
        if (_ws.SelectedTab is { } selected && !InTabScope(selected))
        {
            var shown = _ws.Tabs.Where(InTabScope).ToList();
            var own = shown.Where(t => t.Item is TreeItem).ToList();
            var last = ActiveCollection is { } c ? _lastItem.GetValueOrDefault(c.Item.Id) : default;
            _ws.SelectedTab = own.FirstOrDefault(t => ((TreeItem)t.Item!).Id == last) ?? own.FirstOrDefault() ?? shown.FirstOrDefault();
        }
        ShownTabsChanged?.Invoke();
    }

    void FollowTab()
    {
        if (_ws.SelectedTab?.Item is TreeItem used) _lastItem[used.Collection.Id] = used.Id;
        if (!(FollowActiveTab || ScopeTabs) || _ws.SelectedTab?.Item is not TreeItem item || _ws.FindItem(item.Id) != item) return;
        if (!ShowAll && item.Collection is var c && c.Id != ActiveCollection?.Item.Id) SelectCollection(c);
        if (_ws.FindNode(item) is not { } node) return;
        // Folders the user collapsed stay collapsed: the row is selected when they open again.
        foreach (var r in Rows) if (r.Node != node) r.IsSelected = false;
        if (_followed is not null && _followed != node) _followed.IsSelected = false; // may be out of sight
        _followed = node;
        node.IsSelected = true;
        if (_rowsPending) _showFollowed = true; // its row comes with the rebuild
        else FollowedTab?.Invoke(node);
    }

    [RelayCommand] void OpenActiveCollection() { if (!ShowAll) ActiveCollection?.OpenCommand.Execute(null); }

    // ---- Collection picker (its search box and list) ----

    [ObservableProperty] public partial string CollectionQuery { get; set; } = "";
    partial void OnCollectionQueryChanged(string value) => RefreshCollectionChoices();

    [ObservableProperty] public partial IReadOnlyList<SidebarCollection> CollectionChoices { get; private set; } = [];

    /// <summary>Built when the picker opens and per keystroke: a few dozen collections, counted from the model.</summary>
    public void RefreshCollectionChoices()
    {
        var query = CollectionQuery.Trim();
        var active = ShowAll ? null : ActiveCollection?.Item;
        CollectionChoices = [.. _ws.Workspace.Collections
            .Select(c => (Collection: c, Score: FuzzyMatch.Score(query, c.Name)))
            .Where(x => x.Score >= 0)
            .OrderByDescending(x => x.Score)
            .Select(x => new SidebarCollection(x.Collection, CountRequests(x.Collection), x.Collection == active))];
    }

    // ---- Rows ----

    /// <summary>
    /// Expansion or the tree changed: rebuild the rows once the current batch of changes is done, and after the frame that change
    /// lays out (a tab switch, the chevrons of expand all) and any queued input, as a step of its own.
    /// </summary>
    public void RowsChanged()
    {
        if (_applying || _rowsPending) return;
        _rowsPending = true;
        Ui.Post(() =>
        {
            _rowsPending = false;
            _ = RebuildAsync(debounce: false);
        }, UiPriority.Background);
    }

    /// <summary>
    /// Lays out the rows: snapshot the tree in display order (UI thread, no allocation per node beyond one entry), match the search
    /// and filters on the pool, then one pass that sets depth/counts and hands the row list to <see cref="SidebarRows.Apply"/>.
    /// A list that grows adds its new slots in slices, one dispatcher job each (see <see cref="GrowSlice"/>).
    /// </summary>
    public async Task RebuildAsync(bool debounce)
    {
        _rebuild?.Cancel();
        var cts = _rebuild = new CancellationTokenSource();
        try
        {
            if (debounce) await Task.Delay(150, cts.Token);
            var t = Perf.Now;
            var query = _ws.SearchText.Trim();
            var entries = Snapshot(ShowAll || (SearchAll && (query.Length > 0 || IsFiltered)));
            var ui = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            (bool[] Visible, bool[] Expand)? match = null;
            if (query.Length > 0 || IsFiltered)
            {
                var nodes = entries.ConvertAll(e => new TreeFilter.Node(e.Node.Name, e.Parent, e.Node.Item as RequestItem, e.Node.IsDirty));
                var methods = MethodFilters.Where(f => f.IsChecked).Select(f => f.Label).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var kinds = KindFilters.Where(f => f.IsChecked).Select(f => f.Kind).ToHashSet();
                var unsaved = UnsavedOnly;
                Func<TreeFilter.Node, bool>? keep = methods.Count + kinds.Count == 0 && !unsaved ? null : n =>
                    n.Request is { } r && (methods.Count == 0 || methods.Contains(r.Method)) && (kinds.Count == 0 || kinds.Contains(r.Kind)) && (!unsaved || n.IsDirty);
                match = await Task.Run(() => TreeFilter.Compute(nodes, query, keep), cts.Token);
            }
            var applyStart = Perf.Now;
            var rows = Apply(entries, match);
            ui += Stopwatch.GetElapsedTime(applyStart).TotalMilliseconds;
            Perf.Log("sidebar rows (UI thread)", ui);
            for (var added = GrowSlice; Rows.Count < rows.Count; added += GrowSlice)
            {
                await Ui.YieldAsync(); // the last slice's layout (and queued input) runs first
                cts.Token.ThrowIfCancellationRequested();
                Rows.Apply(rows, added < SlicedGrowth ? GrowSlice : int.MaxValue);
            }
            if (debounce || query.Length > 0) _ = Perf.Rendered("search filter → rendered", t);
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(IsCollectionEmpty));
            OnPropertyChanged(nameof(ActiveCollection));
            OnPropertyChanged(nameof(ActiveCount));
            if (_showFollowed && _followed is { IsSelected: true } followed) FollowedTab?.Invoke(followed);
            _showFollowed = false;
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>No rows although the workspace has collections: the search or filters hide everything.</summary>
    public bool IsEmpty => Rows.Count == 0 && _ws.Roots.Count > 0 && Filtering;

    /// <summary>The active collection has no folders or requests (and nothing is filtering).</summary>
    public bool IsCollectionEmpty => Rows.Count == 0 && _ws.Roots.Count > 0 && !Filtering;

    readonly record struct Entry(TreeNodeViewModel Node, int Parent, int Depth);

    /// <summary>
    /// Each slot the list grows by inside the viewport needs a row container, which the list panel attaches and styles (a few ms
    /// each, a new one or one from its recycle pool alike): a collapsed tree expanding, or a short collection switching to a long
    /// one, would do a whole viewport of them in one layout. So the first <see cref="SlicedGrowth"/> new slots are added
    /// <see cref="GrowSlice"/> per dispatcher job, each laid out before the next; the rest at once, since slots beyond the
    /// viewport get no container.
    /// </summary>
    // NOTE: assumes at most SlicedGrowth rows fit the viewport; a taller list builds the rest of its first screen in one layout.
    const int GrowSlice = 4, SlicedGrowth = 120;

    /// <summary>
    /// <paramref name="all"/>: every collection with its root row; else the active collection's contents with its top level at
    /// depth 0 (the collection itself is the picker above the list).
    /// </summary>
    List<Entry> Snapshot(bool all)
    {
        var list = new List<Entry>(_ws.Roots.Count * 64);
        void Walk(TreeNodeViewModel n, int parent, int depth)
        {
            var index = list.Count;
            list.Add(new(n, parent, depth));
            foreach (var c in Sorted(n.Children)) Walk(c, index, depth + 1);
        }
        if (all) foreach (var r in Sorted(_ws.Roots)) Walk(r, -1, 0);
        else if (ActiveCollection is { } root) foreach (var c in Sorted(root.Children)) Walk(c, -1, 0);
        return list;
    }

    /// <summary>Display order. Manual = saved order (folders, then requests); sorting never changes the files.</summary>
    IEnumerable<TreeNodeViewModel> Sorted(IList<TreeNodeViewModel> nodes) => Sort switch
    {
        SidebarSort.Name => nodes.OrderBy(n => !n.IsFolder).ThenBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase),
        SidebarSort.Method => nodes.OrderBy(n => !n.IsFolder).ThenBy(n => MethodOrder(n.Badge)).ThenBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase),
        _ => nodes,
    };

    static int MethodOrder(string badge) => Array.IndexOf(BadgeOrder, badge) is var i and >= 0 ? i : BadgeOrder.Length;
    static readonly string[] BadgeOrder = ["GET", "POST", "PUT", "PATCH", "DEL", "HEAD", "OPTIONS", "GQL", "WS", "gRPC"];

    /// <summary>Sets depths, counts and search expansion and re-points the slots, growing by one slice; returns every row.</summary>
    List<TreeNodeViewModel> Apply(List<Entry> entries, (bool[] Visible, bool[] Expand)? match)
    {
        _applying = true;
        try
        {
            var counts = new int[entries.Count];
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                if (entries[i].Node.IsRequest) counts[i]++;
                if (entries[i].Parent >= 0) counts[entries[i].Parent] += counts[i];
            }
            var rows = new List<TreeNodeViewModel>();
            var skipBelow = int.MaxValue; // depth of a collapsed folder whose subtree is being skipped
            for (var i = 0; i < entries.Count; i++)
            {
                var (node, _, depth) = entries[i];
                if (depth > skipBelow) continue;
                skipBelow = int.MaxValue;
                if (match is { } m && !m.Visible[i]) continue;
                node.Depth = depth;
                if (node.IsFolder)
                {
                    node.ItemCount = counts[i];
                    if (match is { } e && e.Expand[i]) node.IsExpanded = true;
                    if (!node.IsExpanded) skipBelow = depth;
                }
                rows.Add(node);
            }
            Rows.Apply(rows, GrowSlice);
            return rows;
        }
        finally { _applying = false; }
    }

    /// <summary>Expands or collapses <paramref name="node"/> and everything under it (null: the whole tree).</summary>
    public void SetExpanded(TreeNodeViewModel? node, bool expanded)
    {
        foreach (var n in node?.SelfAndDescendants() ?? _ws.Roots.SelectMany(r => r.SelfAndDescendants()))
            if (n.IsFolder) n.IsExpanded = expanded;
    }

    [RelayCommand] void ExpandAll() => SetExpanded(null, true);
    [RelayCommand] void CollapseAll() => SetExpanded(null, false);

    /// <summary>Expands the item's ancestors, selects it and asks the view to scroll to it; clears search and filters that hide it.</summary>
    public async Task RevealAsync(TreeItem item)
    {
        if (_ws.FindNode(item) is not { } node) return;
        if (!ShowAll)
        {
            if (item.Collection.Id != ActiveCollection?.Item.Id) SelectCollection(item.Collection);
            if (item.Parent is null) // the collection itself is the picker, not a row
            {
                await RebuildAsync(debounce: false);
                return;
            }
        }
        if (item.Parent is { } p)
            foreach (var i in p.Chain()) if (_ws.FindNode(i) is { } n) n.IsExpanded = true;
        foreach (var r in Rows) if (r.Node != node) r.IsSelected = false;
        node.IsSelected = true;
        await RebuildAsync(debounce: false);
        if (Rows.IndexOf(node) < 0)
        {
            ClearFilters();
            _ws.SearchText = "";
            await RebuildAsync(debounce: false);
        }
        RevealRequested?.Invoke(node);
    }

    [RelayCommand]
    async Task RevealActive()
    {
        if (_ws.SelectedTab?.Item is TreeItem item) await RevealAsync(item);
    }

    public void Receive(WorkspaceChanged m)
    {
        if (m.Workspace != _ws) return;
        switch (m.Item)
        {
            case EnvironmentModel: RefreshEnvironments(); break;
            case MonitorModel: RefreshMonitors(); break;
            case null:
                RefreshHistory(null);
                RefreshEnvironments();
                RefreshMonitors();
                RowsChanged();
                if (ScopeTabs) TabScopeChanged();
                break;
            default:
                if (m.Item is RequestItem request && m.Kind != ChangeKind.Created) RefreshHistory(request.Id);
                RowsChanged();
                if (m.Item is Folder { Parent: null }) EnvironmentScopeChanged(); // the selected collection may be another one now
                if (_ws.SelectedTab is { } tab && !InTabScope(tab)) FollowTab(); // its item moved to another collection
                if (ScopeTabs) TabScopeChanged();
                break;
        }
    }

    // ---- New / clipboard ----

    /// <summary>Folder for "New request/folder" and paste: the selected row's folder, else the active collection, else the first.</summary>
    Folder? TargetFolder() => Selected?.TargetFolder ?? ActiveFolder ?? _ws.Workspace.Collections.FirstOrDefault();

    /// <summary>The target folder, or a new collection when there is none.</summary>
    async Task<Folder?> TargetOrNewAsync() => TargetFolder() ?? await _ws.NewCollectionAsync();

    [RelayCommand(AllowConcurrentExecutions = true)] // creates queue behind each other (WorkspaceViewModel.CreateAsync)
    async Task NewRequest(RequestKind kind)
    {
        if (await TargetOrNewAsync() is { } folder) await _ws.NewRequestAsync(folder, kind);
    }

    [RelayCommand(AllowConcurrentExecutions = true)] // creates queue behind each other (WorkspaceViewModel.CreateAsync)
    async Task NewFolder()
    {
        if (await TargetOrNewAsync() is { } folder) await _ws.NewFolderAsync(folder);
    }

    [RelayCommand] void NewCollection() => _ws.NewCollection();
    [RelayCommand] Task Import() => _ws.ImportAsync();

    public void Copy(TreeNodeViewModel node) => _clipboard = node.Item;

    /// <summary>Pastes a copy of the last copied item into <paramref name="target"/>'s folder (any collection).</summary>
    public void Paste(TreeNodeViewModel? target)
    {
        if (_clipboard is null || _ws.FindItem(_clipboard.Id) is not { } source || (target?.TargetFolder ?? TargetFolder()) is not { } folder) return;
        _ws.PasteCopy(source, folder);
    }

    // ---- Unsaved dots ----

    void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (TabViewModel t in e.OldItems ?? Array.Empty<TabViewModel>())
        {
            t.PropertyChanged -= OnTabPropertyChanged;
            SetDirty(t, false);
        }
        foreach (TabViewModel t in e.NewItems ?? Array.Empty<TabViewModel>())
        {
            t.PropertyChanged += OnTabPropertyChanged;
            SetDirty(t, t.IsDirty);
        }
    }

    void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var tab = (TabViewModel)sender!;
        if (e.PropertyName == nameof(TabViewModel.IsDirty)) SetDirty(tab, tab.IsDirty);
        else if (e.PropertyName == nameof(RequestTabViewModel.Response) && tab is RequestTabViewModel { Response: { } response } r)
            AddHistory(new(r.ItemModel, r.ItemModel.Id, r.ItemModel.Name, TreeNodeViewModel.BadgeFor(r.ItemModel), DateTimeOffset.Now,
                response.Data?.StatusCode ?? 0, response.Error));
    }

    void SetDirty(TabViewModel tab, bool dirty)
    {
        if (tab.Item is not TreeItem item || _ws.FindNode(item) is not { } node || node.IsDirty == dirty) return;
        node.IsDirty = dirty;
        if (UnsavedOnly) RowsChanged();
    }

    // ---- History: requests sent from this window, newest first, seeded from the saved response history ----

    static int MaxHistory => AppSettings.Current?.Preferences.SidebarHistoryLimit ?? 50;

    void AddHistory(SidebarHistoryEntry entry)
    {
        History.Insert(0, entry);
        TrimHistory();
    }

    /// <summary>Drops the oldest entries past <see cref="Preferences.SidebarHistoryLimit"/>.</summary>
    internal void TrimHistory()
    {
        while (History.Count > MaxHistory) History.RemoveAt(History.Count - 1);
    }

    /// <summary>A request was renamed, edited or deleted (null: any may have been): its entries follow, a deleted one's go.</summary>
    void RefreshHistory(Guid? id)
    {
        for (var i = History.Count - 1; i >= 0; i--)
        {
            var entry = History[i];
            if (id is not null && entry.Id != id) continue;
            if (_ws.FindItem(entry.Id) is RequestItem r) History[i] = entry with { Request = r, Name = r.Name, Badge = TreeNodeViewModel.BadgeFor(r) };
            else History.RemoveAt(i);
        }
    }

    /// <summary>Earlier sends from .postfree/responses/&lt;request id&gt;/&lt;utc ticks&gt;.json: file names only, no bodies read.</summary>
    async Task SeedHistoryAsync()
    {
        var dir = Path.Combine(_ws.Workspace.Root, WorkspaceStore.LocalDir, "responses");
        var sends = await Task.Run(() =>
        {
            try
            {
                return !Directory.Exists(dir) ? [] : Directory.EnumerateDirectories(dir)
                    .SelectMany(d => Guid.TryParse(Path.GetFileName(d), out var id)
                        ? Directory.EnumerateFiles(d, "*.json").Select(f => (Id: id, Ticks: long.TryParse(Path.GetFileNameWithoutExtension(f), out var t) ? t : 0))
                        : [])
                    .OrderByDescending(s => s.Ticks).Take(MaxHistory).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        });
        foreach (var (id, ticks) in sends)
        {
            if (History.Count >= MaxHistory || _ws.FindItem(id) is not RequestItem r || ticks <= 0) continue;
            History.Add(new(r, id, r.Name, TreeNodeViewModel.BadgeFor(r), new DateTimeOffset(ticks, TimeSpan.Zero).ToLocalTime(), null, null));
        }
    }

    [RelayCommand]
    void OpenHistory(SidebarHistoryEntry? entry)
    {
        if (entry is not null && _ws.FindItem(entry.Id) is { } item) _ws.Open(item);
    }

    [RelayCommand] void ClearHistory() => History.Clear();

    // ---- Environments ----

    /// <summary>
    /// App-wide: the section and the Variables tab list the environments of every collection. Off (the default), only those that apply
    /// to the selected collection (its own and the shared ones).
    /// </summary>
    public bool ShowAllEnvironments
    {
        get => AppSettings.Current?.ShowAllEnvironments ?? false;
        set
        {
            if (AppSettings.Current is not { } settings || settings.ShowAllEnvironments == value) return;
            settings.ShowAllEnvironments = value;
            settings.Save();
            OnPropertyChanged();
            EnvironmentScopeChanged();
        }
    }

    /// <summary>The collection the section and the Variables tab are scoped to; null when they list everything (show all, or all collections shown).</summary>
    internal Folder? EnvironmentFilter => ShowAllEnvironments ? null : ActiveFolder;

    /// <summary>Lists the scope's environments; the Variables tab follows the notification.</summary>
    void EnvironmentScopeChanged()
    {
        RefreshEnvironments();
        OnPropertyChanged(nameof(EnvironmentFilter));
    }

    /// <summary>Collapsed environment folders, by path (folders start open).</summary>
    readonly HashSet<string> _collapsedEnvFolders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Rebuilds the environment rows: at each level its folders, then its environments by name. Only the active markers change when the
    /// same rows would come out (switching environments doesn't rebuild the list).
    /// </summary>
    internal void RefreshEnvironments()
    {
        var active = _ws.ActiveEnvironment?.Id;
        List<EnvironmentModel> shown = EnvironmentFilter is { } scope ? [.. _ws.Workspace.Environments.Where(e => e.AppliesTo(scope))] : [.. _ws.Workspace.Environments];
        List<(string Key, int Depth, string? Folder, EnvironmentModel? Env, int Count)> target = [];
        // Pinned ones first, at the top level (they stay in their folders too).
        foreach (var e in shown.Where(e => _ws.Pins.IsPinned(Pins.Environment(e.Id))).OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
            target.Add(("P:" + e.Id + ":" + e.Name + ":" + e.CollectionId, 0, null, e, -1));
        void Level(List<EnvironmentModel> envs, string prefix, int depth)
        {
            string Rest(EnvironmentModel e) => e.Folder.Length <= prefix.Length ? "" : prefix.Length == 0 ? e.Folder : e.Folder[(prefix.Length + 1)..];
            foreach (var sub in envs.Where(e => Rest(e).Length > 0).GroupBy(e => Rest(e).Split('/')[0], StringComparer.OrdinalIgnoreCase)
                         .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
            {
                var path = prefix.Length == 0 ? sub.Key : prefix + "/" + sub.Key;
                var inside = sub.ToList();
                target.Add(("F:" + path, depth, path, null, inside.Count));
                if (!_collapsedEnvFolders.Contains(path)) Level(inside, path, depth + 1);
            }
            foreach (var e in envs.Where(e => Rest(e).Length == 0).OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
                target.Add(("E:" + e.Id + ":" + e.Name + ":" + e.CollectionId, depth, null, e, 0));
        }
        Level(shown, "", 0);
        EnvironmentsHint = shown.Count > 0 ? "" : _ws.Workspace.Environments.Count == 0 ? "No environments yet." : $"None for {EnvironmentFilter?.Name}.";
        if (Environments.Count == target.Count && Environments.Select(r => r.Key).SequenceEqual(target.Select(t => t.Key))
            && Environments.OfType<SidebarEnvironmentFolder>().All(f => target.Any(t => t.Key == f.Key && t.Count == f.Count)))
        {
            foreach (var e in Environments.OfType<SidebarEnvironment>()) e.Refresh(e.Model.Id == active);
            return;
        }
        Environments.ReplaceAll(target.Select(t => t.Env is { } env
                ? new SidebarEnvironment(env, _ws) { IsActive = env.Id == active, Depth = t.Depth, IsPinnedCopy = t.Count < 0, IsPinned = _ws.Pins.IsPinned(Pins.Environment(env.Id)) }
                : (SidebarEnvironmentRow)new SidebarEnvironmentFolder(t.Folder!, this, _ws) { Depth = t.Depth, Count = t.Count, IsExpanded = !_collapsedEnvFolders.Contains(t.Folder!) }).ToList());
    }

    /// <summary>In place of an empty list: why it's empty; "" when it isn't.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEnvironmentsHint))]
    public partial string EnvironmentsHint { get; private set; } = "";
    public bool HasEnvironmentsHint => EnvironmentsHint.Length > 0;

    /// <summary>The environments selected in the section (several with Ctrl or Shift); the view keeps it current.</summary>
    public IReadOnlyList<SidebarEnvironment> EnvironmentSelection { get; set; } = [];

    /// <summary>What a move of <paramref name="env"/> applies to: the selection when the row is part of it, else the row.</summary>
    public IReadOnlyList<EnvironmentModel> EnvironmentBatch(SidebarEnvironment env) =>
        EnvironmentSelection.Count > 1 && EnvironmentSelection.Contains(env) ? [.. EnvironmentSelection.Select(e => e.Model).Distinct()] : [env.Model];

    /// <summary>The folder a drop on <paramref name="target"/> means: a folder row, an environment's folder, or the top ("").</summary>
    public static string DropFolder(SidebarEnvironmentRow? target) => target switch
    {
        SidebarEnvironmentFolder f => f.Path,
        SidebarEnvironment e => e.Model.Folder,
        _ => "",
    };

    /// <summary>Whether dropping <paramref name="envs"/> on <paramref name="target"/> moves any of them.</summary>
    public static bool CanDropEnvironments(IReadOnlyList<EnvironmentModel> envs, SidebarEnvironmentRow? target)
    {
        var folder = DropFolder(target);
        return envs.Any(e => !string.Equals(e.Folder, folder, StringComparison.OrdinalIgnoreCase));
    }

    public Task DropEnvironments(IReadOnlyList<EnvironmentModel> envs, SidebarEnvironmentRow? target) => _ws.MoveEnvironmentsAsync(envs, DropFolder(target));

    /// <summary>Opens or closes an environment folder row.</summary>
    internal void ToggleEnvironmentFolder(string path)
    {
        if (!_collapsedEnvFolders.Remove(path)) _collapsedEnvFolders.Add(path);
        RefreshEnvironments();
    }

    [RelayCommand] void NewEnvironment() => _ws.NewEnvironment();
    [RelayCommand] void ManageEnvironments() => _ws.OpenEnvironments();

    // ---- Monitors ----

    internal void RefreshMonitors()
    {
        if (_scheduler is null && MonitorScheduler.For(_ws) is { } s)
        {
            _scheduler = s;
            s.RunCompleted += (_, _) => RefreshMonitors();
            s.RunsLoaded += RefreshMonitors;
        }
        Monitors.Clear();
        foreach (var m in _ws.Workspace.Monitors.OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase))
            Monitors.Add(SidebarMonitor.From(m, _scheduler?.LastRun(m.Id)));
    }

    [RelayCommand]
    void OpenMonitor(SidebarMonitor? monitor) =>
        MonitorsViewModel.Open(_ws, monitor is null ? null : _ws.FindItem(monitor.Model.CollectionId) as Folder);
}

/// <summary>A collection in the sidebar's picker.</summary>
public sealed record SidebarCollection(Folder Model, int Count, bool IsActive)
{
    public string Name => Model.Name;
    public string CountText => SidebarViewModel.RequestsText(Count);
    public override string ToString() => Name; // the row's accessible name
}

/// <summary>One checkable entry of the Filter menu.</summary>
public sealed partial class SidebarFilter(string label, RequestKind kind = default) : ObservableObject
{
    public string Label { get; } = label;
    public RequestKind Kind { get; } = kind;
    [ObservableProperty] public partial bool IsChecked { get; set; }
}

public sealed record SidebarHistoryEntry(RequestItem Request, Guid Id, string Name, string Badge, DateTimeOffset At, int? Status, string? Error)
{
    public string Time => At.ToString(At.Date == DateTime.Today ? "t" : "g");
    public string StatusText => Status is > 0 ? Status.Value.ToString() : Error is not null ? "Error" : "";
    public string ToolTip => $"{Name}\n{Request.Url}\n{At:g}{(Error is null ? "" : "\n" + Error)}";
    public override string ToString() => $"{Badge} {Name}"; // the row's accessible name
}

/// <param name="State">"passed", "failed", "never" or "off": the status dot.</param>
public sealed record SidebarMonitor(MonitorModel Model, string State, string Detail)
{
    public string Name => Model.Name;
    public override string ToString() => Name; // the row's accessible name

    public static SidebarMonitor From(MonitorModel m, MonitorRunDto? last) =>
        new(m,
            !m.Enabled ? "off" : last is null ? "never" : last.FailedTests > 0 || last.Errors > 0 ? "failed" : "passed",
            last is null ? $"every {m.IntervalMinutes} min · never run" : $"every {m.IntervalMinutes} min · {last.PassedTests}/{last.TotalTests} passed {last.StartedAt.ToLocalTime():g}");
}

/// <summary>A row of the Environments section: an environment or a folder of them, indented by its depth.</summary>
public abstract class SidebarEnvironmentRow : ObservableObject
{
    public int Depth { get; init; }
    public double Indent => Depth * 14;
    /// <summary>Identity across rebuilds.</summary>
    internal abstract string Key { get; }
}

/// <summary>A folder of environments (a subdirectory of environments/): open / close, new environment in it, rename, ungroup.</summary>
public sealed partial class SidebarEnvironmentFolder(string path, SidebarViewModel sidebar, WorkspaceViewModel ws) : SidebarEnvironmentRow
{
    /// <summary>"staging/eu".</summary>
    public string Path { get; } = path;
    public string Name => Path[(Path.LastIndexOf('/') + 1)..];
    public override string ToString() => Name;
    internal override string Key => "F:" + Path;
    /// <summary>Environments in it, its subfolders' too.</summary>
    public int Count { get; init; }
    public bool IsExpanded { get; init; }

    [RelayCommand] void Toggle() => sidebar.ToggleEnvironmentFolder(Path);
    [RelayCommand] void NewEnvironment() => ws.NewEnvironment(Path);
    [RelayCommand] Task Rename() => ws.RenameEnvironmentFolderAsync(Path);
    [RelayCommand] Task Ungroup() => ws.UngroupEnvironmentFolderAsync(Path);
    [RelayCommand] Task EditVariables() => ws.EditEnvironmentFolderVariablesAsync(Path);
    /// <summary>"3 shared variables" on the row's tooltip, or just the path.</summary>
    public string Tip => ws.Workspace.EnvironmentFolders.FirstOrDefault(f => f.Folder.Equals(Path, StringComparison.OrdinalIgnoreCase)) is { Variables.Count: > 0 and var n }
        ? $"{Path}\n{n} shared variable{(n == 1 ? "" : "s")}" : Path;
}

/// <summary>An environment row: active marker, inline rename and its context-menu commands.</summary>
public sealed partial class SidebarEnvironment(EnvironmentModel model, WorkspaceViewModel ws) : SidebarEnvironmentRow
{
    public EnvironmentModel Model { get; } = model;
    public string Name => Model.Name;
    internal override string Key => (IsPinnedCopy ? "P:" : "E:") + Model.Id + ":" + Model.Name + ":" + Model.CollectionId;
    /// <summary>"Only for Shop" when it's locked to a collection, else null (no lock icon).</summary>
    public string? LockTip => ws.CollectionNameOf(Model) is { Length: > 0 } c ? $"Only for {c}" : null;

    /// <summary>Lock to collection ▸: All collections or one of them, the current choice marked.</summary>
    public IReadOnlyList<MoveTarget> LockTargets
    {
        get
        {
            string Mark(bool on, string label) => (on ? "✓ " : "") + label;
            return
            [
                new MoveTarget(Mark(Model.CollectionId is null, "All collections"), new RelayCommand(() => ws.LockEnvironment(Model, null))),
                .. ws.Workspace.Collections.Select(c => new MoveTarget(Mark(Model.CollectionId == c.Id, c.Name), new RelayCommand(() => ws.LockEnvironment(Model, c)))),
            ];
        }
    }
    /// <summary>The copy in the pinned group at the top (the environment shows in its folder too).</summary>
    public bool IsPinnedCopy { get; init; }
    public bool IsPinned { get; init; }
    public string PinHeader => IsPinned ? "Unpin" : "Pin to top";

    [RelayCommand] void TogglePin() => ws.Pins.Toggle(Pins.Environment(Model.Id));
    [RelayCommand] void Compare() => EnvironmentCompareViewModel.Open(ws, Model);

    /// <summary>
    /// Move to ▸: the top level and every folder the row (with the rest of the selection, when it is part of it) isn't all in already;
    /// then New folder… (a path typed in).
    /// </summary>
    public IReadOnlyList<MoveTarget> MoveTargets
    {
        get
        {
            var batch = ws.Sidebar.EnvironmentBatch(this);
            return
            [
                .. ws.EnvironmentFolders().Prepend("").Where(f => batch.Any(e => !string.Equals(f, e.Folder, StringComparison.OrdinalIgnoreCase)))
                    .Select(f => new MoveTarget(f.Length == 0 ? "Top level" : f.Replace("/", " / ", StringComparison.Ordinal), new AsyncRelayCommand(() => ws.MoveEnvironmentsAsync(batch, f)))),
                new MoveTarget("New folder…", new AsyncRelayCommand(() => ws.MoveEnvironmentsToNewFolderAsync(batch))),
            ];
        }
    }
    public override string ToString() => Name; // the row's accessible name
    [ObservableProperty] public partial bool IsActive { get; set; }

    /// <summary>How many variables it has.</summary>
    public int Count => Model.Variables.Count;

    /// <summary>The same row after a change: only the marker and the count can differ.</summary>
    internal void Refresh(bool active)
    {
        IsActive = active;
        OnPropertyChanged(nameof(Count));
    }
    [ObservableProperty] public partial bool IsEditing { get; set; }
    [ObservableProperty] public partial string EditName { get; set; } = "";

    [RelayCommand] void SetActive() => ws.SetActiveEnvironment(Model);
    [RelayCommand] void Deactivate() => ws.SetActiveEnvironment(null);
    [RelayCommand] void Edit() => ws.EditEnvironment(Model);
    [RelayCommand] void Duplicate() => ws.DuplicateEnvironment(Model);
    [RelayCommand] Task Delete() => ws.DeleteEnvironmentAsync(Model);

    [RelayCommand]
    void BeginRename()
    {
        EditName = Name;
        IsEditing = true;
    }

    [RelayCommand]
    void CommitRename()
    {
        if (!IsEditing) return;
        IsEditing = false;
        var name = EditName.Trim();
        if (name.Length > 0 && name != Model.Name) ws.RenameEnvironment(Model, name);
    }

    [RelayCommand] void CancelRename() => IsEditing = false;
}

/// <summary>
/// The tree's row list: long-lived slots, each showing one node. A new node list re-points the slots in place and adds or removes
/// slots only at the end (one range event each), so switching collection, expanding, filtering or revealing never removes a shown
/// row: Avalonia's VirtualizingStackPanel detaches (and later restyles) every container whose item is removed or reset, while a
/// slot that only changes its node just re-evaluates that row's bindings.
/// </summary>
public sealed class SidebarRows : ObservableCollection<SidebarRow>
{
    /// <summary>Shows <paramref name="target"/>, adding at most <paramref name="maxAdd"/> slots (apply again to add more).</summary>
    public void Apply(List<TreeNodeViewModel> target, int maxAdd = int.MaxValue)
    {
        var shared = Math.Min(Count, target.Count);
        // Point every slot at its node before any slot notifies: a selection change raised for one row writes back through the
        // ListBox into whichever row it deselects, which must already show its new node.
        List<SidebarRow>? changed = null;
        for (var i = 0; i < shared; i++)
            if (Items[i].Set(target[i])) (changed ??= []).Add(Items[i]);
        if (target.Count < Count)
        {
            var removed = new List<SidebarRow>(Count - target.Count);
            for (var i = target.Count; i < Count; i++) removed.Add(Items[i]);
            ((List<SidebarRow>)Items).RemoveRange(target.Count, removed.Count);
            foreach (var r in removed) r.Set(null);
            Notify(new(NotifyCollectionChangedAction.Remove, removed, target.Count));
        }
        if (changed is not null) foreach (var r in changed) r.Changed();
        if (target.Count > Count)
        {
            var start = Count;
            var end = start + Math.Min(target.Count - start, maxAdd);
            var added = new List<SidebarRow>(end - start);
            for (var i = start; i < end; i++) added.Add(new SidebarRow(target[i]));
            ((List<SidebarRow>)Items).AddRange(added);
            Notify(new(NotifyCollectionChangedAction.Add, added, start));
        }
    }

    void Notify(NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(e);
    }

    /// <summary>The index of the row showing <paramref name="node"/>, -1 if none.</summary>
    public int IndexOf(TreeNodeViewModel node)
    {
        for (var i = 0; i < Count; i++) if (Items[i].Node == node) return i;
        return -1;
    }
}

/// <summary>A slot of <see cref="SidebarRows"/>: the row's DataContext is <see cref="Node"/>; selection is the node's.</summary>
public sealed class SidebarRow : INotifyPropertyChanged
{
    TreeNodeViewModel? _node;

    public SidebarRow(TreeNodeViewModel node) => Set(node);

    public TreeNodeViewModel Node => _node!;

    public bool IsSelected
    {
        get => _node?.IsSelected ?? false;
        set { if (_node is not null) _node.IsSelected = value; }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Points the slot at <paramref name="node"/> without notifying (see <see cref="Changed"/>); true if it changed.</summary>
    internal bool Set(TreeNodeViewModel? node)
    {
        if (_node == node) return false;
        if (_node is not null) _node.PropertyChanged -= OnNodeChanged;
        _node = node;
        if (node is not null) node.PropertyChanged += OnNodeChanged;
        return true;
    }

    internal void Changed()
    {
        PropertyChanged?.Invoke(this, NodeArgs);
        PropertyChanged?.Invoke(this, SelectedArgs);
    }

    void OnNodeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TreeNodeViewModel.IsSelected)) PropertyChanged?.Invoke(this, SelectedArgs);
    }

    static readonly PropertyChangedEventArgs NodeArgs = new(nameof(Node)), SelectedArgs = new(nameof(IsSelected));

    public override string ToString() => _node?.ToString() ?? ""; // type-to-search and the row's accessible name
}

/// <summary>
/// Sidebar search and filters over a flattened tree (DFS order; each entry's parent index, -1 for roots).
/// </summary>
public static class TreeFilter
{
    public readonly record struct Node(string Name, int Parent, RequestItem? Request, bool IsDirty);

    /// <summary>
    /// A node matches the text if its name contains it or an ancestor matches (a matching folder brings its contents).
    /// It passes if it matches and, when <paramref name="keep"/> is set (method/kind/unsaved filters), is a request that keep accepts.
    /// Visible = passes or has a visible descendant; non-passing folders with a visible descendant get expanded.
    /// </summary>
    public static (bool[] Visible, bool[] Expand) Compute(IReadOnlyList<Node> nodes, string text, Func<Node, bool>? keep = null)
    {
        var n = nodes.Count;
        var matched = new bool[n];
        var passes = new bool[n];
        var descendant = new bool[n];
        var visible = new bool[n];
        var expand = new bool[n];
        for (var i = 0; i < n; i++)
        {
            var parent = nodes[i].Parent;
            matched[i] = text.Length == 0 || (parent >= 0 && matched[parent]) || nodes[i].Name.Contains(text, StringComparison.OrdinalIgnoreCase);
            passes[i] = matched[i] && (keep is null || keep(nodes[i]));
        }
        for (var i = n - 1; i >= 0; i--)
        {
            visible[i] = passes[i] || descendant[i];
            expand[i] = !passes[i] && descendant[i];
            if (visible[i] && nodes[i].Parent >= 0) descendant[nodes[i].Parent] = true;
        }
        return (visible, expand);
    }
}

/// <summary>Expanded state and height of a sidebar section, remembered in <see cref="AppSettings.SidebarSections"/>.</summary>
public sealed partial class SidebarSection : ObservableObject
{
    /// <summary>Resize-grip limits. A saved height outside them (a 0 left by an older build) falls back to the default, so an
    /// expanded section never shows as just its header.</summary>
    public const double MinHeight = 40, MaxHeight = 600;

    readonly string _key;
    readonly bool _loaded;

    public SidebarSection(string key, bool expanded, double height)
    {
        _key = key;
        var saved = AppSettings.Current?.SidebarSections.GetValueOrDefault(key);
        IsExpanded = saved?.Expanded ?? expanded;
        Height = saved?.Height is >= MinHeight and <= MaxHeight and var h ? h : height;
        _loaded = true;
    }

    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [ObservableProperty] public partial double Height { get; set; }

    /// <summary>A user toggle saves; loading the saved value in the constructor does not (it wrote settings.json on the UI
    /// thread during startup).</summary>
    partial void OnIsExpandedChanged(bool value)
    {
        if (_loaded) Save();
    }

    public void Save()
    {
        if (AppSettings.Current is not { } settings) return;
        settings.SidebarSections[_key] = new(IsExpanded, Height);
        settings.Save();
    }
}

/// <summary>The sidebar's sections; app-wide (not per workspace).</summary>
public static class SidebarLayout
{
    public static SidebarSection Collections { get; } = new("Collections", true, 0);
    public static SidebarSection Environments { get; } = new("Environments", true, 120);
    public static SidebarSection History { get; } = new("History", false, 160);
    public static SidebarSection Monitors { get; } = new("Monitors", false, 100);
}
