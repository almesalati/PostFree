using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>A storage of the node with its usage bar.</summary>
public sealed record PveStorageRow(PveStorage Storage)
{
    public string Name => Storage.Storage;
    public string Kind => $"{Storage.Type}{(Storage.Shared == 1 ? " · shared" : "")}";
    public string Content => (Storage.Content ?? "").Replace(",", ", ", StringComparison.Ordinal);
    public double Percent => Storage.Total is > 0 ? 100d * (Storage.Used ?? 0) / Storage.Total.Value : 0;
    public string Usage => Storage.Total is > 0 ? $"{RabbitTables.Size(Storage.Used ?? 0)} of {RabbitTables.Size(Storage.Total.Value)} ({Percent:0}%)" : Storage.Active == 0 ? "inactive" : "";
}

/// <summary>
/// A node's details tab: Summary (usage and its charts: CPU, memory, network, load; DNS, time zone, reboot, shutdown), Storage (each
/// storage's usage and the selected one's content), Disks (physical disks, SMART, pools and volume groups on them), Network
/// (bridges, bonds, VLANs, NICs: edit, apply), Updates, Services, System log, Certificates, Firewall, Ceph and Tasks (the cluster's task log on
/// this node, a running task's log as it grows); the node shell.
/// </summary>
public sealed partial class PveNodeTabViewModel : PveTabBase
{
    public const int SummaryTab = 0, StorageTab = 1, DisksTab = 2, NetworkTab = 3, FirewallTab = 8, CephTab = 9, NodeTasksTab = 10;
    bool _listsStale = true;

    public PveNodeTabViewModel(WorkspaceViewModel owner, Guid connectionId, string node) : base(owner, connectionId)
    {
        Node = node;
        Title = $"{node} (node)";
        Firewall = new(Proxmox, () => Session, PveFirewallScope.Node(node));
        Ceph = new(Proxmox, () => Session, node);
        Facts = BuildFacts();
    }

    public string Node { get; }

    /// <summary>The node's firewall: its rules, options and log.</summary>
    public PveFirewallViewModel Firewall { get; }

    /// <summary>Ceph, through this node: status and flags, OSDs, pools, monitors and managers, CephFS.</summary>
    public PveCephViewModel Ceph { get; }

    protected override int TasksTab => NodeTasksTab;
    protected override int ChartsTab => SummaryTab;

    [ObservableProperty] public partial IReadOnlyList<NetworkField> Facts { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<PveStorageRow> Storages { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<PveNetworkRow> Networks { get; private set; } = [];

    protected override bool Mine(PveTask task) => task.Node == Node;

    protected override void OnSessionPolled(PveSession s) => Facts = BuildFacts();

    protected override async Task RefreshCoreAsync(PveClient client, PveSession s, bool all, bool charts)
    {
        if (charts) ShowCharts(await client.NodeMetricsAsync(Node, Timeframe, CancellationToken.None), node: true);
        if (SubTab == StorageTab) await RefreshStorageAsync(client, all || _listsStale);
        if (SubTab == DisksTab) await RefreshDisksAsync(client, all || _listsStale);
        _listsStale = false;
        await RefreshAdminAsync(client, all);
        if (SubTab == FirewallTab) await Firewall.RefreshAsync(all);
        if (SubTab == CephTab) await Ceph.RefreshAsync(all);
    }

    IReadOnlyList<NetworkField> BuildFacts()
    {
        if (Session?.Resources.FirstOrDefault(r => r.Type == "node" && r.Node == Node) is not { } r) return [new("Status", Session?.Error ?? "Waiting for the connection…")];
        var guests = Session.Guests.Where(g => g.Node == Node && !g.IsTemplate).ToList();
        return
        [
            new("Status", r.Status == "online" && r.Uptime is > 0 ? $"online · up {PveGuestValues.Uptime(r.Uptime.Value)}" : r.Status ?? ""),
            new("CPU", $"{PveGuestValues.Percent(r.Cpu)} of {r.MaxCpu?.ToString(CultureInfo.CurrentCulture) ?? "?"} core(s)"),
            new("Memory", $"{PveGuestValues.Gib(r.Mem)} of {PveGuestValues.Gib(r.MaxMem)}"),
            new("Root disk", $"{PveGuestValues.Gib(r.Disk)} of {PveGuestValues.Gib(r.MaxDisk)}"),
            new("Guests", $"{guests.Count(g => g.Status == "running")} running of {guests.Count}"),
            .. AdminFacts(),
        ];
    }

    /// <summary>The cluster's network map, with this node selected.</summary>
    [RelayCommand]
    void NetworkMap() => Proxmox.OpenNetworkMap(ConnectionId, Node);

    /// <summary>The node's shell in the built-in terminal (termproxy).</summary>
    [RelayCommand]
    void Shell()
    {
        if (Session is { } s) Proxmox.OpenConsoleCommand.Execute(new PveRow(PveRowKind.Node, $"n:{ConnectionId}:{Node}") { Session = s, Node = Node, Name = Node });
    }
}
