using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Infra;
using PostFree.Core.Network;

namespace PostFree.Desktop.ViewModels;

/// <summary>Network scan → inventory: the last scan of Devices &amp; map (or a scan run here), merged into the hardware.</summary>
public sealed partial class InfrastructureViewModel
{
    CancellationTokenSource? _scan;

    [ObservableProperty] public partial bool IsScanning { get; private set; }
    /// <summary>Scan progress, then what the import did ("Imported 12 devices").</summary>
    [ObservableProperty] public partial string ScanStatus { get; private set; } = "";

    public void CancelScan() => _scan?.Cancel();

    /// <summary>Imports the last network scan of any Devices &amp; map tab; with none yet, scans the local network first.</summary>
    public async Task ImportFromScanAsync()
    {
        var source = "The last network scan";
        var devices = NetworkDevicesTabViewModel.LastScan;
        if (devices is null)
        {
            devices = await ScanAsync();
            if (devices is null) return;
            source = "The scan";
        }
        await ImportLanDevicesAsync(devices, source);
    }

    /// <summary>
    /// Asks which devices to import (infrastructure only, or all, when the scan has phones, TVs and the like), then merges them
    /// (matched by MAC, then IP; only empty fields are filled). Returns how many inventory items were written.
    /// </summary>
    public async Task<int> ImportLanDevicesAsync(IReadOnlyList<LanDevice> devices, string source)
    {
        if (devices.Count == 0)
        {
            ScanStatus = "The scan found no devices.";
            return 0;
        }
        var all = WorkspaceHomeViewModel.Plural(devices.Count, "device");
        const string Merge = "Devices already in the inventory (matched by MAC address, then IP) only get their empty fields filled; new ones are tagged \"discovered\".";
        List<LanDevice> infra = [.. devices.Where(d => !InfraImport.IsPersonal(d.Kind))];
        IReadOnlyList<LanDevice>? chosen;
        if (infra.Count == devices.Count)
            chosen = await Ui.ConfirmAsync("Import from network scan", $"{source} found {all}. Add them to the inventory?\n\n{Merge}", "Import") ? devices : null;
        else
            chosen = await Ui.ChooseAsync("Import from network scan",
                $"{source} found {all}, {devices.Count - infra.Count} of them phones, tablets, TVs, speakers or game consoles.\n\n{Merge}",
                $"Infrastructure only ({infra.Count})", $"All {devices.Count}") switch
            {
                true => infra,
                false => devices,
                null => null,
            };
        if (chosen is null || chosen.Count == 0) return 0;
        var count = await ImportDiscoveredDevicesAsync(chosen.Select(InfraImport.FromLan));
        ScanStatus = count == 0 ? "Nothing new: the inventory already has these devices." : $"Imported {WorkspaceHomeViewModel.Plural(count, "device")}.";
        return count;
    }

    /// <summary>The networks with a subnet and a VLAN id, for <see cref="VlanDetector"/> (UI thread: reads the live items).</summary>
    public IReadOnlyList<(string Subnet, int Vlan)> KnownVlans() =>
        [.. Inventory.Items.OfType<NetworkItem>().Where(n => n is { Subnet.Length: > 0, Vlan: not null }).Select(n => (n.Subnet!, n.Vlan!.Value))];

    /// <summary>Records the VLAN a subnet is tagged with upstream (VLANs &amp; segments, Set VLAN): on the network with that subnet,
    /// or on a new network "VLAN n".</summary>
    public Task SetSubnetVlanAsync(string subnet, int vlan) => Track(Locked(async () =>
    {
        var net = System.Net.IPNetwork.Parse(subnet);
        var live = Inventory.Items.OfType<NetworkItem>().FirstOrDefault(n => System.Net.IPNetwork.TryParse(n.Subnet?.Trim(), out var s) && s == net);
        var existed = live is not null;
        live ??= new NetworkItem { Name = $"VLAN {vlan}", Subnet = subnet };
        var copy = InfraStore.Clone(live);
        copy.Vlan = vlan;
        var text = await Task.Run(() =>
        {
            Store.Save(copy);
            return InfraStore.Serialize(copy);
        });
        if (!existed) Inventory.Items.Add(live);
        CopyInto(live, copy);
        live.Path = copy.Path;
        _texts[live.Id] = text;
        if (existed) Owner.PublishInfra(live, ChangeKind.Updated, remote: true);
        Owner.Changed($"Set VLAN {vlan} on {subnet}");
    }));

    async Task<IReadOnlyList<LanDevice>?> ScanAsync()
    {
        _scan?.Cancel();
        using var cts = _scan = new CancellationTokenSource();
        IsScanning = true;
        ScanStatus = "Scanning the network…";
        try
        {
            var progress = new UiBatch<LanScanProgress>(batch => ScanStatus = $"Scanning the network… {batch[^1].Scanned} / {batch[^1].Total}", cts.Token);
            var devices = await Task.Run(() => LanScanner.ScanAsync(new LanScanOptions(), progress, cts.Token), cts.Token);
            progress.Flush();
            return devices;
        }
        catch (OperationCanceledException)
        {
            ScanStatus = "Scan cancelled.";
            return null;
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or InvalidOperationException or UnauthorizedAccessException)
        {
            ScanStatus = "The scan failed: " + ex.Message;
            return null;
        }
        finally
        {
            if (_scan == cts)
            {
                _scan = null;
                IsScanning = false;
            }
        }
    }
}
