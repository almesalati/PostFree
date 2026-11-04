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
    readonly HashSet<string> _collapsed = [];
    readonly Dictionary<Guid, List<HostNode>> _nodesByHost = [];
    readonly Dictionary<Guid, (ReachState State, DateTime At, string Endpoint)> _reach = [];
    List<HostNode> _roots = [];
    IReadOnlyList<HostNode> _selection = [];
    CancellationTokenSource? _filterDelay, _probe;

    public ObservableCollection<HostNode> Rows { get; } = [];
    public ObservableCollection<FilterChip> Chips { get; } = [];
    [ObservableProperty] public partial bool HasChips { get; private set; }
    [ObservableProperty] public partial HostNode? Selected { get; set; }
    [ObservableProperty] public partial string Filter { get; set; } = "";
    /// <summary>A filter or chip hides hosts.</summary>
    [ObservableProperty] public partial bool IsFiltered { get; private set; }

    /// <summary>The rows selected in the list (the view keeps it up to date); the bulk actions work on these.</summary>
    public IReadOnlyList<HostNode> Selection
    {
        get => _selection.Count > 0 ? _selection : Selected is { } s ? [s] : [];
        set => _selection = value;
    }

    /// <summary>The hosts of the selection, a folder's ones included, once each.</summary>
    public IReadOnlyList<HostModel> SelectedHosts() =>
        [.. Selection.SelectMany(n => n.Host is { } h ? [h] : n.Group is { } g ? AllIn(g) : []).DistinctBy(h => h.Id)];

    static string IconOf(HostModel h) => h.Os switch
    {
        HostOs.Windows or HostOs.MacOs => "Desktop",
        HostOs.Network => "Router",
        _ => "Server",
    };

    /// <summary>The labels and environments of every host, as chips (active ones stay active).</summary>
    void RebuildChips()
    {
        var active = Chips.Where(c => c.IsActive).Select(c => (c.Name, c.IsEnvironment)).ToHashSet();
        var labels = Hosts.SelectMany(h => h.Labels).GroupBy(l => l, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);
        var envs = Hosts.Where(h => !string.IsNullOrWhiteSpace(h.Environment)).GroupBy(h => h.Environment!, StringComparer.OrdinalIgnoreCase).OrderBy(g => EnvOrder(g.Key));
        Chips.Clear();
        foreach (var g in envs) Chips.Add(new FilterChip(g.Key, true, EnvBrush(g.Key)) { Count = g.Count(), IsActive = active.Contains((g.Key, true)) });
        foreach (var g in labels) Chips.Add(new FilterChip(g.Key, false, LabelBrush(g.Key)) { Count = g.Count(), IsActive = active.Contains((g.Key, false)) });
        HasChips = Chips.Count > 0;
    }

    string LabelBrush(string label) => $"ChartSeries{Tree.ColorOf(label)}Brush";

    /// <summary>prod is critical, staging cautious, dev and test calm; others take a palette colour.</summary>
    static string EnvBrush(string env) => env.ToLowerInvariant() switch
    {
        "prod" or "production" or "live" => "SystemFillColorCriticalBrush",
        "staging" or "stage" or "uat" or "preprod" => "SystemFillColorCautionBrush",
        "dev" or "development" or "test" or "qa" or "local" => "SystemFillColorSuccessBrush",
        _ => $"ChartSeries{HostTree.DefaultColor(env)}Brush",
    };

    static int EnvOrder(string env) => EnvBrush(env) switch
    {
        "SystemFillColorCriticalBrush" => 0,
        "SystemFillColorCautionBrush" => 1,
        "SystemFillColorSuccessBrush" => 2,
        _ => 3,
    };

    /// <summary>Rebuilds the nodes from the tree, the marks and the chips, then the visible rows.</summary>
    void RebuildRows()
    {
        RebuildChips();
        _nodesByHost.Clear();
        _roots = [];
        if (Hosts.Count > 0)
        {
            var favorites = Hosts.Where(IsFavorite).ToList();
            if (favorites.Count > 0) _roots.Add(Section("favorites", "Favourites", "Star", favorites));
            var recent = Recent().ToList();
            if (recent.Count > 0) _roots.Add(Section("recent", "Recent", "History", recent));
        }
        _roots.AddRange(Children(Tree.Root, null));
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
        List<HostNode> list = [];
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
            Labels = [.. h.Labels.Select(l => new LabelPill(l, LabelBrush(l)))],
            Environment = string.IsNullOrWhiteSpace(h.Environment) ? null : new LabelPill(h.Environment, EnvBrush(h.Environment)),
            IsFavorite = IsFavorite(h),
            Reach = h.JumpHosts.Count > 0 ? ReachState.ViaJump : _reach.TryGetValue(h.Id, out var r) ? r.State : ReachState.Unknown,
        };
        (_nodesByHost.TryGetValue(h.Id, out var nodes) ? nodes : _nodesByHost[h.Id] = []).Add(node);
        return node;
    }

    bool Matches(HostModel h, string filter, HashSet<string> labels, HashSet<string> envs)
    {
        if (envs.Count > 0 && (h.Environment is null || !envs.Contains(h.Environment))) return false;
        if (labels.Count > 0 && !h.Labels.Any(labels.Contains)) return false;
        return filter.Length == 0 || Score(h, filter) >= 0;
    }

    /// <summary>Fuzzy score of the filter against the host's name, address, user, labels and description (best of them).</summary>
    static int Score(HostModel h, string filter)
    {
        var best = FuzzyMatch.Score(filter, h.Name);
        best = Math.Max(best, FuzzyMatch.Score(filter, h.Summary) - 10);
        foreach (var l in h.Labels) best = Math.Max(best, FuzzyMatch.Score(filter, l) - 10);
        if (h.Description is { } d) best = Math.Max(best, d.Contains(filter, StringComparison.OrdinalIgnoreCase) ? 0 : -1);
        return best;
    }

    /// <summary>Rows = expanded nodes depth-first; filtered: matching hosts (best first) with their folders, no sections.</summary>
    void Flatten()
    {
        var filter = Filter.Trim();
        var labels = Chips.Where(c => c.IsActive && !c.IsEnvironment).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var envs = Chips.Where(c => c.IsActive && c.IsEnvironment).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        IsFiltered = filter.Length > 0 || labels.Count > 0 || envs.Count > 0;
        List<HostNode> rows = [];
        void Add(HostNode n)
        {
            rows.Add(n);
            if (n.IsExpanded) foreach (var c in n.Children) Add(c);
        }
        bool AddMatching(HostNode n)
        {
            if (n.Kind == HostNodeKind.Host)
            {
                if (!Matches(n.Host!, filter, labels, envs)) return false;
                rows.Add(n);
                return true;
            }
            var at = rows.Count;
            rows.Add(n);
            var any = false;
            var children = filter.Length == 0 ? n.Children : [.. n.Children.OrderByDescending(c => c.Host is { } h ? Score(h, filter) : int.MaxValue)];
            foreach (var c in children) any |= AddMatching(c);
            if (!any) rows.RemoveRange(at, rows.Count - at);
            return any;
        }
        foreach (var r in _roots)
        {
            if (!IsFiltered) Add(r);
            else if (r.Kind != HostNodeKind.Section) AddMatching(r);
        }
        var selected = Selected?.Key;
        Rows.Clear();
        foreach (var r in rows) Rows.Add(r);
        if (selected is not null) Selected = rows.FirstOrDefault(r => r.Key == selected);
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
        var at = Rows.IndexOf(node);
        if (at < 0 || IsFiltered) return; // filtered rows show every match, expanded or not
        while (at + 1 < Rows.Count && Rows[at + 1].Depth > node.Depth) Rows.RemoveAt(at + 1);
        if (!node.IsExpanded) return;
        var i = at + 1;
        void Insert(HostNode n)
        {
            Rows.Insert(i++, n);
            if (n.IsExpanded) foreach (var c in n.Children) Insert(c);
        }
        foreach (var c in node.Children) Insert(c);
    }

    // ---- Reachability ----

    /// <summary>How long a reachability result is reused before the pane checks again.</summary>
    public static readonly TimeSpan ReachTtl = TimeSpan.FromMinutes(2);

    /// <summary>
    /// TCP-checks the hosts whose last result is older than <see cref="ReachTtl"/> (all with <paramref name="force"/>): 16 at a time,
    /// 2 s each, on the pool; each result lands on its rows. The pane calls this when it is shown, and Refresh forces it.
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
            if (address.Length == 0 || !force && _reach.TryGetValue(h.Id, out var r) && r.Endpoint == endpoint && now - r.At < ReachTtl) continue;
            todo.Add((h.Id, address, port, endpoint));
            SetReach(h.Id, ReachState.Checking, endpoint, now);
        }
        if (todo.Count == 0) return;
        _probe?.Cancel();
        var cts = _probe = new CancellationTokenSource();
        var ct = cts.Token;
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
    }

    public ReachState ReachOf(HostModel h) => _nodesByHost.GetValueOrDefault(h.Id)?.FirstOrDefault()?.Reach ?? ReachState.Unknown;

    // ---- Commands (toolbar, context menu, keys) ----

    /// <summary>Double-click / Enter: a folder opens or closes; a host runs its first action (the shell, once there is one), else opens the editor.</summary>
    [RelayCommand]
    Task Activate(HostNode? node)
    {
        if (node is null) return Task.CompletedTask;
        if (node.CanExpand) { Toggle(node); return Task.CompletedTask; }
        var host = node.Host!;
        return HostActions.For(host).FirstOrDefault() is { } action ? RunActionAsync(action, host) : EditHostAsync(host, Real(host.Group));
    }

    HostGroup? GroupOf(HostNode? node) => node switch
    {
        { Kind: HostNodeKind.Group } => node.Group,
        { Kind: HostNodeKind.Host, Section: null } => Real(node.Host!.Group),
        _ => null,
    };

    [RelayCommand] Task NewHost(HostNode? node) => EditHostAsync(null, GroupOf(node));

    [RelayCommand] Task NewGroup(HostNode? node) => NewGroupAsync(node?.Kind == HostNodeKind.Group ? node.Group : null);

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

    // ---- Bulk edits (the selection) ----

    [RelayCommand]
    async Task AddLabel()
    {
        var hosts = SelectedHosts();
        if (hosts.Count == 0) return;
        if (await Ui.InputAsync("Add labels", $"Labels for {Count(hosts)} (comma-separated).", "web, nginx") is not { Length: > 0 } text) return;
        var labels = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        await UpdateHostsAsync(hosts, h => h.Labels = [.. h.Labels.Union(labels, StringComparer.OrdinalIgnoreCase)], $"Label {Count(hosts)}");
    }

    [RelayCommand]
    Task RemoveLabel(string? label)
    {
        var hosts = SelectedHosts().Where(h => h.Labels.Contains(label ?? "", StringComparer.OrdinalIgnoreCase)).ToList();
        return label is null ? Task.CompletedTask
            : UpdateHostsAsync(hosts, h => h.Labels.RemoveAll(l => string.Equals(l, label, StringComparison.OrdinalIgnoreCase)), $"Unlabel {Count(hosts)}");
    }

    /// <summary>Sets the environment of the selection; empty clears it, null asks for a name.</summary>
    [RelayCommand]
    async Task SetEnvironment(string? env)
    {
        var hosts = SelectedHosts();
        if (hosts.Count == 0) return;
        env ??= await Ui.InputAsync("Environment", $"Environment for {Count(hosts)}.", "prod, staging, dev");
        if (env is null) return;
        var value = string.IsNullOrWhiteSpace(env) ? null : env.Trim();
        await UpdateHostsAsync(hosts, h => h.Environment = value, $"Environment of {Count(hosts)}");
    }

    /// <summary>Moves the selected hosts and folders into <paramref name="target"/> (null: the top level).</summary>
    [RelayCommand]
    Task MoveTo(HostGroup? target) => MoveAsync(Selection, Real(target));

    /// <summary>Drag and drop: onto a folder (or a host in one) moves there; onto a section or empty space, to the top level.</summary>
    public Task DropOnto(IReadOnlyList<HostNode> dragged, HostNode? target) => MoveAsync(dragged, target switch
    {
        { Kind: HostNodeKind.Group } => target.Group,
        { Kind: HostNodeKind.Host, Section: null } => Real(target.Host!.Group),
        _ => null,
    });

    async Task MoveAsync(IReadOnlyList<HostNode> nodes, HostGroup? target)
    {
        var hosts = nodes.Where(n => n.Host is not null && Real(n.Host.Group)?.Id != target?.Id).Select(n => n.Host!).DistinctBy(h => h.Id).ToList();
        if (hosts.Count > 0) await UpdateHostsAsync(hosts, _ => { }, $"Move {Count(hosts)}", target, move: true);
        foreach (var g in nodes.Where(n => n.Group is not null).Select(n => n.Group!).Distinct()) await MoveGroupAsync(g, target);
    }

    static string Count(IReadOnlyCollection<HostModel> hosts) => hosts.Count == 1 ? hosts.First().Name : $"{hosts.Count} hosts";
}
