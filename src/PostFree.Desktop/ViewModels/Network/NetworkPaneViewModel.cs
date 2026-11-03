using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Network;

namespace PostFree.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    /// <summary>The sidebar's Network pane; built (and its first snapshot taken) the first time the pane shows.</summary>
    public NetworkPaneViewModel NetworkPane => field ??= new(this);
}

/// <summary>
/// The sidebar's Network pane: a live status card (online, this computer's address and adapter, gateway, the public IP when a
/// Network tab already found it), entries for the Network tabs (the registry's Tools > Network commands), and the devices of the
/// last scan grouped by kind; a device opens Devices &amp; map with it selected.
/// </summary>
public sealed partial class NetworkPaneViewModel : ObservableObject
{
    readonly MainViewModel _main;
    readonly HashSet<string> _collapsed = [];

    public NetworkPaneViewModel(MainViewModel main)
    {
        _main = main;
        Entries = [.. main.Commands.Where(c => c.Path.StartsWith("Tools/Network/", StringComparison.Ordinal))];
        _ = RefreshAsync();
    }

    public NetworkJob Load { get; } = new();
    public IReadOnlyList<ShellCommand> Entries { get; }

    [ObservableProperty] public partial bool IsOnline { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "Checking…";
    [ObservableProperty] public partial string Address { get; private set; } = "–";
    [ObservableProperty] public partial string Adapter { get; private set; } = "–";
    [ObservableProperty] public partial string AdapterIcon { get; private set; } = "Connector";
    [ObservableProperty] public partial string Gateway { get; private set; } = "–";
    [ObservableProperty] public partial string? PublicIp { get; private set; }

    /// <summary>Group headers (<see cref="PaneGroup"/>, one per device kind) each followed by its <see cref="DeviceRow"/>s.</summary>
    [ObservableProperty] public partial ObservableCollection<object> Devices { get; private set; } = [];
    [ObservableProperty] public partial bool HasScan { get; private set; }
    [ObservableProperty] public partial string DeviceCount { get; private set; } = "";

    [RelayCommand]
    Task Refresh() => RefreshAsync();

    Task RefreshAsync() => Load.RunAsync(async ct =>
    {
        var s = await NetworkInfo.SnapshotAsync(ct); // on the pool
        var primary = NetworkOverviewTabViewModel.PrimaryIn(s);
        IsOnline = NetworkOverviewTabViewModel.IsOnlineIn(s);
        Status = IsOnline ? "Online" : "Offline";
        Address = primary?.Addresses.FirstOrDefault(a => !a.IsIPv6 && a.Scope is not ("Loopback" or "LinkLocal" or "Apipa"))?.Address
            ?? primary?.Addresses.FirstOrDefault()?.Address ?? "–";
        Adapter = primary is null ? "–" : primary.WifiSsid is { } ssid ? $"{primary.Name} · {ssid}" : primary.Name;
        AdapterIcon = primary is null ? "Connector" : Network.Icon(primary.Kind);
        Gateway = s.DefaultGateway ?? "–";
        PublicIp = KnownPublicIp();
    });

    /// <summary>A public address an open Network tab already looked up (the pane never asks an outside service itself).</summary>
    string? KnownPublicIp() =>
        _main.Workspace?.Tabs.Select(t => t switch
        {
            NetworkOverviewTabViewModel o => o.PublicIp,
            NetworkTroubleshootTabViewModel tr => tr.Connectivity?.PublicIPv4 ?? tr.Connectivity?.PublicIPv6,
            _ => null,
        }).FirstOrDefault(ip => ip is not null) ?? PublicIp;

    /// <summary>The pane is showing: follow the shared last scan (and catch up on one finished while it was hidden).</summary>
    public void Attach()
    {
        NetworkDevicesTabViewModel.LastScanChanged -= FillDevices;
        NetworkDevicesTabViewModel.LastScanChanged += FillDevices;
        FillDevices();
        TrafficSampler.Shared.Sampled -= OnSampled;
        TrafficSampler.Shared.Sampled += OnSampled;
        _sampling ??= TrafficSampler.Shared.Subscribe();
    }

    /// <summary>The pane is hidden: no static event keeps it (and the shell) alive, and traffic sampling stops unless a tab watches.</summary>
    public void Detach()
    {
        NetworkDevicesTabViewModel.LastScanChanged -= FillDevices;
        TrafficSampler.Shared.Sampled -= OnSampled;
        _sampling?.Dispose();
        _sampling = null;
    }

    // ---- traffic, and a host to check ----

    IDisposable? _sampling;

    [ObservableProperty] public partial string Traffic { get; private set; } = "";
    [ObservableProperty] public partial double[] TrafficIn { get; private set; } = [];
    [ObservableProperty] public partial double[] TrafficOut { get; private set; } = [];
    [ObservableProperty] public partial double TrafficMax { get; private set; } = 1;
    /// <summary>The quick box: Enter pings it in Ping &amp; ports.</summary>
    [ObservableProperty] public partial string Host { get; set; } = "";

    void OnSampled()
    {
        var t = TrafficSampler.Shared.Total;
        Traffic = $"↓ {TrafficSampler.Rate(t.In)}  ↑ {TrafficSampler.Rate(t.Out)}";
        (TrafficIn, TrafficOut) = (t.InValues(), t.OutValues());
        TrafficMax = Math.Max(1, Math.Max(TrafficIn.DefaultIfEmpty().Max(), TrafficOut.DefaultIfEmpty().Max()));
    }

    [RelayCommand]
    void PingHost()
    {
        if (_main.Workspace is { } ws && Host.Trim().Length > 0) NetworkHosts.OpenAndRun(ws, Host, t => t.PingCommand.Execute(null));
    }

    [RelayCommand]
    void ConnectHost()
    {
        if (_main.Workspace is { } ws && Host.Trim().Length > 0) NetworkHosts.OpenAndRun(ws, Host, t => t.ConnectCommand.Execute(null));
    }

    void FillDevices()
    {
        var scan = NetworkDevicesTabViewModel.LastScan;
        HasScan = scan is not null;
        DeviceCount = scan is null ? "" : WorkspaceHomeViewModel.Plural(scan.Count, "device");
        Devices = PaneGroup.Flatten((scan ?? [])
            .GroupBy(d => d.Kind)
            .OrderBy(g => g.Key)
            .Select(g => new PaneGroup(Network.KindName(g.Key), Network.Icon(g.Key),
                [.. g.OrderBy(d => Network.SortKey(d.IpAddress)).ThenBy(d => d.IpAddress, StringComparer.Ordinal).Select(d => new DeviceRow(d))],
                !_collapsed.Contains(Network.KindName(g.Key))) { Tag = g.Key }));
    }

    [RelayCommand]
    void Toggle(PaneGroup? group)
    {
        if (group is null) return;
        group.Toggle(Devices);
        if (group.IsExpanded) _collapsed.Remove(group.Name);
        else _collapsed.Add(group.Name);
    }

    /// <summary>A Network tab entry (a Tools > Network command).</summary>
    [RelayCommand]
    void Open(ShellCommand? entry) => entry?.Command?.Execute(entry.Parameter);

    /// <summary>Devices &amp; map with <paramref name="row"/> selected.</summary>
    [RelayCommand]
    void OpenDevice(DeviceRow? row)
    {
        if (row is not null && _main.Workspace?.OpenNetwork(w => new NetworkDevicesTabViewModel(w)) is { } tab) tab.Reveal(row.Ip);
    }

    /// <summary>Devices &amp; map, scanning (unless it already is).</summary>
    [RelayCommand]
    void Scan()
    {
        if (_main.Workspace?.OpenNetwork(w => new NetworkDevicesTabViewModel(w)) is { ScanJob.IsBusy: false } tab) _ = tab.ScanCommand.ExecuteAsync(null);
    }
}
