using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Network;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Devices and map: scans the LAN (devices appear as they are found, in batches), filters and exports them, and builds the
/// network map (with traceroute hops when asked). Selecting a device in the list or on the map is one selection
/// (<see cref="Selected"/> / <see cref="SelectedNodeId"/>). The last scan is shared with the VLANs tab through <see cref="LastScan"/>.
/// </summary>
public sealed partial class NetworkDevicesTabViewModel : NetworkTabViewModel
{
    public const string TraceTarget = "1.1.1.1";

    static readonly JsonSerializerOptions ExportJson = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    /// <summary>The devices of the last finished scan (any workspace), for the VLANs tab; <see cref="LastScanChanged"/> after each scan.</summary>
    public static IReadOnlyList<LanDevice>? LastScan { get; private set; }
    public static event Action? LastScanChanged;

    readonly Dictionary<string, DeviceRow> _byIp = [];
    readonly List<DeviceRow> _all = [];
    readonly Dictionary<string, string> _nodeToIp = [], _ipToNode = [];
    IReadOnlyList<TraceHop>? _hops;
    bool _syncing;

    public NetworkDevicesTabViewModel(WorkspaceViewModel owner) : base(owner, "Devices & map")
    {
        ScanJob = NewJob();
        PortsJob = NewJob();
        Kinds = [new("All kinds", null), .. Enum.GetValues<DeviceKind>().Select(k => new KindChoice(Network.KindName(k), k))];
        SelectedKind = Kinds[0];
        Subnets.Add(SelectedSubnet = new("All local subnets", null, false));
        Subnets.Add(new("Custom range…", null, true));
        _ = LoadSubnetsAsync();
    }

    public override string Icon => "Organization24";

    public NetworkJob ScanJob { get; }
    public NetworkJob PortsJob { get; }

    public ObservableCollection<SubnetChoice> Subnets { get; } = [];
    public IReadOnlyList<KindChoice> Kinds { get; }
    public ObservableCollection<DeviceRow> Devices { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustom))]
    public partial SubnetChoice? SelectedSubnet { get; set; }
    public bool IsCustom => SelectedSubnet?.IsCustom == true;
    [ObservableProperty] public partial string CustomSubnet { get; set; } = "";

    [ObservableProperty] public partial KindChoice? SelectedKind { get; set; }
    [ObservableProperty] public partial string Search { get; set; } = "";
    partial void OnSelectedKindChanged(KindChoice? value) => Filter();
    partial void OnSearchChanged(string value) => Filter();

    [ObservableProperty] public partial bool ShowMap { get; set; }
    [ObservableProperty] public partial bool TraceInternet { get; set; } = true;
    [ObservableProperty] public partial NetworkMap? Map { get; private set; }
    /// <summary>The map nodes of the devices the search and kind filter let through; null when nothing is filtered.</summary>
    [ObservableProperty] public partial IReadOnlySet<string>? MapMatches { get; private set; }
    /// <summary>The kinds found by the scan with their counts, most first: the map's legend and kind filter.</summary>
    public ObservableCollection<KindCount> Legend { get; } = [];

    [ObservableProperty] public partial double Progress { get; private set; }
    [ObservableProperty] public partial string ProgressText { get; private set; } = "";
    [ObservableProperty] public partial string Status { get; private set; } = "";
    [ObservableProperty] public partial bool HasScanned { get; private set; }

    [ObservableProperty] public partial DeviceRow? Selected { get; set; }
    /// <summary>The map's selection: a node id (a device's, the router's, a segment's or a hop's).</summary>
    [ObservableProperty] public partial string? SelectedNodeId { get; set; }

    partial void OnSelectedChanged(DeviceRow? value)
    {
        if (_syncing) return;
        _syncing = true;
        SelectedNodeId = value is not null && _ipToNode.TryGetValue(value.Ip, out var id) ? id : null;
        _syncing = false;
    }

    partial void OnSelectedNodeIdChanged(string? value)
    {
        if (_syncing) return;
        _syncing = true;
        Selected = value is not null && _nodeToIp.TryGetValue(value, out var ip) ? _byIp.GetValueOrDefault(ip) : null;
        _syncing = false;
    }

    async Task LoadSubnetsAsync()
    {
        var local = await Task.Run(LanScanner.LocalSubnets);
        for (var i = 0; i < local.Count; i++) Subnets.Insert(1 + i, new($"{local[i].Subnet} · {local[i].Interface}", local[i].Subnet, false));
        // The inventory's networks (other VLANs, other sites) that aren't local: scanned through the router.
        await Owner.Infra.WhenIdle;
        var inventory = InventorySubnets().Where(n => !local.Any(l => l.Subnet == n.Subnet)).ToList();
        if (inventory.Count == 0) return;
        var at = 1 + local.Count;
        Subnets.Insert(at++, new("Local and inventory networks", null, false, WithInventory: true));
        foreach (var (subnet, name) in inventory) Subnets.Insert(at++, new($"{subnet} · {name} (inventory)", subnet, false));
    }

    /// <summary>The inventory's IPv4 networks small enough to scan (at most 4096 addresses), normalised ("192.168.30.0/24").</summary>
    IEnumerable<(string Subnet, string Name)> InventorySubnets() =>
        Owner.Infra.Inventory.Items.OfType<PostFree.Core.Infra.NetworkItem>()
            .Select(n => (Net: System.Net.IPNetwork.TryParse(n.Subnet?.Trim(), out var net) ? net : (System.Net.IPNetwork?)null, n.Name))
            .Where(n => n.Net is { BaseAddress.AddressFamily: System.Net.Sockets.AddressFamily.InterNetwork, PrefixLength: >= 20 })
            .Select(n => (n.Net!.Value.ToString(), n.Name))
            .DistinctBy(n => n.Item1);

    [RelayCommand]
    Task Scan() => ScanJob.RunAsync(async ct =>
    {
        (IReadOnlyList<string>? subnets, IReadOnlyList<string>? also) = SelectedSubnet switch
        {
            { IsCustom: true } when CustomSubnet.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } custom => (custom, null),
            { IsCustom: true } => throw new ArgumentException("Enter subnets (192.168.1.0/24) or ranges (192.168.1.10-192.168.1.50), separated by commas."),
            { Subnet: { } s } => ([s], null),
            { WithInventory: true } => (null, [.. InventorySubnets().Select(n => n.Subnet)]),
            _ => ((IReadOnlyList<string>?)null, (IReadOnlyList<string>?)null),
        };
        _byIp.Clear();
        _all.Clear();
        Devices.Clear();
        Progress = 0;
        ProgressText = "Starting…";
        Status = "";
        HasScanned = true;
        var trace = TraceInternet ? Task.Run(() => Traceroute.RunAsync(TraceTarget, ct: ct), ct) : null;
        var snapshot = Task.Run(() => NetworkInfo.SnapshotAsync(ct), ct);
        var progress = new UiBatch<LanScanProgress>(Apply, ct);
        var devices = await Task.Run(() => LanScanner.ScanAsync(new LanScanOptions(Subnets: subnets, AlsoScan: also), progress, ct), ct);
        progress.Flush();
        foreach (var d in devices) Upsert(d);
        Progress = 1;
        ProgressText = WorkspaceHomeViewModel.Plural(devices.Count, "device");
        LastScan = devices;
        LastScanChanged?.Invoke();

        Status = trace is null ? "Building the map…" : $"Tracing the route to {TraceTarget}…";
        _hops = trace is null ? null : await trace;
        await BuildMapAsync(await snapshot, devices, ct);
        Status = "";
    });

    void Apply(List<LanScanProgress> batch)
    {
        foreach (var p in batch)
            if (p.Device is { } d) Upsert(d);
        var last = batch[^1];
        Progress = last.Total > 0 ? (double)last.Scanned / last.Total : 0;
        ProgressText = $"{last.Scanned} / {last.Total} · {WorkspaceHomeViewModel.Plural(_all.Count, "device")}";
    }

    async Task BuildMapAsync(NetworkSnapshot snapshot, IReadOnlyList<LanDevice> devices, CancellationToken ct)
    {
        var (hops, known) = (_hops, Owner.Infra.KnownVlans());
        var map = await Task.Run(async () =>
        {
            var vlans = await VlanDetector.DetectAsync(snapshot, devices, known, ct);
            return NetworkMapBuilder.Build(snapshot, devices, hops, vlans);
        }, ct);
        _nodeToIp.Clear();
        _ipToNode.Clear();
        foreach (var node in map.Nodes)
            if (IpOf(node) is { } ip)
            {
                _nodeToIp[node.Id] = ip;
                _ipToNode.TryAdd(ip, node.Id);
            }
        Map = map;
        OnSelectedChanged(Selected); // the selected device's node in the new map
        Legend.Clear();
        foreach (var g in _all.GroupBy(r => r.Model.Kind).OrderByDescending(g => g.Count()).ThenBy(g => g.Key))
            Legend.Add(new KindCount(Kinds.First(k => k.Kind == g.Key), g.Count(), Network.Icon(g.Key)));
        FilterMap();
    }

    /// <summary>The device a map node stands for. NetworkMapBuilder ids are "router:&lt;ip&gt;", "dev:&lt;ip&gt;" or "dev:&lt;mac&gt;"
    /// (a MAC keeps a device's node when its address changes).</summary>
    string? IpOf(MapNode node)
    {
        if (node.Kind is not (MapNodeKind.Device or MapNodeKind.ThisComputer or MapNodeKind.Router)) return null;
        if (_byIp.ContainsKey(node.Id)) return node.Id;
        var colon = node.Id.IndexOf(':');
        if (colon < 0) return null;
        var key = node.Id[(colon + 1)..];
        if (_byIp.ContainsKey(key)) return key;
        foreach (var row in _byIp.Values)
            if (string.Equals(row.Model.Mac, key, StringComparison.OrdinalIgnoreCase)) return row.Ip;
        return null;
    }

    void Upsert(LanDevice device)
    {
        var row = new DeviceRow(device);
        if (_byIp.TryGetValue(device.IpAddress, out var old))
        {
            _all[_all.IndexOf(old)] = row;
            var shown = Devices.IndexOf(old);
            if (shown >= 0) Devices[shown] = row;
            if (Selected == old)
            {
                _syncing = true;
                Selected = row;
                _syncing = false;
            }
        }
        else
        {
            _all.Add(row);
            if (Matches(row)) Devices.Add(row);
        }
        _byIp[device.IpAddress] = row;
    }

    bool Matches(DeviceRow row) =>
        (SelectedKind?.Kind is not { } kind || row.Model.Kind == kind)
        && (Search.Trim() is not { Length: > 0 } q || row.SearchText.Contains(q, StringComparison.OrdinalIgnoreCase));

    void Filter()
    {
        var selected = Selected;
        Devices.Clear();
        foreach (var row in _all)
            if (Matches(row)) Devices.Add(row);
        if (selected is not null && Devices.Contains(selected)) Selected = selected; // the list dropped it while refilling
        FilterMap();
    }

    void FilterMap()
    {
        MapMatches = SelectedKind?.Kind is null && Search.Trim().Length == 0 ? null
            : Devices.Select(d => _ipToNode.GetValueOrDefault(d.Ip)).OfType<string>().ToHashSet();
        foreach (var item in Legend) item.IsActive = item.Choice == SelectedKind;
    }

    /// <summary>A legend chip: show only that kind, or everything again when it already is.</summary>
    [RelayCommand]
    void ToggleKind(KindChoice? choice) => SelectedKind = choice is null || choice == SelectedKind ? Kinds[0] : choice;

    /// <summary>The devices shown (search and kind filter applied) into the workspace's infrastructure inventory.</summary>
    [RelayCommand]
    async Task AddToInventory()
    {
        var source = Devices.Count == _all.Count ? "This scan" : "The filter";
        if (await Owner.Infra.ImportLanDevicesAsync([.. Devices.Select(d => d.Model)], source) > 0) Owner.OpenInfrastructure(InfraView.Home);
    }

    /// <summary>Double-click on the map: a port check of that device.</summary>
    [RelayCommand]
    Task ActivateNode(string? id) => id is not null && _nodeToIp.TryGetValue(id, out var ip) && _byIp.TryGetValue(ip, out var row) ? CheckPorts(row) : Task.CompletedTask;

    /// <summary>The device in Ping &amp; ports.</summary>
    [RelayCommand]
    void Diagnose(DeviceRow? row)
    {
        if (row is null) return;
        Owner.OpenNetwork(w => new NetworkHostTabViewModel(w)).Host = row.Ip;
    }

    [RelayCommand]
    Task CheckPorts(DeviceRow? row) => row is null ? Task.CompletedTask : PortsJob.RunAsync(async ct =>
    {
        Selected = row;
        Status = $"Checking the ports of {row.Ip}…";
        var options = new LanScanOptions(Subnets: [row.Ip + "/32"], Ports: LanScanner.DefaultPorts, UseMdns: false, UseSsdp: false);
        var found = await Task.Run(() => LanScanner.ScanAsync(options, null, ct), ct);
        if (found.FirstOrDefault(d => d.IpAddress == row.Ip) is { } device)
        {
            Upsert(device);
            Status = device.OpenPorts.Count == 0 ? $"{row.Ip}: no open ports among the {LanScanner.DefaultPorts.Count} checked."
                : $"{row.Ip}: open ports {string.Join(", ", device.OpenPorts)}.";
        }
        else Status = $"{row.Ip} did not answer.";
    });

    [RelayCommand]
    async Task Export(string format)
    {
        var devices = _all.Select(r => r.Model).ToList();
        var csv = format == "csv";
        if (await Ui.PickSaveFileAsync("Export devices", csv ? "devices.csv" : "devices.json", csv ? "CSV (*.csv)|*.csv" : "JSON (*.json)|*.json") is not { } path) return;
        try { await Task.Run(() => File.WriteAllText(path, csv ? Csv(devices) : JsonSerializer.Serialize(devices, ExportJson))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Ui.NotifyError("Export failed", ex.Message);
        }
    }

    internal static string Csv(IEnumerable<LanDevice> devices)
    {
        static string Cell(string? v) => v is null ? "" : v.AsSpan().IndexOfAny(",\"\n") >= 0 ? $"\"{v.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : v;
        var b = new StringBuilder("IP address,Name,Kind,MAC,Vendor,Open ports,RTT (ms),Sources,Interface,VLAN\n");
        foreach (var d in devices)
            b.AppendJoin(',', Cell(d.IpAddress), Cell(d.HostName), Cell(d.Kind.ToString()), Cell(d.Mac), Cell(d.Vendor), Cell(string.Join(' ', d.OpenPorts)),
                Cell(d.RttMs?.ToString("0.0", CultureInfo.InvariantCulture)), Cell(string.Join(' ', d.Sources)), Cell(d.Interface),
                Cell(d.VlanId?.ToString(CultureInfo.InvariantCulture))).Append('\n');
        return b.ToString();
    }
}

public sealed record SubnetChoice(string Label, string? Subnet, bool IsCustom, bool WithInventory = false)
{
    public override string ToString() => Label;
}

public sealed record KindChoice(string Label, DeviceKind? Kind)
{
    public override string ToString() => Label;
}

/// <summary>A kind in the map's legend: how many devices of it the scan found; <see cref="IsActive"/> when it is the filter.</summary>
public sealed partial class KindCount(KindChoice choice, int count, string icon) : ObservableObject
{
    public KindChoice Choice { get; } = choice;
    public DeviceKind Kind => Choice.Kind ?? DeviceKind.Unknown;
    public int Count { get; } = count;
    public string Icon { get; } = icon;
    [ObservableProperty] public partial bool IsActive { get; set; }
}

/// <summary>A found device as a list row, and its details as copyable fields.</summary>
public sealed class DeviceRow(LanDevice model)
{
    public LanDevice Model { get; } = model;
    public string Ip => Model.IpAddress;
    public string Name => Model.HostName ?? Model.Vendor ?? Model.IpAddress;
    /// <summary>For rows that show the IP beside it: the name, else what the device is ("Camera"), never the IP twice.</summary>
    public string Label => Model.HostName ?? Model.Vendor ?? (Model.Kind == DeviceKind.Unknown ? "Unknown device" : Kind);
    public string Icon => Network.Icon(Model.Kind);
    public string Kind => Network.KindName(Model.Kind);
    public string Mac => Model.Mac ?? "";
    public string Vendor => Model.Vendor ?? "";
    public string Ports => string.Join(", ", Model.OpenPorts);
    public string Rtt => Network.Ms(Model.RttMs);
    public string Sources => string.Join(", ", Model.Sources);
    public string? Badge => Model.IsSelf ? "This computer" : Model.IsGateway ? "Gateway" : null;
    public string SearchText => $"{Name} {Ip} {Mac} {Vendor} {Kind} {Ports}";

    public IReadOnlyList<NetworkField> Fields => field ??= Build();

    List<NetworkField> Build()
    {
        List<NetworkField> f = [new("IP address", Ip)];
        void Add(string label, string? value) { if (!string.IsNullOrEmpty(value)) f.Add(new(label, value)); }
        Add("Name", Model.HostName);
        Add("Kind", Kind);
        Add("MAC", Model.Mac);
        Add("Vendor", Model.Vendor);
        Add("Open ports", Ports);
        Add("Response time", Model.RttMs is null ? null : Rtt);
        Add("Seen by", Sources);
        Add("Interface", Model.Interface);
        Add("VLAN", Model.VlanId?.ToString(CultureInfo.CurrentCulture));
        Add("Services", string.Join(", ", Model.Services));
        Add("Last seen", Model.LastSeen.ToLocalTime().ToString("T", CultureInfo.CurrentCulture));
        return f;
    }
}
