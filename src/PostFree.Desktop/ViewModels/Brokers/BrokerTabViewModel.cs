using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;

namespace PostFree.Desktop.ViewModels;

/// <summary>A line of the overview's health panel, with what its icon and link need.</summary>
public sealed record BrokerHealthLine(RabbitHealthItem Item)
{
    public bool IsOk => Item.Severity == RabbitSeverity.Ok;
    public bool IsWarning => Item.Severity == RabbitSeverity.Warning;
    public bool IsCritical => Item.Severity == RabbitSeverity.Critical;
    public bool HasLink => Item.Link != RabbitHealthLink.None;
    public string LinkText => Item.Link switch
    {
        RabbitHealthLink.Queues => "Show queues",
        RabbitHealthLink.Connections => "Show connections",
        RabbitHealthLink.Exchanges => "Show exchanges",
        _ => "Show",
    };
}

/// <summary>The pages of a broker tab, in tab order (the tab's <see cref="TabViewModel.SubTab"/>).</summary>
public enum BrokerPage { Overview, Connections, Channels, Exchanges, Queues, Topology, Admin, Definitions, Firehose, Shovels, Federation }

/// <summary>
/// A RabbitMQ broker, page by page as the management UI shows it: overview (totals, rate charts, node usage, listeners),
/// connections, channels, exchanges, queues and streams, a topology map of a virtual host's routing, admin, definitions, the
/// firehose tracer, and the shovel and federation pages when those plugins are on. Only the page on screen is read, at the tab's interval (5 s by default).
/// </summary>
public sealed partial class BrokerTabViewModel : BrokerTabBase
{
    public const string AllVhosts = "All virtual hosts";
    bool _pluginsRead;

    public BrokerTabViewModel(WorkspaceViewModel owner, BrokerModel? broker) : base(owner, broker, 5)
    {
        Title = broker?.Name ?? "Message broker";
        Vhost = broker?.Vhost ?? AllVhosts;
        if (broker?.Vhost is { Length: > 0 } start) VhostChoices = [AllVhosts, start]; // the picker shows it before the list is read
        Nodes = new(RabbitTables.Nodes, r => Open(BrokerObjectKind.Node, null, r.Key));
        Listeners = new(RabbitTables.Listeners);
        Contexts = new(RabbitTables.Contexts);
        Connections = Table(RabbitTables.Connections, r => Open(BrokerObjectKind.Connection, null, r.Key));
        Channels = Table(RabbitTables.Channels, r => Open(BrokerObjectKind.Channel, null, r.Key));
        Exchanges = Table(RabbitTables.Exchanges, r => Open(BrokerObjectKind.Exchange, r.KeyParts[0], r.KeyParts[1]));
        Queues = Table(RabbitTables.Queues, r => Open(BrokerObjectKind.Queue, r.KeyParts[0], r.KeyParts[1]));
        Shovels = Table(RabbitTables.Shovels);
        FederationLinks = Table(RabbitTables.FederationLinks);
        Upstreams = Table(RabbitTables.Upstreams);
        AdminSections = [.. AdminSpecs.Select(s => Table(s))];
        SelectedAdmin = AdminSections[0];
        AddActions();
    }

    BrokerTableViewModel Table(RabbitTableSpec spec, Func<RabbitRow, Task>? open = null)
    {
        var table = new BrokerTableViewModel(spec, open);
        table.RefreshRequested += () => _ = Refresh();
        return table;
    }

    Task Open(BrokerObjectKind kind, string? vhost, string name)
    {
        if (Broker is { } b) Owner.OpenBrokerObject(b, kind, vhost, name);
        return Task.CompletedTask;
    }

    protected override void OnBrokerRestored()
    {
        Title = Broker?.Name ?? Title;
        base.OnBrokerRestored();
    }

    public override string Icon => "BranchFork";
    public BrokerPage Page => (BrokerPage)SubTab;

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(SubTab) && IsLive) _ = Refresh(); // the newly shown page, now
        else if (e.PropertyName == nameof(Broker) && Broker is { } b) Title = b.Name; // renamed
    }

    // ---- Virtual host filter ----

    [ObservableProperty] public partial IReadOnlyList<string> VhostChoices { get; private set; } = [AllVhosts];
    [ObservableProperty] public partial string? Vhost { get; set; }

    /// <summary>The virtual host the lists are narrowed to (null: all).</summary>
    public string? VhostFilter => _vhost == AllVhosts ? null : _vhost;

    string _vhost = AllVhosts;

    partial void OnVhostChanged(string? value)
    {
        if (value is null) // the picker dropped its selection while its list was replaced: keep the one chosen
        {
            Ui.Post(() => Vhost ??= _vhost);
            return;
        }
        if (value == _vhost) return;
        _vhost = value;
        foreach (var t in new[] { Connections, Channels, Exchanges, Queues }) if (t is not null) t.Page = 1;
        if (IsLive) _ = Refresh();
    }

    async Task ReadVhostsAsync(RabbitApi api, CancellationToken ct)
    {
        var names = await api.VhostNamesAsync(ct);
        if (!names.SequenceEqual(VhostChoices.Skip(1))) VhostChoices = [AllVhosts, .. names];
        if (!VhostChoices.Contains(_vhost)) Vhost = AllVhosts;
    }

    // ---- Overview ----

    [ObservableProperty] public partial IReadOnlyList<NetworkField> Totals { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<NetworkField> About { get; private set; } = [];
    public ObservableCollection<BrokerChart> Charts { get; } = [];
    public BrokerTableViewModel Nodes { get; }
    public BrokerTableViewModel Listeners { get; }
    public BrokerTableViewModel Contexts { get; }
    [ObservableProperty] public partial string ClusterName { get; private set; } = "";
    /// <summary>Why rates or totals are missing (management metrics collection off), or null.</summary>
    [ObservableProperty] public partial string? StatsNote { get; private set; }
    /// <summary>The health panel: worst first (one "healthy" line when all is well).</summary>
    [ObservableProperty] public partial IReadOnlyList<BrokerHealthLine> Health { get; private set; } = [];
    [ObservableProperty] public partial string HealthSummary { get; private set; } = "";
    DateTime _healthDue;
    IReadOnlyList<string> _deprecated = [];

    /// <summary>The health panel reads its checks, the deepest queues and the connections at most this often (the rest comes with the overview).</summary>
    static readonly TimeSpan HealthEvery = TimeSpan.FromSeconds(15);
    [ObservableProperty] public partial bool HasShovel { get; private set; }
    [ObservableProperty] public partial bool HasFederation { get; private set; }
    /// <summary>The nodes' usage bars (memory, disk, file descriptors, sockets, processes).</summary>
    [ObservableProperty] public partial IReadOnlyList<RabbitNodeUsage> NodeCards { get; private set; } = [];

    static readonly string NodesPath = $"{RabbitTables.Nodes.Path}?columns={RabbitApi.E(string.Join(',', RabbitTables.Nodes.RequestColumns))}";

    async Task ReadOverviewAsync(RabbitApi api, CancellationToken ct)
    {
        var overview = api.OverviewAsync(ct); // all at once: one round trip of waiting
        var nodes = api.GetAsync(NodesPath, ct);
        var health = DateTime.UtcNow >= _healthDue ? ReadHealthAsync(api, ct) : null;
        try { await Task.WhenAll(overview, nodes, health ?? Task.FromResult<RabbitHealthReads?>(null)); }
        catch
        {
            foreach (var t in new[] { overview, nodes }) if (t.IsCompletedSuccessfully) t.Result.Dispose();
            if (health is { IsCompletedSuccessfully: true, Result: { } h }) h.Dispose();
            throw;
        }
        using var doc = overview.Result;
        using var nodesDoc = nodes.Result;
        using (var reads = health?.Result)
            if (reads is not null)
            {
                var deprecated = _deprecated;
                var items = await Task.Run(() => reads.Assess(doc.RootElement, nodesDoc.RootElement, deprecated), ct); // walks every queue: off the UI thread
                Health = [.. items.Select(i => new BrokerHealthLine(i))];
                var (critical, warnings) = (Health.Count(h => h.IsCritical), Health.Count(h => h.IsWarning));
                HealthSummary = critical + warnings == 0 ? "Healthy"
                    : string.Join(", ", new[] { critical > 0 ? $"{critical} problem{(critical == 1 ? "" : "s")}" : null, warnings > 0 ? $"{warnings} warning{(warnings == 1 ? "" : "s")}" : null }.OfType<string>());
                _healthDue = DateTime.UtcNow + HealthEvery;
            }
        var r = doc.RootElement;
        string S(string path) => RabbitTables.Get(r, path)?.ToString() ?? "";
        string N(string path) => RabbitTables.Get(r, path) is { ValueKind: JsonValueKind.Number } n ? n.GetInt64().ToString("N0", CultureInfo.CurrentCulture) : "–";
        Totals =
        [
            new("Connections", N("object_totals.connections")), new("Channels", N("object_totals.channels")), new("Exchanges", N("object_totals.exchanges")),
            new("Queues", N("object_totals.queues")), new("Consumers", N("object_totals.consumers")),
            new("Messages", N("queue_totals.messages")), new("Ready", N("queue_totals.messages_ready")), new("Unacked", N("queue_totals.messages_unacknowledged")),
        ];
        About =
        [
            new("Cluster", S("cluster_name")), new("RabbitMQ", S("rabbitmq_version")), new("Erlang", S("erlang_version")),
            new("Node", S("node")), new("User", Broker?.Username ?? ""), new("Rates mode", S("rates_mode")),
        ];
        ClusterName = S("cluster_name");
        var disabled = RabbitTables.Get(r, "disable_stats") is { ValueKind: JsonValueKind.True };
        StatsNote = disabled
            ? "This broker doesn't collect management metrics (management_agent.disable_metrics_collector), so message rates, queue totals and charts are blank. Counts, lists and every action still work; use Prometheus for metrics."
            : RabbitTables.Get(r, "message_stats") is null ? "No message rates yet: nothing has been published since the broker started, or rates collection is off (management.rates_mode = none)." : null;
        BrokerChart.Update(Charts, RabbitTables.Series(r), Interval.Seconds);
        Listeners.Apply(RabbitTables.Read(r, RabbitTables.Listeners));
        Contexts.Apply(RabbitTables.Read(r, RabbitTables.Contexts));
        Nodes.Apply(RabbitTables.Read(nodesDoc.RootElement, RabbitTables.Nodes));
        NodeCards = nodesDoc.RootElement.ValueKind == JsonValueKind.Array ? [.. nodesDoc.RootElement.EnumerateArray().Select(RabbitCharts.NodeUsage)] : [];
    }

    /// <summary>The health panel's reads; a user whose tags don't allow them gets the panel's reason instead of a failed overview.</summary>
    async Task<RabbitHealthReads?> ReadHealthAsync(RabbitApi api, CancellationToken ct)
    {
        try { return await api.HealthReadsAsync(ct); }
        catch (RabbitApiException ex)
        {
            Health = [new(new(RabbitSeverity.Warning, "Health checks unavailable", ex.Message))];
            HealthSummary = "Unknown";
            _healthDue = DateTime.UtcNow + HealthEvery;
            return null;
        }
    }

    /// <summary>A health line's link: the list it is about, sorted to put it first.</summary>
    [RelayCommand]
    void ShowHealth(BrokerHealthLine line)
    {
        switch (line.Item.Link)
        {
            case RabbitHealthLink.Queues:
                Queues.Filter = "";
                Queues.SortBy("Total", descending: true);
                SubTab = (int)BrokerPage.Queues;
                break;
            case RabbitHealthLink.Connections:
                Connections.Filter = "";
                Connections.SortBy("State", descending: false); // blocked, blocking and flow sort before running
                SubTab = (int)BrokerPage.Connections;
                break;
            case RabbitHealthLink.Exchanges:
                SubTab = (int)BrokerPage.Exchanges;
                break;
            case RabbitHealthLink.DeprecatedFeatures:
                SelectedAdmin = AdminSections.First(t => t.Spec == RabbitTables.DeprecatedFeatures);
                SubTab = (int)BrokerPage.Admin;
                break;
        }
    }

    /// <summary>Deprecated features in use: read once per tab (they change with a broker upgrade, not by the second); the health panel lists them.</summary>
    async Task ReadDeprecatedAsync(RabbitApi api, CancellationToken ct)
    {
        try
        {
            using var used = await api.GetAsync("deprecated-features/used", ct);
            _deprecated = used.RootElement.ValueKind == JsonValueKind.Array ? [.. used.RootElement.EnumerateArray().Select(f => RabbitTables.Get(f, "name")?.ToString() ?? "")] : [];
        }
        catch (RabbitApiException) { _deprecated = []; } // before 3.13: no such endpoint
    }

    // ---- Topology ----

    /// <summary>The routing map of the chosen virtual host ("/" while all are shown).</summary>
    [ObservableProperty] public partial RabbitTopology Topology { get; private set; } = RabbitTopology.Empty;
    /// <summary>Also draw exchanges no binding touches (the built-in amq.* ones, mostly).</summary>
    [ObservableProperty] public partial bool TopologyAll { get; set; }
    [ObservableProperty] public partial string TopologySummary { get; private set; } = "";

    string TopologyVhost => VhostFilter ?? "/";

    partial void OnTopologyAllChanged(bool value)
    {
        if (IsLive) _ = Refresh();
    }

    /// <summary>The nodes moved on this virtual host's map (top-left by node key), kept in local state per broker and virtual host.</summary>
    // NOTE: the layout is this computer's (.postfree/state.json), not the workspace's: moving boxes doesn't change a shared file.
    // Teammates sharing a layout would move it into the broker's workspace file.
    [ObservableProperty] public partial IReadOnlyDictionary<string, (double X, double Y)> TopologyPositions { get; private set; } = NoPositions;
    [ObservableProperty] public partial bool HasTopologyLayout { get; private set; }
    static readonly Dictionary<string, (double X, double Y)> NoPositions = [];
    string? _positionsVhost;

    static string LayoutKey(string vhost) => "topology-layout " + vhost;

    void LoadTopologyLayout(string vhost)
    {
        _positionsVhost = vhost;
        Dictionary<string, (double X, double Y)> positions = new(StringComparer.Ordinal);
        if (Broker is { } b && Owner.State.CurrentValues(b.Id).GetValueOrDefault(LayoutKey(vhost)) is { Length: > 0 } json)
            try
            {
                if (System.Text.Json.Nodes.JsonNode.Parse(json) is System.Text.Json.Nodes.JsonObject o)
                    foreach (var (key, value) in o)
                        if (value is System.Text.Json.Nodes.JsonArray { Count: 2 } xy && xy[0] is { } x && xy[1] is { } y) positions[key] = (x.GetValue<double>(), y.GetValue<double>());
            }
            catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException) { } // unreadable: the automatic layout
        TopologyPositions = positions;
        HasTopologyLayout = positions.Count > 0;
    }

    /// <summary>A drag on the map ended: keeps every moved node's place for this virtual host.</summary>
    public void SaveTopologyLayout(IReadOnlyDictionary<string, (double X, double Y)> positions)
    {
        if (Broker is not { } b || _positionsVhost is not { } vhost) return;
        var o = new System.Text.Json.Nodes.JsonObject();
        foreach (var (key, (x, y)) in positions) o[key] = new System.Text.Json.Nodes.JsonArray(x, y);
        Owner.State.Set(b.Id, LayoutKey(vhost), o.ToJsonString());
        Owner.SaveState();
        TopologyPositions = positions;
        HasTopologyLayout = positions.Count > 0;
    }

    /// <summary>Back to the automatic layout for this virtual host.</summary>
    [RelayCommand]
    void ResetTopologyLayout()
    {
        if (Broker is not { } b || _positionsVhost is not { } vhost) return;
        Owner.State.Remove(b.Id, LayoutKey(vhost));
        Owner.SaveState();
        TopologyPositions = NoPositions;
        HasTopologyLayout = false;
    }

    async Task ReadTopologyAsync(RabbitApi api, CancellationToken ct)
    {
        var vhost = TopologyVhost;
        if (vhost != _positionsVhost) LoadTopologyLayout(vhost);
        var map = await api.TopologyAsync(vhost, TopologyAll, ct);
        if (!map.Nodes.SequenceEqual(Topology.Nodes) || !map.Edges.SequenceEqual(Topology.Edges)) Topology = map; // unchanged: no redraw
        var (exchanges, queues) = (map.Nodes.Count(n => !n.IsQueue), map.Nodes.Count(n => n.IsQueue));
        TopologySummary = $"Virtual host {vhost}{(VhostFilter is null ? " (choose another in the toolbar)" : "")}: {exchanges:N0} exchange{(exchanges == 1 ? "" : "s")}, "
            + $"{queues:N0} queue{(queues == 1 ? "" : "s")}, {map.Edges.Count:N0} binding{(map.Edges.Count == 1 ? "" : "s")}"
            + (map.Hidden > 0 ? $"; {map.Hidden:N0} unbound exchange{(map.Hidden == 1 ? "" : "s")} not shown" : "")
            + (map.Cut > 0 ? $"; {map.Cut:N0} more not drawn (at most {RabbitTopology.MaxNodes:N0})" : "") + ".";
    }

    /// <summary>Double-click on the map: the exchange's or queue's own tab.</summary>
    public void OpenTopologyNode(TopologyNode node) =>
        _ = Open(node.IsQueue ? BrokerObjectKind.Queue : BrokerObjectKind.Exchange, TopologyVhost, node.Name);

    // ---- Lists ----

    public BrokerTableViewModel Connections { get; }
    public BrokerTableViewModel Channels { get; }
    public BrokerTableViewModel Exchanges { get; }
    public BrokerTableViewModel Queues { get; }
    public BrokerTableViewModel Shovels { get; }
    public BrokerTableViewModel FederationLinks { get; }
    public BrokerTableViewModel Upstreams { get; }

    // ---- Admin ----

    static readonly RabbitTableSpec[] AdminSpecs =
    [
        RabbitTables.Users, RabbitTables.Vhosts, RabbitTables.Permissions, RabbitTables.TopicPermissions, RabbitTables.Policies, RabbitTables.OperatorPolicies,
        RabbitTables.VhostLimits, RabbitTables.UserLimits, RabbitTables.FeatureFlags, RabbitTables.DeprecatedFeatures,
    ];

    public IReadOnlyList<BrokerTableViewModel> AdminSections { get; }
    [ObservableProperty] public partial BrokerTableViewModel SelectedAdmin { get; set; }

    partial void OnSelectedAdminChanged(BrokerTableViewModel value)
    {
        if (IsLive) _ = Refresh();
    }

    // ---- Refresh: the page on screen ----

    protected override async Task RefreshAsync(RabbitApi api, CancellationToken ct)
    {
        if (!_pluginsRead)
        {
            var ext = await api.ExtensionsAsync(ct);
            (HasShovel, HasFederation, _pluginsRead) = (ext.Contains("shovel"), ext.Contains("federation"), true);
            await Task.WhenAll(ReadVhostsAsync(api, ct), ReadDeprecatedAsync(api, ct));
        }
        var vhost = VhostFilter;
        switch (Page)
        {
            case BrokerPage.Overview: await ReadOverviewAsync(api, ct); break;
            case BrokerPage.Connections: await Connections.RefreshAsync(api, vhost, ct); break;
            case BrokerPage.Channels: await Channels.RefreshAsync(api, vhost, ct); break;
            case BrokerPage.Exchanges: await Exchanges.RefreshAsync(api, vhost, ct); break;
            case BrokerPage.Queues: await Queues.RefreshAsync(api, vhost, ct); break;
            case BrokerPage.Topology: await ReadTopologyAsync(api, ct); break;
            case BrokerPage.Admin: await SelectedAdmin.RefreshAsync(api, vhost, ct); break;
            case BrokerPage.Shovels when HasShovel: await Shovels.RefreshAsync(api, vhost, ct); break;
            case BrokerPage.Federation when HasFederation:
                await FederationLinks.RefreshAsync(api, vhost, ct);
                await Upstreams.RefreshAsync(api, vhost, ct);
                break;
            case BrokerPage.Definitions or BrokerPage.Firehose: await ReadVhostsAsync(api, ct); break;
        }
    }

    [RelayCommand]
    async Task RebalanceQueues()
    {
        if (await Ui.ConfirmAsync("Rebalance queue leaders",
            "Spread the leaders of quorum queues and streams evenly over the running nodes? Each moved queue pauses briefly while its leader changes.", "Rebalance")
            && await ActAsync("Rebalance queue leaders", (api, ct) => api.RebalanceQueuesAsync(ct)))
            Notice = "Rebalancing queue leaders: the nodes move them in the background.";
    }

    [RelayCommand]
    async Task ResetStatistics()
    {
        if (await Ui.ConfirmAsync("Reset statistics", "Clear the collected message rates and chart samples of every node? Queues, messages and counts are not touched.", "Reset", danger: true)
            && await ActAsync("Reset statistics", (api, ct) => api.ResetStatisticsAsync(ct)))
            Notice = "Statistics reset: rates and charts start again from now.";
    }

    [RelayCommand]
    async Task RenameCluster()
    {
        var form = new BrokerFormViewModel("Cluster name", "Rename") { BrokerField.Text("Name", ClusterName) };
        form.Validate = f => f.Value("Name").Trim().Length == 0 ? "Give the cluster a name." : null;
        if (await AskAsync(form) && await ActAsync("Cluster name", (api, ct) => api.SetClusterNameAsync(form.Value("Name").Trim(), ct)))
            Notice = "Cluster renamed.";
    }

    // ---- Definitions ----

    [ObservableProperty] public partial string DefinitionScope { get; set; } = "Whole broker";
    public IReadOnlyList<string> DefinitionScopes => ["Whole broker", .. VhostChoices.Skip(1)];
    public IReadOnlyList<string> VhostNames => [.. VhostChoices.Skip(1)];

    partial void OnVhostChoicesChanged(IReadOnlyList<string> value)
    {
        OnPropertyChanged(nameof(DefinitionScopes));
        OnPropertyChanged(nameof(VhostNames));
    }
    string? ScopeVhost => DefinitionScope == "Whole broker" ? null : DefinitionScope;

    [ObservableProperty] public partial IReadOnlyList<DefinitionChange> DefinitionChanges { get; private set; } = [];
    [ObservableProperty] public partial string? ImportSummary { get; private set; }
    [ObservableProperty] public partial bool HasPendingImport { get; private set; }
    string? _pendingImport, _pendingScope;

    [RelayCommand]
    async Task ExportDefinitions()
    {
        var vhost = ScopeVhost;
        var name = $"{Broker?.Name ?? "rabbitmq"}{(vhost is null ? "" : "-" + vhost.Replace('/', '_'))}-definitions.json";
        if (await Ui.PickSaveFileAsync("Export definitions", name, "JSON (*.json)|*.json") is not { } path) return;
        if (await ActAsync("Export definitions", async (api, ct) =>
        {
            var json = await api.ExportDefinitionsAsync(vhost, ct);
            await Task.Run(() => File.WriteAllText(path, json, new UTF8Encoding(false)), ct);
        })) Notice = $"Definitions exported to {path}.";
    }

    /// <summary>Import, first step: reads the file and compares it with the broker (same scope); <see cref="ApplyImport"/> sends it.</summary>
    [RelayCommand]
    async Task ImportDefinitions()
    {
        if (await Ui.PickOpenFileAsync("Import definitions", "JSON (*.json)|*.json|All files|*.*") is not { } path) return;
        var vhost = ScopeVhost;
        await ActAsync("Import definitions", async (api, ct) =>
        {
            var file = await Task.Run(() => File.ReadAllText(path), ct);
            var current = await api.ExportDefinitionsAsync(vhost, ct);
            var changes = await Task.Run(() => RabbitDefinitions.Diff(current, file), ct);
            (_pendingImport, _pendingScope) = (file, vhost);
            DefinitionChanges = [.. changes.OrderBy(c => c.Kind).ThenBy(c => c.Category, StringComparer.Ordinal)];
            HasPendingImport = true;
            int Count(DefinitionChangeKind k) => changes.Count(c => c.Kind == k);
            ImportSummary = $"{Path.GetFileName(path)} into {vhost ?? "the whole broker"}: {Count(DefinitionChangeKind.Added)} new, "
                + $"{Count(DefinitionChangeKind.Changed)} changed, {Count(DefinitionChangeKind.Unchanged)} unchanged. Importing adds and updates; it never deletes.";
        });
    }

    [RelayCommand]
    async Task ApplyImport()
    {
        if (_pendingImport is not { } json) return;
        var vhost = _pendingScope;
        if (await ActAsync("Import definitions", (api, ct) => api.ImportDefinitionsAsync(vhost, json, ct)))
        {
            CancelImport();
            Notice = "Definitions imported.";
        }
    }

    [RelayCommand]
    void CancelImport()
    {
        (_pendingImport, _pendingScope, HasPendingImport, ImportSummary, DefinitionChanges) = (null, null, false, null, []);
    }

    // ---- Firehose ----

    public BrokerMessagesViewModel Firehose { get; } = new();
    [ObservableProperty] public partial string? FirehoseVhost { get; set; } = "/";

    [RelayCommand]
    async Task StartFirehose()
    {
        if (!await Ui.ConfirmAsync("Firehose tracer",
            $"Tracing copies every message published and delivered in {FirehoseVhost} to the tracer, which costs the broker real throughput. "
            + "Use it on a test broker or briefly. It is turned off when you stop it or close this tab.", "Start tracing")) return;
        RabbitApi api;
        try { api = Api(); }
        catch (InvalidOperationException ex) { _ = Ui.AlertAsync("Firehose", ex.Message); return; }
        var vhost = FirehoseVhost ?? "/";
        var target = api.Target;
        await Firehose.StartAsync((onMessage, ct) => RabbitAmqp.FirehoseAsync(target, vhost, onMessage, ct), $"every publish and delivery in {vhost}");
    }

    public override void OnClosed()
    {
        _ = Firehose.StopAsync(); // turns tracing off again
        base.OnClosed();
    }
}
