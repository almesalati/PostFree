namespace PostFree.Desktop.ViewModels;

public sealed partial class NetworkDevicesTabViewModel
{
    /// <summary>
    /// Selects the device at <paramref name="ip"/> (the sidebar's Network pane). A tab that has no devices yet shows the shared
    /// <see cref="LastScan"/> first; filters that hide the device are cleared.
    /// </summary>
    // NOTE: a tab filled from LastScan has no map until it scans itself; building one needs the snapshot and VLANs of that scan,
    // which LastScan doesn't keep. Share them with the devices if the map should come along.
    public void Reveal(string ip)
    {
        if (_all.Count == 0 && !ScanJob.IsBusy && LastScan is { } last)
        {
            foreach (var d in last) Upsert(d);
            HasScanned = true;
            Progress = 1;
            ProgressText = WorkspaceHomeViewModel.Plural(last.Count, "device");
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
