using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ssh;
using PostFree.Core.Text;

namespace PostFree.Desktop.ViewModels;

public enum HostNodeKind { Section, Group, Host }

/// <summary>Up / down: the last TCP check of the host's SSH (or RDP) port; ViaJump: reached through a jump host, not checked directly.</summary>
public enum ReachState { Unknown, Checking, Up, Down, ViaJump }

/// <summary>A coloured label on a row: the name and its palette brush key (ChartSeries1Brush … ChartSeries8Brush).</summary>
public sealed record LabelPill(string Name, string Brush);

/// <summary>A label or environment filter chip; several active chips of a kind show hosts with any of them.</summary>
public sealed partial class FilterChip(string name, bool isEnvironment, string brush) : ObservableObject
{
    public string Name { get; } = name;
    public bool IsEnvironment { get; } = isEnvironment;
    public string Brush { get; } = brush;
    [ObservableProperty] public partial bool IsActive { get; set; }
    [ObservableProperty] public partial int Count { get; set; }
}

/// <summary>A tunnel of a host's menu: start it, or stop it while it runs.</summary>
public sealed record HostTunnelRef(HostModel Host, HostTunnel Tunnel);

/// <summary>A registered action on a host (the menu's Open terminal, Files, Remote desktop).</summary>
public sealed record HostActionRef(HostAction Action, HostModel Host);

/// <summary>One row of the Hosts pane: a section (Favourites, Recent), a folder, or a host.</summary>
public sealed partial class HostNode(HostNodeKind kind, string name, string icon, HostNode? parent) : ObservableObject
{
    public HostNodeKind Kind { get; } = kind;
    public string Name { get; } = name;
    public string Icon { get; } = icon;
    public HostNode? Parent { get; } = parent;
    public int Depth { get; } = parent is null ? 0 : parent.Depth + 1;
    public double Indent => Depth * 14;
    public HostGroup? Group { get; init; }
    public HostModel? Host { get; init; }
    /// <summary>"favorites" or "recent" on a section and the hosts under it.</summary>
    public string? Section { get; init; }
    public string? Detail { get; init; }
    public IReadOnlyList<LabelPill> Labels { get; init; } = [];
    public LabelPill? Environment { get; init; }
    public List<HostNode> Children { get; } = [];
    [ObservableProperty] public partial bool IsExpanded { get; set; } = true;
    [ObservableProperty] public partial bool IsFavorite { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReachBrush), nameof(ReachText))]
    public partial ReachState Reach { get; set; }

    public bool CanExpand => Kind != HostNodeKind.Host;
    public bool IsHost => Kind == HostNodeKind.Host;
    public bool HasLabels => Labels.Count > 0;
    public bool IsEditable => Kind != HostNodeKind.Section;

    /// <summary>The reachability dot's brush key.</summary>
    public string ReachBrush => Reach switch
    {
        ReachState.Up => "SystemFillColorSuccessBrush",
        ReachState.Down => "SystemFillColorCriticalBrush",
        _ => "TextFillColorDisabledBrush",
    };

    public string ReachText => Reach switch
    {
        ReachState.Up => "Reachable (the port accepts connections)",
        ReachState.Down => "Unreachable (no answer on the port)",
        ReachState.Checking => "Checking…",
        ReachState.ViaJump => "Behind a jump host (not checked directly)",
        _ => "Not checked yet",
    };

    /// <summary>Stable across rebuilds: the section, then folders and hosts by id.</summary>
    public string Key => field ??= (Parent is null ? "" : Parent.Key + "/") + (Group?.Id.ToString() ?? Host?.Id.ToString() ?? Section ?? Name);
}

/// <summary>The pane: a flat, virtualized list of the visible rows (<see cref="Rows"/>), filters, chips, selection, reachability.</summary>
public sealed partial class HostsViewModel
{
    static readonly string[] SeriesBrushes = [.. Enumerable.Range(0, 9).Select(i => $"ChartSeries{i}Brush")];

    readonly HashSet<string> _collapsed = [];
    readonly Dictionary<Guid, List<HostNode>> _nodesByHost = [];
    readonly Dictionary<Guid, (ReachState State, DateTime At, string Endpoint)> _reach = [];
    readonly Dictionary<(string Name, bool IsEnvironment), LabelPill> _pills = [];
    List<HostNode> _sections = [], _folders = [];
    IReadOnlyList<HostNode> _selection = [];
    IReadOnlyList<HostNode>? _actingOn;
    CancellationTokenSource? _filterDelay, _probe;
    bool _rowsChanging, _statusQueued, _collapsedChanged;
    int _shown;

    public RowList<HostNode> Rows { get; } = [];
    public ObservableCollection<FilterChip> Chips { get; } = [];
    [ObservableProperty] public partial bool HasChips { get; private set; }
    [ObservableProperty] public partial HostNode? Selected { get; set; }
    [ObservableProperty] public partial string Filter { get; set; } = "";
    /// <summary>A filter, chip or <see cref="OnlyDown"/> hides hosts.</summary>
    [ObservableProperty] public partial bool IsFiltered { get; private set; }
    /// <summary>Show only the hosts whose last check found no answer.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDown))]
    public partial bool OnlyDown { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDown))]
    public partial int DownCount { get; private set; }
    /// <summary>"12 hosts · 10 up · 2 down", or "3 of 12 hosts" while filtered.</summary>
    [ObservableProperty] public partial string StatusText { get; private set; } = "";
    /// <summary>A filter is on and nothing matches it.</summary>
    [ObservableProperty] public partial bool NoMatches { get; private set; }

    public bool HasDown => DownCount > 0 || OnlyDown;

    /// <summary>The pane is on screen: edits and pulls check their new hosts right away (set by the view).</summary>
    public bool IsPaneShown { get; set; }

    /// <summary>The hosts table is on screen: as <see cref="IsPaneShown"/>, when the pane itself may be hidden.</summary>
    public bool IsTableShown { get; set; }

    /// <summary>A rebuild replaced selected rows and several were selected: the row indexes to select again (the view owns the list's selection).</summary>
    public event Action<IReadOnlyList<int>>? SelectionRestored;

    /// <summary>The rows selected in the list (the view keeps it up to date); the bulk actions work on these.</summary>
    public IReadOnlyList<HostNode> Selection
    {
        get => _actingOn ?? PaneSelection;
        set
        {
            if (_rowsChanging) return; // Flatten restores it
            _selection = value;
            RefreshCard();
        }
    }

    IReadOnlyList<HostNode> PaneSelection => _selection.Count > 0 ? _selection : Selected is { } s ? [s] : [];

    partial void OnSelectedChanged(HostNode? value)
    {
        if (!_rowsChanging) RefreshCard();
    }

    partial void OnOnlyDownChanged(bool value) => Flatten();

    /// <summary>The hosts of the selection, a folder's ones included, once each.</summary>
    public IReadOnlyList<HostModel> SelectedHosts() => HostsIn(Selection);

    static IReadOnlyList<HostModel> HostsIn(IReadOnlyList<HostNode> nodes) =>
        [.. nodes.SelectMany(n => n.Host is { } h ? [h] : n.Group is { } g ? AllIn(g) : []).DistinctBy(h => h.Id)];

    static string IconOf(HostModel h) => h.Os switch
    {
        HostOs.Windows or HostOs.MacOs => "Desktop",
        HostOs.Network => "Router",
        _ => !h.Protocols.Ssh ? "Desktop" : "Server",
    };

    /// <summary>The labels and environments of every host, as chips (active ones stay active).</summary>
    void RebuildChips()
    {
        var active = Chips.Where(c => c.IsActive).Select(c => (c.Name, c.IsEnvironment)).ToHashSet();
        var labels = Hosts.SelectMany(h => h.Labels).GroupBy(l => l, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);
        var envs = Hosts.Where(h => !string.IsNullOrWhiteSpace(h.Environment)).GroupBy(h => h.Environment!, StringComparer.OrdinalIgnoreCase).OrderBy(g => EnvOrder(g.Key));
        List<FilterChip> chips = [];
        foreach (var g in envs) chips.Add(new FilterChip(g.Key, true, EnvBrush(g.Key)) { Count = g.Count(), IsActive = active.Contains((g.Key, true)) });
        foreach (var g in labels) chips.Add(new FilterChip(g.Key, false, LabelBrush(g.Key)) { Count = g.Count(), IsActive = active.Contains((g.Key, false)) });
        // The same chips, which is nearly every time: new counts on the ones that show, no new controls in the filter bars.
        if (chips.Count == Chips.Count && chips.Zip(Chips).All(p => (p.First.Name, p.First.IsEnvironment, p.First.Brush) == (p.Second.Name, p.Second.IsEnvironment, p.Second.Brush)))
            foreach (var (fresh, shown) in chips.Zip(Chips)) shown.Count = fresh.Count;
        else
        {
            Chips.Clear();
            foreach (var chip in chips) Chips.Add(chip);
        }
        HasChips = Chips.Count > 0;
    }

    string LabelBrush(string label) => SeriesBrushes[Tree.ColorOf(label)];

    /// <summary>prod is critical, staging cautious, dev and test calm; others take a palette colour.</summary>
    static string EnvBrush(string env) => env.ToLowerInvariant() switch
    {
        "prod" or "production" or "live" => "SystemFillColorCriticalBrush",
        "staging" or "stage" or "uat" or "preprod" => "SystemFillColorCautionBrush",
        "dev" or "development" or "test" or "qa" or "local" => "SystemFillColorSuccessBrush",
        _ => SeriesBrushes[HostTree.DefaultColor(env)],
    };

    static int EnvOrder(string env) => EnvBrush(env) switch
    {
        "SystemFillColorCriticalBrush" => 0,
        "SystemFillColorCautionBrush" => 1,
        "SystemFillColorSuccessBrush" => 2,
        _ => 3,
    };

    /// <summary>One pill per label and environment name, shared by the rows.</summary>
    LabelPill Pill(string name, bool isEnvironment)
    {
        if (!_pills.TryGetValue((name, isEnvironment), out var pill))
            _pills[(name, isEnvironment)] = pill = new LabelPill(name, isEnvironment ? EnvBrush(name) : LabelBrush(name));
        return pill;
    }

    /// <summary>Rebuilds the nodes from the tree (it was read again), then the sections and the visible rows.</summary>
    void RebuildRows()
    {
        _nodesByHost.Clear();
        _sections = [];
        _folders = Children(Tree.Root, null);
        RebuildSections();
    }

    /// <summary>Favourites and Recent changed: only their nodes are new, so the folders' rows keep their containers.</summary>
    void RebuildSections()
    {
        foreach (var c in _sections.SelectMany(s => s.Children)) _nodesByHost.GetValueOrDefault(c.Host!.Id)?.Remove(c);
        _sections = [];
        if (Hosts.Count > 0)
        {
            var favorites = Hosts.Where(IsFavorite).ToList();
            if (favorites.Count > 0) _sections.Add(Section("favorites", "Favourites", "Star", favorites));
            var recent = Recent().ToList();
            if (recent.Count > 0) _sections.Add(Section("recent", "Recent", "History", recent));
        }
        Flatten();
    }

    HostNode Section(string id, string title, string icon, List<HostModel> hosts)
    {
        var node = new HostNode(HostNodeKind.Section, title, icon, null) { Section = id, Detail = hosts.Count.ToString(System.Globalization.CultureInfo.CurrentCulture) };
        foreach (var h in hosts) node.Children.Add(HostRow(h, node, id));
        node.IsExpanded = !_collapsed.Contains(node.Key);
        return node;
    }

    List<HostNode> Children(HostGroup group, HostNode? parent)
    {
        List<HostNode> list = new(group.Groups.Count + group.Hosts.Count);
        foreach (var g in group.Groups)
        {
            var node = new HostNode(HostNodeKind.Group, g.Name, "Folder", parent) { Group = g, Detail = AllIn(g).Count() is var n and > 0 ? n.ToString(System.Globalization.CultureInfo.CurrentCulture) : null };
            node.Children.AddRange(Children(g, node));
            node.IsExpanded = !_collapsed.Contains(node.Key);
            list.Add(node);
        }
        foreach (var h in group.Hosts) list.Add(HostRow(h, parent, null));
        return list;
    }

    HostNode HostRow(HostModel h, HostNode? parent, string? section)
    {
        var node = new HostNode(HostNodeKind.Host, h.Name, IconOf(h), parent)
        {
            Host = h, Section = section, Detail = h.Summary,
            Labels = h.Labels.Count == 0 ? [] : [.. h.Labels.Select(l => Pill(l, false))],
            Environment = string.IsNullOrWhiteSpace(h.Environment) ? null : Pill(h.Environment, true),
            IsFavorite = IsFavorite(h),
            Reach = ReachFor(h),
        };
        (_nodesByHost.TryGetValue(h.Id, out var nodes) ? nodes : _nodesByHost[h.Id] = []).Add(node);
        return node;
    }

    ReachState ReachFor(HostModel h) => h.JumpHosts.Count > 0 ? ReachState.ViaJump : _reach.TryGetValue(h.Id, out var r) ? r.State : ReachState.Unknown;

    bool Matches(HostModel h, string[] words, HashSet<string> labels, HashSet<string> envs, out int score)
    {
        score = 0;
        if (envs.Count > 0 && (h.Environment is null || !envs.Contains(h.Environment))) return false;
        if (labels.Count > 0 && !h.Labels.Any(labels.Contains)) return false;
        if (OnlyDown && ReachFor(h) != ReachState.Down) return false;
        foreach (var word in words)
        {
            var s = Score(h, word);
            if (s < 0) return false;
            score += s;
        }
        return true;
    }

    /// <summary>Fuzzy score of one search word against the host's name, address, user, labels, environment, folder and description (best of them).</summary>
    static int Score(HostModel h, string word)
    {
        var best = FuzzyMatch.Score(word, h.Name);
        best = Math.Max(best, FuzzyMatch.Score(word, h.Summary) - 10);
        foreach (var l in h.Labels) best = Math.Max(best, FuzzyMatch.Score(word, l) - 10);
        if (h.Environment is { } env) best = Math.Max(best, FuzzyMatch.Score(word, env) - 10);
        if (h.Group is { } g) best = Math.Max(best, FuzzyMatch.Score(word, g.Name) - 10);
        if (h.Description is { } d) best = Math.Max(best, d.Contains(word, StringComparison.OrdinalIgnoreCase) ? 0 : -1);
        return best;
    }

    /// <summary>Rows = expanded nodes depth-first; filtered: matching hosts (best first) with their folders, no sections. The selection survives.</summary>
    void Flatten()
    {
        var words = Filter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var labels = Chips.Where(c => c.IsActive && !c.IsEnvironment).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var envs = Chips.Where(c => c.IsActive && c.IsEnvironment).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        IsFiltered = words.Length > 0 || labels.Count > 0 || envs.Count > 0 || OnlyDown;
        List<HostNode> rows = new(Rows.Count);
        var matched = Matched is null ? null : new List<HostNode>(Hosts.Count);
        var shown = 0;
        void Add(HostNode n)
        {
            rows.Add(n);
            if (n.IsExpanded) foreach (var c in n.Children) Add(c);
        }
        bool AddMatching(List<HostNode> nodes)
        {
            var any = false;
            List<(HostNode Node, int Score)> hits = [];
            foreach (var n in nodes)
            {
                if (n.Kind == HostNodeKind.Host)
                {
                    if (Matches(n.Host!, words, labels, envs, out var score)) hits.Add((n, score));
                    continue;
                }
                var at = rows.Count;
                rows.Add(n);
                if (AddMatching(n.Children)) any = true;
                else rows.RemoveRange(at, rows.Count - at);
            }
            rows.AddRange((words.Length > 0 ? hits.OrderByDescending(h => h.Score) : hits.AsEnumerable()).Select(h => h.Node));
            foreach (var h in hits) matched?.Add(h.Node);
            shown += hits.Count;
            return any || hits.Count > 0;
        }
        if (IsFiltered) AddMatching(_folders);
        else
        {
            foreach (var r in _sections) Add(r);
            foreach (var r in _folders) Add(r);
            shown = Hosts.Count;
            if (matched is not null) AddHostNodes(_folders, matched);
        }
        _shown = shown;

        var paneSelection = PaneSelection;
        var selected = paneSelection.Count > 0 ? paneSelection.Select(n => n.Key).ToHashSet() : null;
        _rowsChanging = true;
        try { Rows.Update(rows); }
        finally { _rowsChanging = false; }
        if (selected is not null)
        {
            List<HostNode> kept = [];
            List<int> indexes = [];
            for (var i = 0; i < rows.Count; i++)
            {
                if (!selected.Contains(rows[i].Key)) continue;
                kept.Add(rows[i]);
                indexes.Add(i);
            }
            _selection = kept;
            _rowsChanging = true;
            try { Selected = kept.FirstOrDefault(); }
            finally { _rowsChanging = false; }
            if (kept.Count > 1) SelectionRestored?.Invoke(indexes);
        }
        RefreshCard();
        UpdateStatus();
        if (matched is not null) Matched?.Invoke(matched);
    }

    void UpdateStatus()
    {
        int up = 0, down = 0, checking = 0;
        foreach (var h in Hosts)
        {
            switch (ReachFor(h))
            {
                case ReachState.Up: up++; break;
                case ReachState.Down: down++; break;
                case ReachState.Checking: checking++; break;
            }
        }
        DownCount = down;
        NoMatches = IsFiltered && _shown == 0;
        var total = $"{Hosts.Count} host{(Hosts.Count == 1 ? "" : "s")}";
        StatusText = IsFiltered ? $"{_shown} of {total}"
            : checking > 0 ? $"{total} · checking {checking}…"
            : total + (up > 0 ? $" · {up} up" : "") + (down > 0 ? $" · {down} down" : "");
    }

    partial void OnFilterChanged(string value)
    {
        _filterDelay?.Cancel();
        var cts = _filterDelay = new CancellationTokenSource();
        _ = Task.Delay(value.Length == 0 ? 0 : 150, cts.Token).ContinueWith(t => { if (!t.IsCanceled) Ui.Post(Flatten); }, TaskScheduler.Default);
    }

    [RelayCommand]
    void ToggleChip(FilterChip? chip)
    {
        if (chip is null) return;
        chip.IsActive = !chip.IsActive;
        Flatten();
    }

    [RelayCommand]
    void ClearFilters()
    {
        foreach (var c in Chips) c.IsActive = false;
        if (OnlyDown) OnlyDown = false; // flattens
        if (Filter.Length > 0) Filter = "";
        else Flatten();
    }

    [RelayCommand]
    void Toggle(HostNode? node)
    {
        if (node is null || !node.CanExpand) return;
        node.IsExpanded = !node.IsExpanded;
        if (node.IsExpanded) _collapsed.Remove(node.Key);
        else _collapsed.Add(node.Key);
        KeepCollapsed();
        var at = Rows.IndexOf(node);
        if (at < 0 || IsFiltered) return; // filtered rows show every match, expanded or not
        var end = at + 1;
        while (end < Rows.Count && Rows[end].Depth > node.Depth) end++;
        Rows.RemoveRange(at + 1, end - at - 1);
        if (!node.IsExpanded) return;
        List<HostNode> shown = [];
        void Add(HostNode n)
        {
            shown.Add(n);
            if (n.IsExpanded) foreach (var c in n.Children) Add(c);
        }
        foreach (var c in node.Children) Add(c);
        Rows.InsertRange(at + 1, shown);
    }

    /// <summary>Collapses every folder and section, or expands them all when all are collapsed.</summary>
    [RelayCommand]
    void ToggleAllFolders()
    {
        List<HostNode> all = [];
        void Collect(HostNode n)
        {
            if (!n.CanExpand) return;
            all.Add(n);
            foreach (var c in n.Children) Collect(c);
        }
        foreach (var r in _sections.Concat(_folders)) Collect(r);
        var expand = !all.Any(n => n.IsExpanded);
        foreach (var n in all)
        {
            n.IsExpanded = expand;
            if (expand) _collapsed.Remove(n.Key);
            else _collapsed.Add(n.Key);
        }
        KeepCollapsed();
        Flatten();
    }

    /// <summary>In memory: opening a folder shouldn't write a file. <see cref="CloseAsync"/> saves it, and so does any save of the state before that.</summary>
    void KeepCollapsed()
    {
        if (_collapsed.Count == 0) Owner.State.Remove(PaneScope, CollapsedKey);
        else Owner.State.Set(PaneScope, CollapsedKey, string.Join('|', _collapsed));
        _collapsedChanged = true;
    }

    // ---- Reachability ----

    /// <summary>How long a reachability result is reused before the pane checks again.</summary>
    public static readonly TimeSpan ReachTtl = TimeSpan.FromMinutes(2);

    /// <summary>
    /// TCP-checks the hosts whose last result is older than <see cref="ReachTtl"/> or was for another address (all with
    /// <paramref name="force"/>): 16 at a time, 2 s each, on the pool; each result lands on its rows. The pane calls this when it is
    /// shown and after the tree changes, and Refresh forces it. A host whose address still holds an unresolved variable isn't checked.
    /// </summary>
    public void CheckReachability(bool force = false)
    {
        if (!IsLoaded) return;
        var now = DateTime.UtcNow;
        var vars = Variables();
        List<(Guid Id, string Host, int Port, string Endpoint)> todo = [];
        foreach (var h in Hosts)
        {
            if (h.JumpHosts.Count > 0 || !h.Protocols.Ssh && h.Protocols.Rdp is null) continue;
            var address = vars.Resolve(h.Address).Trim();
            var port = h.Protocols.Ssh ? h.SshPort : h.Protocols.Rdp!.Port ?? 3389;
            var endpoint = $"{address}:{port}";
            if (address.Length == 0 || address.Contains("{{", StringComparison.Ordinal)
                || !force && _reach.TryGetValue(h.Id, out var r) && r.Endpoint == endpoint && now - r.At < ReachTtl) continue;
            todo.Add((h.Id, address, port, endpoint));
            SetReach(h.Id, ReachState.Checking, endpoint, now);
        }
        if (todo.Count == 0) return;
        // Only a forced check replaces the one running (it covers all its hosts); a smaller one runs next to it, or hosts of the
        // running one would stay at Checking until the result expires.
        if (force || _probe is null)
        {
            _probe?.Cancel();
            _probe = new CancellationTokenSource();
        }
        var ct = _probe.Token;
        _ = Task.Run(async () =>
        {
            using var gate = new SemaphoreSlim(16);
            await Task.WhenAll(todo.Select(async t =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var up = await SshConnections.ProbeAsync(t.Host, t.Port, TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                    Ui.Post(() => { if (!ct.IsCancellationRequested) SetReach(t.Id, up ? ReachState.Up : ReachState.Down, t.Endpoint, DateTime.UtcNow); });
                }
                finally { gate.Release(); }
            })).ConfigureAwait(false);
        }, ct).ContinueWith(_ => { }, TaskScheduler.Default); // cancelled: a newer check replaced this one
    }

    void SetReach(Guid id, ReachState state, string endpoint, DateTime at)
    {
        _reach[id] = (state, at, endpoint);
        foreach (var n in _nodesByHost.GetValueOrDefault(id) ?? []) n.Reach = state;
        if (_statusQueued) return;
        _statusQueued = true; // once per batch of results
        Ui.Post(() =>
        {
            _statusQueued = false;
            if (OnlyDown) Flatten();
            else UpdateStatus();
            ReachChanged?.Invoke();
        });
    }

    // ---- The selection card ----

    /// <summary>What the selection is, under the list: one host (its facts and actions), or a folder or several rows (their hosts).</summary>
    [ObservableProperty] public partial string CardTitle { get; private set; } = "";
    [ObservableProperty] public partial string CardDetail { get; private set; } = "";
    [ObservableProperty] public partial bool HasCard { get; private set; }
    [ObservableProperty] public partial bool IsHostCard { get; private set; }
    [ObservableProperty] public partial bool IsBulkCard { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<HostActionRef> CardActions { get; private set; } = [];

    void RefreshCard()
    {
        var nodes = PaneSelection;
        var hosts = HostsIn(nodes);
        var host = hosts.Count == 1 && nodes.All(n => n.Host is not null) ? hosts[0] : null;
        var folder = nodes.Count == 1 ? nodes[0].Group : null;
        IsHostCard = host is not null;
        IsBulkCard = host is null && hosts.Count > 0;
        HasCard = host is not null || folder is not null || hosts.Count > 0;
        CardActions = host is null ? [] : [.. HostActions.For(host).Select(a => new HostActionRef(a, host))];
        CardTitle = host?.Name ?? folder?.Name ?? $"{nodes.Count} selected";
        CardDetail = host is not null ? Describe(host) : (hosts.Count == 0 ? "No hosts in this folder yet" : $"{hosts.Count} host{(hosts.Count == 1 ? "" : "s")}")
            + (folder?.Defaults is { IsEmpty: false } defaults ? $"\nNew hosts start with: {DescribeDefaults(defaults)}" : "");
    }

    string Describe(HostModel h)
    {
        List<string> facts = [h.Summary];
        if (h.JumpHosts.Count > 0) facts.Add("via " + string.Join(" → ", h.JumpHosts.Select(id => Tree.Find(id)?.Name ?? "a missing host")));
        if (Real(h.Group) is { } g) facts.Add("in " + g.DisplayPath);
        if (h.Os is { } os) facts.Add(os == HostOs.MacOs ? "macOS" : os.ToString());
        if (h.Protocols.Rdp is not null) facts.Add(h.Protocols.Ssh ? "SSH and remote desktop" : "remote desktop only");
        if (h.Tunnels.Count > 0) facts.Add($"{h.Tunnels.Count} tunnel{(h.Tunnels.Count == 1 ? "" : "s")}");
        var text = string.Join(" · ", facts);
        return h.Description is { } d ? $"{text}\n{d}" : text;
    }

    // ---- Commands (toolbar, context menu, keys) ----

    /// <summary>Double-click / Enter: a folder opens or closes; a host runs its first action (the shell, once there is one), else opens the editor.</summary>
    [RelayCommand]
    Task Activate(HostNode? node)
    {
        if (node is null) return Task.CompletedTask;
        if (node.CanExpand) { Toggle(node); return Task.CompletedTask; }
        return OpenHostAsync(node.Host!);
    }

    /// <summary>What a double-click (or quick open) does with a host: its first action (a terminal, remote desktop), else Edit.</summary>
    public Task OpenHostAsync(HostModel host) =>
        // A plugin's action is never what a double-click means: those stay in the menu.
        HostActions.For(host).FirstOrDefault(a => !a.Id.StartsWith(PluginService.ContributionPrefix, StringComparison.Ordinal)) is { } action ? RunActionAsync(action, host) : EditHostAsync(host, Real(host.Group));

    HostGroup? GroupOf(HostNode? node) => node switch
    {
        { Kind: HostNodeKind.Group } => node.Group,
        { Kind: HostNodeKind.Host, Section: null } => Real(node.Host!.Group),
        _ => null,
    };

    [RelayCommand] Task NewHost(HostNode? node) => EditHostAsync(null, GroupOf(node));

    [RelayCommand] Task NewGroup(HostNode? node) => NewGroupAsync(GroupOf(node));

    [RelayCommand] Task Edit(HostNode? node) => node?.Host is { } h ? EditHostAsync(h, Real(h.Group)) : node?.Kind == HostNodeKind.Group ? RenameAsync(node) : Task.CompletedTask;

    [RelayCommand] Task Duplicate(HostNode? node) => node?.Host is { } h ? DuplicateAsync(h) : Task.CompletedTask;

    [RelayCommand] Task Rename(HostNode? node) => node is { IsEditable: true } ? RenameAsync(node) : Task.CompletedTask;

    [RelayCommand] Task Delete(HostNode? node) => DeleteAsync(node is not null && !Selection.Contains(node) ? [node] : Selection);

    [RelayCommand]
    void ToggleFavorite(HostNode? node)
    {
        if (node?.Host is { } h) SetFavorite(h, !IsFavorite(h));
    }

    [RelayCommand] Task Test(HostNode? node) => node?.Host is { } h ? TestAsync(h) : Task.CompletedTask;

    [RelayCommand] Task CopyAddress(HostNode? node) => node?.Host is { } h ? Ui.CopyTextAsync(h.Address) : Task.CompletedTask;

    [RelayCommand] Task CopyName(HostNode? node) => node?.Host is { } h ? Ui.CopyTextAsync(h.Name) : Task.CompletedTask;

    /// <summary>"deploy@web1.example.com:2222", as rows show it.</summary>
    [RelayCommand] Task CopyLogin(HostNode? node) => node?.Host is { } h ? Ui.CopyTextAsync(h.Summary) : Task.CompletedTask;

    /// <summary>The selected hosts' addresses, one per line (for a shell loop, an inventory, a firewall rule).</summary>
    [RelayCommand] Task CopyAddresses() => SelectedHosts() is { Count: > 0 } hosts ? Ui.CopyTextAsync(string.Join('\n', hosts.Select(h => h.Address))) : Task.CompletedTask;

    /// <summary>The equivalent OpenSSH command line: <c>ssh -J bastion -p 2222 deploy@web1</c>.</summary>
    [RelayCommand]
    Task CopySshCommand(HostNode? node)
    {
        if (node?.Host is not { } h) return Task.CompletedTask;
        var jumps = string.Join(',', h.JumpHosts.Select(Tree.Find).OfType<HostModel>().Select(j => j.Summary));
        var parts = new List<string> { "ssh" };
        if (jumps.Length > 0) parts.AddRange(["-J", jumps]);
        if (h.Port is { } p && p != 22) parts.AddRange(["-p", p.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        if (h.Auth == SshAuthKind.PrivateKey && h.KeyPath is { } key) parts.AddRange(["-i", key.Contains(' ', StringComparison.Ordinal) ? $"\"{key}\"" : key]);
        parts.Add(string.IsNullOrEmpty(h.User) ? h.Address : $"{h.User}@{h.Address}");
        return Ui.CopyTextAsync(string.Join(' ', parts));
    }

    /// <summary>Forgets the trusted host key (the next connection asks again).</summary>
    [RelayCommand]
    void ForgetHostKey(HostNode? node)
    {
        if (node?.Host is not { } h) return;
        var address = Variables().Resolve(h.Address).Trim();
        _ = Task.Run(() => Connections.KnownHosts.Forget(address, h.SshPort));
    }

    [RelayCommand] void Refresh() => CheckReachability(force: true);

    [RelayCommand] Task ImportSshConfig() => ImportSshConfigAsync();

    [RelayCommand] Task ImportInfra() => ImportInfraAsync();

    [RelayCommand] Task RunAction(HostActionRef? r) => r is null ? Task.CompletedTask : RunActionAsync(r.Action, r.Host);

    [RelayCommand]
    Task ToggleTunnel(HostTunnelRef? r)
    {
        if (r is null) return Task.CompletedTask;
        if (Running(r.Host, r.Tunnel) is { } active)
        {
            StopTunnel(active);
            return Task.CompletedTask;
        }
        return StartTunnelAsync(r.Host, r.Tunnel);
    }

    [RelayCommand]
    void Stop(ActiveTunnel? active)
    {
        if (active is not null) StopTunnel(active);
    }
}
