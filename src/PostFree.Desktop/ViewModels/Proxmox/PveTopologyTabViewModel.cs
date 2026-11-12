using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>An action on the selected map item: its label, icon (a FluentIcons symbol name), what it runs, whether it is destructive.</summary>
public sealed record PveTopoAction(string Label, string Icon, Func<Task> Run, bool Danger = false)
{
    public bool IsSeparator => Label.Length == 0;
}

/// <summary>
/// A connection's network map tab: every node's ports, bonds, VLANs, bridges and SDN VNets and the guests linked to them by their
/// network devices, with live status. The selected item's details and actions show beside the map: power, consoles, details and
/// firewall of a guest, edit or add its network device; edit, add or remove a node's interfaces and apply or revert their pending
/// changes; edit or remove a VNet and apply SDN. The actions run the same forms as the node, guest and Datacenter tabs, without
/// leaving the map, and the map reads again after each.
/// </summary>
public sealed partial class PveTopologyTabViewModel : PveTabBase
{
    readonly Dictionary<string, PveNodeTabViewModel> _nodeWorkers = [];
    readonly Dictionary<int, PveGuestTabViewModel> _guestWorkers = [];
    PveSdnViewModel? _sdnWorker;
    List<PveTopoNode> _nodes = [];
    List<PveTopoGuest> _guests = [];
    PveSdnItem[] _vnets = [], _zones = [];
    bool _loaded;

    public PveTopologyTabViewModel(WorkspaceViewModel owner, Guid connectionId) : base(owner, connectionId) =>
        Title = $"{Session?.Connection.Name ?? "Proxmox"} (network map)";

    protected override int TasksTab => -1;
    protected override int ChartsTab => -1;
    protected override bool Mine(PveTask task) => false;

    [ObservableProperty] public partial PveTopology Topology { get; private set; } = PveTopology.Empty;
    [ObservableProperty] public partial string? SelectedId { get; set; }
    [ObservableProperty] public partial PveTopoItem? Selected { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<NetworkField> SelectedFacts { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<PveTopoAction> Actions { get; private set; } = [];
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial IReadOnlySet<string>? Matches { get; private set; }
    [ObservableProperty] public partial bool ShowStopped { get; set; } = true;
    [ObservableProperty] public partial bool ShowTemplates { get; set; }
    [ObservableProperty] public partial string Summary { get; private set; } = "";
    [ObservableProperty] public partial string? Progress { get; private set; }

    // NOTE: moved items and folded nodes last while the tab is open; saving them per connection in local state is the upgrade path.
    /// <summary>Where items were dragged to, by id (world units); kept with the tab so a refresh keeps them.</summary>
    public Dictionary<string, (double X, double Y)> Offsets { get; } = [];
    /// <summary>The node lanes folded to their header, by node item id.</summary>
    public HashSet<string> Collapsed { get; } = [];

    public bool HasSelection => Selected is not null;

    partial void OnSelectedChanged(PveTopoItem? value) => OnPropertyChanged(nameof(HasSelection));
    partial void OnSearchChanged(string value) => UpdateMatches();
    partial void OnShowStoppedChanged(bool value) => Rebuild();
    partial void OnShowTemplatesChanged(bool value) => Rebuild();
    partial void OnSelectedIdChanged(string? value) => Describe();

    protected override void OnSessionPolled(PveSession s)
    {
        if (_loaded) Rebuild(); // live status from the shared poll; the structure is read on F5 and after an action
    }

    protected override async Task RefreshCoreAsync(PveClient client, PveSession s, bool all, bool charts)
    {
        if (all || !_loaded) await LoadAsync(client, s);
    }

    /// <summary>Reads every node's interfaces, every guest's network devices and the SDN VNets and zones.</summary>
    async Task LoadAsync(PveClient client, PveSession s)
    {
        var nodes = s.Resources.Where(r => r.Type == "node" && r.Node is not null).OrderBy(r => r.Node, StringComparer.Ordinal).ToList();
        Progress = "Reading the nodes' interfaces…";
        var ifaces = await Task.WhenAll(nodes.Select(async n =>
        {
            if (n.Status != "online") return new PveTopoNode(n.Node!, false, [], false);
            try
            {
                var (list, changes) = await client.InterfacesAsync(n.Node!, CancellationToken.None);
                return new PveTopoNode(n.Node!, true, list, changes is not null);
            }
            catch (PveApiException) { return new PveTopoNode(n.Node!, true, [], false); }
        }));
        var guests = s.Guests.Where(g => g.VmId is not null).ToList();
        var done = 0;
        using var gate = new SemaphoreSlim(6);
        var configs = await Task.WhenAll(guests.Select(async g =>
        {
            await gate.WaitAsync();
            try
            {
                var config = await client.ConfigAsync(g.Guest, CancellationToken.None);
                return new PveTopoGuest(g, config.All.Where(kv => kv.Key.StartsWith("net", StringComparison.Ordinal)).ToDictionary());
            }
            catch (PveApiException) { return new PveTopoGuest(g, new Dictionary<string, string>()); }
            finally
            {
                gate.Release();
                var n = Interlocked.Increment(ref done);
                if (n % 10 == 0 && n < guests.Count) Progress = $"Reading the guests' network devices: {n} of {guests.Count}…";
            }
        }));
        (PveSdnItem[] vnets, PveSdnItem[] zones) sdn;
        try { sdn = (await client.SdnVnetsAsync(CancellationToken.None), await client.SdnZonesAsync(CancellationToken.None)); }
        catch (PveApiException) { sdn = ([], []); } // no SDN on this server
        (_nodes, _guests, _vnets, _zones, _loaded, Progress) = ([.. ifaces], [.. configs], sdn.vnets, sdn.zones, true, null);
        Rebuild();
    }

    /// <summary>The map from what was read, with each guest's status as of the last poll.</summary>
    void Rebuild()
    {
        if (!_loaded) return;
        var live = Session;
        var guests = _guests.Select(g => live?.Find(g.Guest.VmId ?? 0) is { } now ? g with { Guest = now } : g);
        var nodes = _nodes.Select(n => live?.Resources.FirstOrDefault(r => r.Type == "node" && r.Node == n.Node) is { } r ? n with { Online = r.Status == "online" } : n);
        Topology = PveTopologyBuilder.Build(nodes, guests, _vnets, _zones, ShowStopped, ShowTemplates);
        var items = Topology.Items;
        Summary = $"{items.Count(i => i.Kind == PveTopoKind.Node)} nodes · {items.Count(i => i.Kind == PveTopoKind.Bridge)} bridges · "
            + $"{items.Count(i => i.Kind == PveTopoKind.Vnet)} VNets · {items.Count(i => i.Kind == PveTopoKind.Guest)} guests";
        UpdateMatches();
        Describe();
    }

    void UpdateMatches()
    {
        var q = Search.Trim();
        Matches = q.Length == 0 ? null
            : Topology.Items.Where(i => i.Label.Contains(q, StringComparison.OrdinalIgnoreCase) || i.Search.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (i.Detail?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)).Select(i => i.Id).ToHashSet();
    }

    // ---- The selection ----

    void Describe()
    {
        var item = SelectedId is { } id ? Topology.Items.FirstOrDefault(i => i.Id == id) : null;
        Selected = item;
        if (item is null)
        {
            (SelectedFacts, Actions) = ([], []);
            return;
        }
        var labels = Topology.Items.ToDictionary(i => i.Id, i => i.Label);
        var linked = Topology.Links.Where(l => l.From == item.Id || l.To == item.Id)
            .Select(l => $"{labels.GetValueOrDefault(l.From == item.Id ? l.To : l.From)}{(l.Label is { } t ? $" ({t})" : "")}").ToList();
        List<NetworkField> facts =
        [
            new("Kind", item.Kind switch
            {
                PveTopoKind.Port => "Network port", PveTopoKind.Bond => "Bond", PveTopoKind.Vlan => "VLAN", PveTopoKind.Bridge => "Bridge",
                PveTopoKind.Vnet => "SDN VNet", PveTopoKind.Guest => item.GuestType == "lxc" ? "Container" : "Virtual machine", _ => "Node",
            }),
            new("Status", item.Kind == PveTopoKind.Guest ? item.Up ? "running" : "stopped" : item.Kind == PveTopoKind.Node ? item.Up ? "online" : "offline" : item.Up ? "active" : "inactive"),
        ];
        if (item.Kind != PveTopoKind.Node) facts.Add(new("Node", item.Node));
        if (item.Detail is { Length: > 0 } d) facts.Add(new("Details", d));
        if (item.Pending) facts.Add(new("Pending", item.Kind == PveTopoKind.Vnet ? "not applied yet (Apply SDN)" : "network changes to apply"));
        if (linked.Count > 0) facts.Add(new("Connected to", string.Join("\n", linked)));
        SelectedFacts = facts;
        Actions = ActionsFor(item);
    }

    PveRow? GuestRow(int vmId) => Session?.GuestRows.GetValueOrDefault(vmId);

    PveRow? NodeRow(string node) => Session is { } s ? new PveRow(PveRowKind.Node, $"n:{ConnectionId}:{node}") { Session = s, Node = node, Name = node } : null;

    IReadOnlyList<PveTopoAction> ActionsFor(PveTopoItem item)
    {
        var p = Proxmox;
        PveTopoAction Sep() => new("", "", () => Task.CompletedTask);
        switch (item.Kind)
        {
            case PveTopoKind.Guest when GuestRow(item.VmId) is { } row:
                List<PveTopoAction> g =
                [
                    item.Up ? new("Shut down", "Power", () => After(p.ShutdownCommand.ExecuteAsync(row))) : new("Start", "Play", () => After(p.StartCommand.ExecuteAsync(row))),
                ];
                if (item.Up)
                {
                    g.Add(new("Reboot", "ArrowClockwise", () => After(p.RebootCommand.ExecuteAsync(row))));
                    g.Add(new("Stop…", "Stop", () => After(p.StopCommand.ExecuteAsync(row)), Danger: true));
                    g.Add(new("Console", "WindowConsole", () => { p.OpenConsoleCommand.Execute(row); return Task.CompletedTask; }));
                    if (item.GuestType == "qemu") g.Add(new("Graphical console", "Desktop", () => p.GraphicalConsoleCommand.ExecuteAsync(row)));
                }
                g.Add(Sep());
                g.Add(new("Edit network device…", "Edit", () => EditGuestNicAsync(item)));
                g.Add(new("Add network device…", "Add", () => GuestWorkerAsync(item.VmId, PveGuestTabViewModel.HardwareTab, w => w.AddHardwareCommand.ExecuteAsync("net"))));
                g.Add(new("Firewall", "Shield", () => OpenGuestAsync(row, PveGuestTabViewModel.FirewallTab)));
                g.Add(new("Details", "Info", () => OpenGuestAsync(row, PveGuestTabViewModel.SummaryTab)));
                return g;
            case PveTopoKind.Node:
                List<PveTopoAction> n =
                [
                    new("Add bridge…", "Add", () => NodeWorkerAsync(item.Node, w => w.AddInterfaceCommand.ExecuteAsync("bridge"))),
                    new("Add bond…", "Add", () => NodeWorkerAsync(item.Node, w => w.AddInterfaceCommand.ExecuteAsync("bond"))),
                    new("Add VLAN…", "Add", () => NodeWorkerAsync(item.Node, w => w.AddInterfaceCommand.ExecuteAsync("vlan"))),
                ];
                if (item.Pending)
                {
                    n.Add(Sep());
                    n.Add(new("Apply network changes…", "Checkmark", () => NodeWorkerAsync(item.Node, w => w.ApplyNetworkCommand.ExecuteAsync(null))));
                    n.Add(new("Revert network changes…", "ArrowUndo", () => NodeWorkerAsync(item.Node, w => w.RevertNetworkCommand.ExecuteAsync(null)), Danger: true));
                }
                n.Add(Sep());
                n.Add(new("Shell", "WindowConsole", () => { p.OpenConsoleCommand.Execute(NodeRow(item.Node)); return Task.CompletedTask; }));
                n.Add(new("Details", "Info", () => { p.OpenDetails(NodeRow(item.Node)); return Task.CompletedTask; }));
                return n;
            case PveTopoKind.Vnet:
                return
                [
                    new("Edit VNet…", "Edit", () => SdnWorkerAsync(w => w.EditVnetCommand.ExecuteAsync(w.Vnets.FirstOrDefault(v => v.Name == item.Name)))),
                    new("Apply SDN…", "Checkmark", () => SdnWorkerAsync(w => w.ApplyCommand.ExecuteAsync(null))),
                    new("Remove VNet…", "Delete", () => SdnWorkerAsync(w => w.RemoveVnetCommand.ExecuteAsync(w.Vnets.FirstOrDefault(v => v.Name == item.Name))), Danger: true),
                ];
            case PveTopoKind.Port or PveTopoKind.Bond or PveTopoKind.Vlan or PveTopoKind.Bridge:
                return
                [
                    new("Edit…", "Edit", () => InterfaceAsync(item, (w, r) => w.EditInterfaceCommand.ExecuteAsync(r))),
                    new("Remove…", "Delete", () => InterfaceAsync(item, (w, r) => w.RemoveInterfaceCommand.ExecuteAsync(r)), Danger: true),
                    Sep(),
                    new("Node details", "Info", () => { p.OpenDetails(NodeRow(item.Node)); return Task.CompletedTask; }),
                ];
            default:
                return [];
        }
    }

    /// <summary>Runs an action (a menu item or button beside the map).</summary>
    [RelayCommand]
    Task RunAction(PveTopoAction? action) => action is { IsSeparator: false } ? action.Run() : Task.CompletedTask;

    /// <summary>A double-click or Enter: a guest's or node's details, an interface's or VNet's form.</summary>
    [RelayCommand]
    async Task Activate(string? id)
    {
        if (id is null || Topology.Items.FirstOrDefault(i => i.Id == id) is not { } item) return;
        SelectedId = id;
        switch (item.Kind)
        {
            case PveTopoKind.Guest when GuestRow(item.VmId) is { } row: await OpenGuestAsync(row, PveGuestTabViewModel.SummaryTab); break;
            case PveTopoKind.Node: Proxmox.OpenDetails(NodeRow(item.Node)); break;
            case PveTopoKind.Vnet: await SdnWorkerAsync(w => w.EditVnetCommand.ExecuteAsync(w.Vnets.FirstOrDefault(v => v.Name == item.Name))); break;
            default: await InterfaceAsync(item, (w, r) => w.EditInterfaceCommand.ExecuteAsync(r)); break;
        }
    }

    /// <summary>Delete: removes the selected interface or VNet (after a confirmation); guests and nodes aren't deleted from the map.</summary>
    [RelayCommand]
    async Task Delete(string? id)
    {
        if (id is null || Topology.Items.FirstOrDefault(i => i.Id == id) is not { } item) return;
        if (item.Kind == PveTopoKind.Vnet) await SdnWorkerAsync(w => w.RemoveVnetCommand.ExecuteAsync(w.Vnets.FirstOrDefault(v => v.Name == item.Name)));
        else if (item.Kind is PveTopoKind.Port or PveTopoKind.Bond or PveTopoKind.Vlan or PveTopoKind.Bridge)
            await InterfaceAsync(item, (w, r) => w.RemoveInterfaceCommand.ExecuteAsync(r));
    }

    /// <summary>Puts the dragged items back where the layout puts them.</summary>
    [RelayCommand]
    void ResetLayout()
    {
        Offsets.Clear();
        Collapsed.Clear();
        Topology = Topology with { };
    }

    // ---- Running the other tabs' forms in place ----

    /// <summary>After an action: the map reads again.</summary>
    async Task After(Task action)
    {
        await action;
        await RefreshCommand.ExecuteAsync(null);
    }

    PveNodeTabViewModel NodeWorker(string node)
    {
        if (!_nodeWorkers.TryGetValue(node, out var w)) _nodeWorkers[node] = w = new PveNodeTabViewModel(Owner, ConnectionId, node) { SubTab = PveNodeTabViewModel.NetworkTab };
        return w;
    }

    async Task NodeWorkerAsync(string node, Func<PveNodeTabViewModel, Task> run)
    {
        var w = NodeWorker(node);
        await w.RefreshCommand.ExecuteAsync(null);
        await After(run(w));
    }

    Task InterfaceAsync(PveTopoItem item, Func<PveNodeTabViewModel, PveNetworkRow, Task> run) => NodeWorkerAsync(item.Node, w =>
        w.Networks.FirstOrDefault(r => r.Name == item.Name) is { } row ? run(w, row) : Ui.AlertAsync(item.Label, $"{item.Label} isn't in {item.Node}'s network configuration any more."));

    async Task GuestWorkerAsync(int vmId, int section, Func<PveGuestTabViewModel, Task> run)
    {
        if (!_guestWorkers.TryGetValue(vmId, out var w)) _guestWorkers[vmId] = w = new PveGuestTabViewModel(Owner, ConnectionId, vmId);
        w.SubTab = section;
        await w.RefreshCommand.ExecuteAsync(null);
        await After(run(w));
    }

    /// <summary>A guest's network device: the only one, or the one picked.</summary>
    async Task EditGuestNicAsync(PveTopoItem item)
    {
        var nics = Topology.Links.Where(l => l.To == item.Id).Select(l => l.Label?.Split(' ')[0]).Where(k => k is not null).Select(k => k!).Distinct().ToList();
        var key = nics.Count == 1 ? nics[0] : null;
        if (nics.Count > 1)
        {
            var form = new BrokerFormViewModel($"Network device of {item.Label}", "Edit") { BrokerField.Choice("Device", nics) };
            if (await Ui.ShowDialogAsync(form) != true) return;
            key = form.Value("Device");
        }
        if (key is null)
        {
            await GuestWorkerAsync(item.VmId, PveGuestTabViewModel.HardwareTab, w => w.AddHardwareCommand.ExecuteAsync("net"));
            return;
        }
        await GuestWorkerAsync(item.VmId, PveGuestTabViewModel.HardwareTab, w => w.Hardware.FirstOrDefault(h => h.Key == key) is { } hw ? w.EditHardwareCommand.ExecuteAsync(hw) : Task.CompletedTask);
    }

    async Task SdnWorkerAsync(Func<PveSdnViewModel, Task> run)
    {
        var w = _sdnWorker ??= new PveSdnViewModel(Proxmox, () => Session) { Section = PveSdnViewModel.VnetsSection };
        await w.RefreshAsync(true);
        await After(run(w));
    }

    async Task OpenGuestAsync(PveRow row, int section)
    {
        Proxmox.OpenDetails(row);
        if (Owner.SelectedTab is PveGuestTabViewModel tab) tab.SubTab = section;
        await Task.CompletedTask;
    }

    public override void OnClosed()
    {
        foreach (var w in _nodeWorkers.Values) w.OnClosed();
        foreach (var w in _guestWorkers.Values) w.OnClosed();
        base.OnClosed();
    }
}
