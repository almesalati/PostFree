using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Network;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Network overview: every adapter as a card, a header summary, filters, copy, refresh (optionally every 5 s) and an inline
/// quick connectivity check. A refresh whose snapshot reads the same as the shown one (counters aside) keeps the cards.
/// </summary>
public sealed partial class NetworkOverviewTabViewModel : NetworkTabViewModel
{
    static readonly TimeSpan AutoRefreshInterval = TimeSpan.FromSeconds(5);

    List<AdapterCard> _all = [];
    string _shownText = "";
    IDisposable? _timer;
    readonly IDisposable _sampling;

    void OnSampled()
    {
        var live = TrafficSampler.Shared.Adapters.ToDictionary(a => a.Id);
        foreach (var card in Adapters)
            if (live.TryGetValue(card.Model.Id, out var a)) card.Live.Update(a);
    }

    public NetworkOverviewTabViewModel(WorkspaceViewModel owner) : base(owner, "Network")
    {
        Load = NewJob();
        Check = NewJob();
        TrafficSampler.Shared.Sampled += OnSampled;
        _sampling = TrafficSampler.Shared.Subscribe();
        _ = RefreshAsync();
    }

    public override string Icon => "NetworkCheck24";

    public NetworkJob Load { get; }
    public NetworkJob Check { get; }

    public ObservableCollection<AdapterCard> Adapters { get; } = [];
    public ObservableCollection<CheckRow> Checks { get; } = [];

    [ObservableProperty] public partial NetworkSnapshot? Snapshot { get; private set; }
    [ObservableProperty] public partial string HostName { get; private set; } = "";
    [ObservableProperty] public partial bool IsOnline { get; private set; }
    [ObservableProperty] public partial string? PublicIp { get; private set; }
    [ObservableProperty] public partial string? ActiveVpn { get; private set; }
    [ObservableProperty] public partial string Updated { get; private set; } = "";
    [ObservableProperty] public partial string? CheckSummary { get; private set; }
    /// <summary>"3 of 6 adapters" when filters hide some.</summary>
    [ObservableProperty] public partial string Shown { get; private set; } = "";

    [ObservableProperty] public partial bool ShowDown { get; set; }
    [ObservableProperty] public partial bool ShowVirtual { get; set; }
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial bool AutoRefresh { get; set; }

    partial void OnShowDownChanged(bool value) => Filter();
    partial void OnShowVirtualChanged(bool value) => Filter();
    partial void OnSearchChanged(string value) => Filter();

    partial void OnAutoRefreshChanged(bool value)
    {
        _timer?.Dispose();
        _timer = value ? Ui.StartTimer(AutoRefreshInterval, () => { if (!Load.IsBusy) _ = RefreshAsync(); }, UiPriority.Background) : null;
    }

    [RelayCommand]
    Task Refresh() => RefreshAsync();

    Task RefreshAsync() => Load.RunAsync(async ct =>
    {
        var snapshot = await Task.Run(() => NetworkInfo.SnapshotAsync(ct), ct);
        var (text, cards) = await Task.Run(() => (Describe(snapshot, counters: false), snapshot.Adapters.Select(a => new AdapterCard(a)).ToList()), ct);
        Snapshot = snapshot;
        Updated = "Updated " + snapshot.TakenAt.ToLocalTime().ToString("T", CultureInfo.CurrentCulture);
        if (text == _shownText) return; // same configuration: keep the cards (and their containers)
        _shownText = text;
        _all = cards;
        HostName = snapshot.DomainName is { Length: > 0 } d ? $"{snapshot.HostName}.{d}" : snapshot.HostName;
        IsOnline = IsOnlineIn(snapshot);
        ActiveVpn = snapshot.Adapters.FirstOrDefault(a => a is { IsVpn: true, IsUp: true }) is { } vpn ? vpn.VpnProduct ?? vpn.Name : null;
        Filter();
    });

    void Filter()
    {
        var query = Search.Trim();
        Adapters.Clear();
        foreach (var card in _all)
            if ((ShowDown || card.Model.IsUp)
                && (ShowVirtual || card.Model.Kind is not (AdapterKind.Virtual or AdapterKind.Loopback))
                && (query.Length == 0 || card.SearchText.Contains(query, StringComparison.OrdinalIgnoreCase)))
                Adapters.Add(card);
        Shown = Adapters.Count == _all.Count ? AdapterCount(_all.Count) : $"{Adapters.Count} of {AdapterCount(_all.Count)}";
        OnSampled(); // new cards show the traffic so far at once
    }

    static string AdapterCount(int n) => WorkspaceHomeViewModel.Plural(n, "adapter");

    /// <summary>Online: an up, non-loopback adapter carries the default route or has a gateway (also the sidebar's Network pane).</summary>
    internal static bool IsOnlineIn(NetworkSnapshot s) =>
        s.Adapters.Any(a => a is { IsUp: true, Kind: not AdapterKind.Loopback } && (a.IsDefaultRoute || a.Gateways.Count > 0));

    /// <summary>The adapter the traffic leaves through: the default route's, else the first up one with a gateway.</summary>
    internal static AdapterInfo? PrimaryIn(NetworkSnapshot s) =>
        s.Adapters.FirstOrDefault(a => a is { IsUp: true, IsDefaultRoute: true })
        ?? s.Adapters.FirstOrDefault(a => a is { IsUp: true, Kind: not AdapterKind.Loopback } && a.Gateways.Count > 0);

    [RelayCommand]
    Task CopyAll() => Snapshot is { } s ? Ui.CopyTextAsync(Describe(s, counters: true)) : Task.CompletedTask;

    [RelayCommand]
    Task QuickCheck() => Check.RunAsync(async ct =>
    {
        Checks.Clear();
        CheckSummary = null;
        var progress = new UiBatch<CheckResult>(batch => { foreach (var r in batch) CheckRow.Upsert(Checks, r); }, ct);
        var report = await Task.Run(() => ConnectivityCheck.RunAsync(new ConnectivityOptions(), progress, ct), ct);
        progress.Flush();
        Checks.Clear();
        foreach (var c in report.Checks) Checks.Add(new(c));
        CheckSummary = report.Summary;
        PublicIp = report.PublicIPv4 ?? report.PublicIPv6 ?? PublicIp;
    });

    /// <summary>The snapshot as plain text ("Copy all"); without <paramref name="counters"/>, for change detection.</summary>
    internal static string Describe(NetworkSnapshot s, bool counters)
    {
        var b = new StringBuilder();
        b.Append("Host: ").AppendLine(s.DomainName is { Length: > 0 } d ? $"{s.HostName}.{d}" : s.HostName);
        if (s.DefaultGateway is { } gw) b.Append("Default gateway: ").AppendLine(gw);
        if (s.DnsServers.Count > 0) b.Append("DNS servers: ").AppendJoin(", ", s.DnsServers).AppendLine();
        if (s.ProxySummary is { } proxy) b.Append("Proxy: ").AppendLine(proxy);
        foreach (var a in s.Adapters)
        {
            var card = new AdapterCard(a);
            b.AppendLine().Append(a.Name).Append(" (").Append(card.KindText).Append(", ").Append(card.Status).AppendLine(")");
            if (a.Description.Length > 0) b.Append("  ").AppendLine(a.Description);
            foreach (var ip in card.Addresses) b.Append("  Address: ").Append(ip.Text).Append(" [").Append(ip.Scope).AppendLine("]");
            foreach (var f in card.Fields)
                if (counters || f.Label is not ("Sent" or "Received")) b.Append("  ").Append(f.Label).Append(": ").AppendLine(f.Value);
        }
        return b.ToString();
    }

    public override void OnClosed()
    {
        _timer?.Dispose();
        _timer = null;
        TrafficSampler.Shared.Sampled -= OnSampled;
        _sampling.Dispose();
        base.OnClosed();
    }
}

/// <summary>An adapter's card: its badges, addresses with scope badges, and the other values as copyable fields.</summary>
public sealed class AdapterCard
{
    public AdapterCard(AdapterInfo a)
    {
        Model = a;
        Addresses = [.. a.Addresses.Select(ip => new AddressRow(ip))];
        List<NetworkField> f = [];
        void Add(string label, string? value) { if (!string.IsNullOrEmpty(value)) f.Add(new(label, value)); }
        Add("Gateway", string.Join(", ", a.Gateways));
        Add("DNS servers", string.Join(", ", a.DnsServers));
        Add("DHCP server", string.Join(", ", a.DhcpServers));
        Add("DNS suffix", a.DnsSuffix);
        Add("MAC", a.Mac);
        Add("MTU", a.Mtu?.ToString(CultureInfo.CurrentCulture));
        Add("Speed", Network.Speed(a.SpeedBitsPerSecond));
        if (a.WifiSsid is { } ssid) Add("Wi-Fi", a.WifiSignalPercent is { } p ? $"{ssid} · {p} % signal" : ssid);
        Add("VLAN", a.VlanId?.ToString(CultureInfo.CurrentCulture));
        if (a.BytesSent > 0 || a.BytesReceived > 0)
        {
            Add("Sent", Network.Bytes(a.BytesSent));
            Add("Received", Network.Bytes(a.BytesReceived));
        }
        Fields = f;
        SearchText = $"{a.Name} {a.Description} {a.Mac} {a.WifiSsid} {a.VpnProduct} {string.Join(' ', a.Addresses.Select(x => x.Address))}";
    }

    public AdapterInfo Model { get; }
    public string Name => Model.Name;
    public string Description => Model.Description;
    public string Icon => Network.Icon(Model.Kind);
    public string KindText => Model.Kind switch { AdapterKind.Wifi => "Wi-Fi", AdapterKind.Vpn => "VPN", _ => Model.Kind.ToString() };
    public string Status => Model.IsUp ? "Up" : "Down";
    public bool IsUp => Model.IsUp;
    public bool IsDefaultRoute => Model.IsDefaultRoute;
    public string? VpnProduct => Model.IsVpn ? Model.VpnProduct ?? "VPN" : null;
    public string? VlanBadge => Model.VlanId is { } id ? $"VLAN {id}" : null;
    public IReadOnlyList<AddressRow> Addresses { get; }
    public IReadOnlyList<NetworkField> Fields { get; }
    public string SearchText { get; }
    /// <summary>Live throughput while the overview is open (<see cref="TrafficSampler"/>).</summary>
    public AdapterLive Live { get; } = new();
}

/// <summary>An adapter card's live traffic: the current rates and the last two minutes as a chart.</summary>
public sealed partial class AdapterLive : ObservableObject
{
    [ObservableProperty] public partial string Rate { get; private set; } = "";
    [ObservableProperty] public partial double[] In { get; private set; } = [];
    [ObservableProperty] public partial double[] Out { get; private set; } = [];
    [ObservableProperty] public partial double Max { get; private set; } = 1;

    internal void Update(AdapterTraffic a)
    {
        Rate = $"↓ {TrafficSampler.Rate(a.Series.In)} · ↑ {TrafficSampler.Rate(a.Series.Out)}";
        (In, Out) = (a.Series.InValues(), a.Series.OutValues());
        Max = Math.Max(1, Math.Max(In.DefaultIfEmpty().Max(), Out.DefaultIfEmpty().Max()));
    }
}

/// <summary>An address with its prefix and scope; APIPA (no DHCP answer) is flagged for the caution colour.</summary>
public sealed record AddressRow(IpAddressInfo Model)
{
    public string Text => $"{Model.Address}/{Model.PrefixLength}";
    public string Scope => Model.Scope switch { "Apipa" => "APIPA", "Ula" => "ULA", "Cgnat" => "CGNAT", "LinkLocal" => "Link-local", _ => Model.Scope };
    public bool IsApipa => Model.Scope == "Apipa";
    public string? Dhcp => Model.IsDhcp ? "DHCP" : null;
    public string Tip => IsApipa ? "Self-assigned (APIPA): the adapter got no answer from a DHCP server." : $"{Scope} {(Model.IsIPv6 ? "IPv6" : "IPv4")} address";
}
