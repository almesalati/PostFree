using PostFree.Core.Network;

namespace PostFree.Desktop.ViewModels;

public sealed partial class NetworkDevicesTabViewModel
{
    /// <summary>
    /// Selects the device at <paramref name="ip"/> (the sidebar's Network pane). A tab that has no devices yet shows the shared
    /// <see cref="LastScan"/> first, and builds its map; filters that hide the device are cleared.
    /// </summary>
    // NOTE: a map built from LastScan uses this moment's adapters and has no route (the scan's traceroute isn't kept); the next
    // scan brings the route. Share the hops with LastScan if the route should come along.
    public void Reveal(string ip)
    {
        if (_all.Count == 0 && !ScanJob.IsBusy && LastScan is { } last)
        {
            foreach (var d in last) Upsert(d);
            HasScanned = true;
            Progress = 1;
            ProgressText = WorkspaceHomeViewModel.Plural(last.Count, "device");
            _ = ScanJob.RunAsync(async ct =>
            {
                Status = "Building the map…";
                await BuildMapAsync(await Task.Run(() => NetworkInfo.SnapshotAsync(ct), ct), last, ct);
                Status = "";
            });
        }
        if (!_byIp.TryGetValue(ip, out var row)) return;
        if (!Devices.Contains(row))
        {
            Search = "";
            SelectedKind = Kinds[0];
        }
        Selected = row;
    }
}
