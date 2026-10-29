using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Network;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// VLANs and segments as cards, each expandable to its devices when a scan exists (<see cref="NetworkDevicesTabViewModel.LastScan"/>);
/// detected again after every scan.
/// </summary>
public sealed partial class NetworkVlansTabViewModel : NetworkTabViewModel
{
    public const string Explanation =
        "PostFree reads VLANs from this computer's own network settings: 802.1Q (tagged) interfaces and adapters with a VLAN id, " +
        "and groups the rest by subnet. A computer only sees the VLANs configured on its own interfaces: VLANs that exist only on " +
        "switches and routers, or that carry traffic for other ports, stay invisible from here. To list every VLAN, look at the " +
        "switch or router configuration.";

    public NetworkVlansTabViewModel(WorkspaceViewModel owner) : base(owner, "VLANs")
    {
        Detect = NewJob();
        NetworkDevicesTabViewModel.LastScanChanged += OnScan;
        _ = RefreshAsync();
    }

    public override string Icon => "VirtualNetwork24";

    public NetworkJob Detect { get; }
    public ObservableCollection<VlanCard> Vlans { get; } = [];
    [ObservableProperty] public partial bool HasScan { get; private set; }

    void OnScan() => Ui.Post(() => _ = RefreshAsync());

    [RelayCommand]
    Task Refresh() => RefreshAsync();

    Task RefreshAsync() => Detect.RunAsync(async ct =>
    {
        var devices = NetworkDevicesTabViewModel.LastScan;
        var vlans = await Task.Run(async () => await VlanDetector.DetectAsync(await NetworkInfo.SnapshotAsync(ct), devices, ct), ct);
        var expanded = Vlans.Where(v => v.IsExpanded).Select(v => v.Key).ToHashSet();
        Vlans.Clear();
        foreach (var v in vlans)
        {
            var card = new VlanCard(v, devices);
            card.IsExpanded = expanded.Contains(card.Key);
            Vlans.Add(card);
        }
        HasScan = devices is not null;
    });

    [RelayCommand]
    void OpenDevices() => Owner.OpenNetwork(w => new NetworkDevicesTabViewModel(w));

    public override void OnClosed()
    {
        NetworkDevicesTabViewModel.LastScanChanged -= OnScan;
        base.OnClosed();
    }
}

/// <summary>A VLAN or segment, and the scanned devices in it (by VLAN id, else by subnet).</summary>
public sealed partial class VlanCard : ObservableObject
{
    public VlanCard(VlanInfo model, IReadOnlyList<LanDevice>? scan)
    {
        Model = model;
        Devices = scan is null ? [] : [.. scan.Where(Contains).OrderBy(d => Network.SortKey(d.IpAddress)).Select(d => new DeviceRow(d))];
    }

    public VlanInfo Model { get; }
    public string Key => $"{Model.VlanId}|{Model.Name}";
    public string Id => Model.VlanId is { } id ? $"VLAN {id}" : "Untagged";
    public bool IsTagged => Model.VlanId is not null;
    public string Name => Model.Name;
    public string Interfaces => string.Join(", ", Model.Interfaces);
    public string Subnets => string.Join(", ", Model.Subnets);
    public string Source => Model.Source;
    public string DeviceCount => WorkspaceHomeViewModel.Plural(Devices.Count > 0 ? Devices.Count : Model.DeviceCount, "device");
    public IReadOnlyList<DeviceRow> Devices { get; }
    public bool HasDevices => Devices.Count > 0;

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    bool Contains(LanDevice d) =>
        d.VlanId is { } id ? id == Model.VlanId : Model.Subnets.Any(s => Network.InSubnet(d.IpAddress, s));
}
