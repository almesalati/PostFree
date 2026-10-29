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
        "and groups the rest by subnet. A computer only sees the tags on its own interfaces. On Wi-Fi the access point adds and " +
        "removes the tag of each network name (SSID), and an access switch port does the same for a cable, so those segments read as " +
        "untagged here. Use Set VLAN on such a segment to record its VLAN id: it is saved on that subnet's network in the " +
        "infrastructure inventory and shown from then on. VLANs that only exist on switches and routers stay invisible from here.";

    public NetworkVlansTabViewModel(WorkspaceViewModel owner) : base(owner, "VLANs")
    {
        Detect = NewJob();
        NetworkDevicesTabViewModel.LastScanChanged += OnScan;
        Owner.Infra.Changed += OnInventory;
        _ = RefreshAsync();
    }

    public override string Icon => "VirtualNetwork24";

    public NetworkJob Detect { get; }
    public ObservableCollection<VlanCard> Vlans { get; } = [];
    [ObservableProperty] public partial bool HasScan { get; private set; }

    void OnScan() => Ui.Post(() => _ = RefreshAsync());

    void OnInventory() => _ = RefreshAsync();

    [RelayCommand]
    Task Refresh() => RefreshAsync();

    Task RefreshAsync() => Detect.RunAsync(async ct =>
    {
        var (devices, known) = (NetworkDevicesTabViewModel.LastScan, Owner.Infra.KnownVlans());
        var vlans = await Task.Run(async () => await VlanDetector.DetectAsync(await NetworkInfo.SnapshotAsync(ct), devices, known, ct), ct);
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

    /// <summary>Records the VLAN id of an untagged segment (tagged upstream) in the infrastructure inventory.</summary>
    [RelayCommand]
    async Task SetVlan(VlanCard? card)
    {
        if (card is not { CanSetVlan: true }) return;
        var subnet = card.Model.Subnets[0];
        var text = await Ui.InputAsync("Set VLAN",
            $"The VLAN id {subnet} is tagged with on the access point or switch (1-4094). It is saved on that subnet's network in the infrastructure inventory.",
            "20", card.Model.VlanId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", "Save");
        if (text is null) return;
        if (!int.TryParse(text.Trim(), out var id) || id is < 1 or > 4094)
        {
            await Ui.AlertAsync("Set VLAN", $"\"{text.Trim()}\" isn't a VLAN id: enter a number from 1 to 4094.");
            return;
        }
        await Owner.Infra.SetSubnetVlanAsync(subnet, id); // raises Infra.Changed, which detects again
    }

    [RelayCommand]
    void OpenDevices() => Owner.OpenNetwork(w => new NetworkDevicesTabViewModel(w));

    public override void OnClosed()
    {
        NetworkDevicesTabViewModel.LastScanChanged -= OnScan;
        Owner.Infra.Changed -= OnInventory;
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
    /// <summary>A segment whose tag the computer can't see, or one recorded in the inventory (to change it).</summary>
    public bool CanSetVlan => Model.Subnets.Count > 0 && (Model.VlanId is null || Model.Source == VlanDetector.InventorySource);
    public string DeviceCount => WorkspaceHomeViewModel.Plural(Devices.Count > 0 ? Devices.Count : Model.DeviceCount, "device");
    public IReadOnlyList<DeviceRow> Devices { get; }
    public bool HasDevices => Devices.Count > 0;

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    bool Contains(LanDevice d) =>
        d.VlanId is { } id ? id == Model.VlanId : Model.Subnets.Any(s => Network.InSubnet(d.IpAddress, s));
}
