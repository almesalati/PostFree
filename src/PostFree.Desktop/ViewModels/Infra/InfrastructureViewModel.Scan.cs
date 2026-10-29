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
