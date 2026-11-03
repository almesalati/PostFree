using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Network;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Network home: where the network tools start. This computer's status (online, address, adapter, gateway, DNS) with live traffic,
/// a host box (ping it, open a TCP console, scan its ports, check its certificate, add it to the Host monitor) with recent hosts,
/// a tile per network tool and the last scan's device count.
/// </summary>
public sealed partial class NetworkHomeTabViewModel : NetworkTabViewModel
{
    readonly IDisposable _sampling;

    public NetworkHomeTabViewModel(WorkspaceViewModel owner, IReadOnlyList<ShellCommand> tools) : base(owner, "Network")
    {
        Tools = [.. tools.Where(t => t.Parameter is not MainViewModel.NetworkTool.Home).Select(t => new NetworkToolTile(t, Describe(t.Parameter)))];
        StatusJob = NewJob();
        RecentHosts = [.. AppSettings.Current?.RecentHosts ?? []];
        TrafficSampler.Shared.Sampled += OnSampled;
        _sampling = TrafficSampler.Shared.Subscribe();
        var last = NetworkDevicesTabViewModel.LastScan;
        Devices = last is null ? "No scan yet" : $"{last.Count} devices in the last scan";
        _ = Refresh();
    }

    public override string Icon => "Home24";

    public IReadOnlyList<NetworkToolTile> Tools { get; }
    public NetworkJob StatusJob { get; }

    [ObservableProperty] public partial bool IsOnline { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "Checking…";
    [ObservableProperty] public partial IReadOnlyList<NetworkField> Fields { get; private set; } = [];
    [ObservableProperty] public partial string Devices { get; private set; } = "";

    [RelayCommand]
    Task Refresh() => StatusJob.RunAsync(async ct =>
    {
        var s = await NetworkInfo.SnapshotAsync(ct);
        var primary = NetworkOverviewTabViewModel.PrimaryIn(s);
        IsOnline = NetworkOverviewTabViewModel.IsOnlineIn(s);
        Status = IsOnline ? "Online" : "Offline";
        var ip = primary?.Addresses.FirstOrDefault(a => !a.IsIPv6 && a.Scope is not ("Loopback" or "LinkLocal" or "Apipa"))?.Address ?? primary?.Addresses.FirstOrDefault()?.Address;
        Fields =
        [
            new("IP address", ip ?? "–"),
            new("Adapter", primary is null ? "–" : primary.WifiSsid is { } ssid ? $"{primary.Name} · {ssid}" : primary.Name),
            new("Gateway", s.DefaultGateway ?? "–"),
            new("DNS", primary is null || primary.DnsServers.Count == 0 ? "–" : string.Join(", ", primary.DnsServers.Take(3))),
            new("Adapters up", s.Adapters.Count(a => a.IsUp && a.Kind != AdapterKind.Loopback).ToString(System.Globalization.CultureInfo.CurrentCulture)),
        ];
    });

    // ---- traffic ----

    [ObservableProperty] public partial double[] TrafficIn { get; private set; } = [];
    [ObservableProperty] public partial double[] TrafficOut { get; private set; } = [];
    [ObservableProperty] public partial double TrafficMax { get; private set; } = 1;
    [ObservableProperty] public partial string TrafficText { get; private set; } = "";

    void OnSampled()
    {
        var t = TrafficSampler.Shared.Total;
        (TrafficIn, TrafficOut) = (t.InValues(), t.OutValues());
        TrafficMax = Math.Max(1, Math.Max(TrafficIn.DefaultIfEmpty().Max(), TrafficOut.DefaultIfEmpty().Max()));
        TrafficText = $"↓ {TrafficSampler.Rate(t.In)} · ↑ {TrafficSampler.Rate(t.Out)}";
    }

    // ---- a host ----

    [ObservableProperty] public partial string Host { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<string> RecentHosts { get; private set; } = [];

    [RelayCommand] void Ping() => OnHost(t => t.PingCommand.Execute(null));
    [RelayCommand] void Connect() => OnHost(t => t.ConnectCommand.Execute(null));
    [RelayCommand] void Ports() => OnHost(t => t.ScanCommand.Execute(null));
    [RelayCommand] void Tls() => OnHost(t => t.TlsCommand.Execute(null));
    [RelayCommand] void CheckAll() => OnHost(t => t.CheckAllCommand.Execute(null));

    [RelayCommand]
    void Monitor()
    {
        if (Host.Trim() is not { Length: > 0 } host) return;
        NetworkHosts.Remember(host);
        var tab = Owner.OpenNetwork(w => new NetworkMonitorTabViewModel(w));
        tab.Add(host);
        tab.CheckNowCommand.Execute(null);
    }

    [RelayCommand] void UseRecent(string? host) { if (host is not null) Host = host; }

    void OnHost(Action<NetworkHostTabViewModel> run)
    {
        if (Host.Trim() is not { Length: > 0 } host) return;
        NetworkHosts.OpenAndRun(Owner, host, run);
        RecentHosts = [.. AppSettings.Current?.RecentHosts ?? []];
    }

    [RelayCommand] static void OpenTool(NetworkToolTile? tile) => tile?.Command.Command?.Execute(tile.Command.Parameter);

    static string Describe(object? tool) => tool switch
    {
        MainViewModel.NetworkTool.Overview => "Adapters, addresses, gateway, DNS, Wi-Fi, VLAN and VPN of this computer.",
        MainViewModel.NetworkTool.Troubleshoot => "A layered diagnosis in plain words, with fixes; latency, loss and public IPs.",
        MainViewModel.NetworkTool.Devices => "Scan the LAN for devices and see them on an interactive map.",
        MainViewModel.NetworkTool.Vlans => "Tagged VLANs and untagged, virtual, bridge and VPN segments.",
        MainViewModel.NetworkTool.Dns => "DNS records, a resolver benchmark, whois, traceroute and MTR.",
        MainViewModel.NetworkTool.Host => "Ping, a telnet-style TCP console, port scans and TLS checks of one host.",
        MainViewModel.NetworkTool.Monitor => "Many hosts at once: up/down, latency, ports and certificates, continuously.",
        MainViewModel.NetworkTool.Traffic => "Live throughput per adapter with charts, and this computer's connections.",
        _ => "",
    };

    public override void OnClosed()
    {
        TrafficSampler.Shared.Sampled -= OnSampled;
        _sampling.Dispose();
        base.OnClosed();
    }
}

/// <summary>A network tool on the home tab: its command (title, icon) and what it does.</summary>
public sealed record NetworkToolTile(ShellCommand Command, string Description)
{
    public string Title => Command.Title;
    public string? Icon => Command.Icon;
}

/// <summary>Hosts typed into the network tools: remembered (most recent first) and opened in Ping &amp; ports.</summary>
public static class NetworkHosts
{
    const int Max = 15;

    public static void Remember(string host)
    {
        if (AppSettings.Current is not { } settings || host.Trim() is not { Length: > 0 } h) return;
        if (settings.RecentHosts.FirstOrDefault() == h) return;
        settings.RecentHosts.RemoveAll(x => x.Equals(h, StringComparison.OrdinalIgnoreCase));
        settings.RecentHosts.Insert(0, h);
        if (settings.RecentHosts.Count > Max) settings.RecentHosts.RemoveRange(Max, settings.RecentHosts.Count - Max);
        settings.Save();
    }

    /// <summary>Ping &amp; ports with <paramref name="host"/> in its box, then <paramref name="run"/> (ping, connect, scan…).</summary>
    public static NetworkHostTabViewModel OpenAndRun(WorkspaceViewModel ws, string host, Action<NetworkHostTabViewModel> run)
    {
        Remember(host);
        var tab = ws.OpenNetwork(w => new NetworkHostTabViewModel(w));
        tab.Host = host.Trim();
        run(tab);
        return tab;
    }
}
