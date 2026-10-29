using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Network;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// A network diagnostics tab (Tools > Network): a document tab with no saved item, opened once per workspace
/// (<see cref="WorkspaceViewModel.OpenNetwork{T}"/>) and not restored with the session. Its work runs on the pool in
/// <see cref="NetworkJob"/>s, cancelled when the tab closes.
/// </summary>
public abstract partial class NetworkTabViewModel : TabViewModel
{
    readonly List<NetworkJob> _jobs = [];

    protected NetworkTabViewModel(WorkspaceViewModel owner, string title) : base(owner) => Title = title;

    /// <summary>The tab header's icon, a registry icon name ("Router24").</summary>
    public abstract string Icon { get; }

    protected NetworkJob NewJob()
    {
        var job = new NetworkJob();
        _jobs.Add(job);
        return job;
    }

    [RelayCommand]
    Task Copy(string? text) => string.IsNullOrEmpty(text) ? Task.CompletedTask : Ui.CopyTextAsync(text);

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Title;
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => throw new NotSupportedException();

    public override void OnClosed()
    {
        foreach (var job in _jobs) job.Cancel();
        base.OnClosed();
    }
}

/// <summary>One cancellable operation of a tab (a scan, a check): starting it again cancels the previous run.</summary>
public sealed partial class NetworkJob : ObservableObject
{
    CancellationTokenSource? _cts;

    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }

    /// <summary>Runs <paramref name="work"/> (it awaits pool work and applies results on the UI thread); failures become <see cref="Error"/>.</summary>
    public async Task RunAsync(Func<CancellationToken, Task> work)
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        IsBusy = true;
        Error = null;
        try { await work(cts.Token); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_cts == cts) Error = ex.Message;
        }
        finally
        {
            if (_cts == cts)
            {
                _cts = null;
                IsBusy = false;
            }
            cts.Dispose();
        }
    }

    [RelayCommand]
    public void Cancel() => _cts?.Cancel();
}

/// <summary>
/// Progress reported on the pool, applied on the UI thread in batches: at most one dispatcher step per 50 ms however fast the
/// reports come (a LAN scan reports every address). Reports after <paramref name="ct"/> is cancelled are dropped.
/// </summary>
public sealed class UiBatch<T>(Action<List<T>> apply, CancellationToken ct) : IProgress<T>
{
    readonly Lock _lock = new();
    List<T> _items = [];
    bool _scheduled;

    public void Report(T value)
    {
        lock (_lock)
        {
            _items.Add(value);
            if (_scheduled) return;
            _scheduled = true;
        }
        _ = Task.Delay(50, CancellationToken.None).ContinueWith(_ => Ui.Post(Flush), TaskScheduler.Default);
    }

    /// <summary>Applies what is pending now (UI thread); also called when the run ends, so its last reports aren't late.</summary>
    public void Flush()
    {
        List<T> items;
        lock (_lock)
        {
            (items, _items, _scheduled) = (_items, [], false);
        }
        if (items.Count > 0 && !ct.IsCancellationRequested) apply(items);
    }
}

/// <summary>A label and a copyable value on a card or a details panel.</summary>
public sealed record NetworkField(string Label, string Value);

/// <summary>A check of the connectivity test or the troubleshooter, as a row: status flags for the icon, elapsed time.</summary>
public sealed record CheckRow(CheckResult Result)
{
    public string Title => Result.Title;
    public string Detail => Result.Detail;
    public string? Advice => Result.Advice;
    public CheckStatus Status => Result.Status;
    public bool IsRunning => Result.Status == CheckStatus.Running;
    public string Elapsed => Result.Status is CheckStatus.Running or CheckStatus.Skipped ? "" : Network.Ms(Result.Elapsed.TotalMilliseconds);

    /// <summary>Adds the check, or replaces the row with the same id (a check reports Running, then its result).</summary>
    public static void Upsert(ObservableCollection<CheckRow> rows, CheckResult result)
    {
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].Result.Id == result.Id)
            {
                rows[i] = new(result);
                return;
            }
        rows.Add(new(result));
    }
}

/// <summary>Formatting and icon names shared by the Network tabs.</summary>
public static class Network
{
    public static string Ms(double? ms) => ms switch
    {
        null => "–",
        < 10 => ms.Value.ToString("0.0 'ms'", CultureInfo.CurrentCulture),
        _ => ms.Value.ToString("0 'ms'", CultureInfo.CurrentCulture),
    };

    public static string Speed(long bitsPerSecond) => bitsPerSecond switch
    {
        <= 0 => "",
        >= 1_000_000_000 => (bitsPerSecond / 1e9).ToString("0.# 'Gbit/s'", CultureInfo.CurrentCulture),
        >= 1_000_000 => (bitsPerSecond / 1e6).ToString("0.# 'Mbit/s'", CultureInfo.CurrentCulture),
        _ => (bitsPerSecond / 1e3).ToString("0.# 'kbit/s'", CultureInfo.CurrentCulture),
    };

    public static string Bytes(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.0 'GB'", CultureInfo.CurrentCulture),
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.0 'MB'", CultureInfo.CurrentCulture),
        >= 1L << 10 => (bytes / (double)(1L << 10)).ToString("0 'KB'", CultureInfo.CurrentCulture),
        _ => bytes.ToString(CultureInfo.CurrentCulture) + " B",
    };

    public static string Icon(AdapterKind kind) => kind switch
    {
        AdapterKind.Wifi => "WiFi1",
        AdapterKind.Cellular => "CellularData1",
        AdapterKind.Loopback => "ArrowSync",
        AdapterKind.Vpn => "ShieldKeyhole",
        AdapterKind.Virtual => "VirtualNetwork",
        AdapterKind.Bridge => "Branch",
        AdapterKind.Ethernet => "PlugConnected",
        _ => "Connector",
    };

    public static string Icon(DeviceKind kind) => kind switch
    {
        DeviceKind.ThisComputer => "Desktop",
        DeviceKind.Router => "Router",
        DeviceKind.Computer => "Laptop",
        DeviceKind.Phone => "Phone",
        DeviceKind.Tablet => "Tablet",
        DeviceKind.Printer => "Print",
        DeviceKind.Camera => "Camera",
        DeviceKind.Tv => "Tv",
        DeviceKind.Speaker => "Speaker2",
        DeviceKind.Nas => "HardDrive",
        DeviceKind.Iot => "IoT",
        DeviceKind.Server => "Server",
        DeviceKind.NetworkGear => "Connector",
        DeviceKind.GameConsole => "XboxController",
        _ => "QuestionCircle",
    };

    public static string KindName(DeviceKind kind) => kind switch
    {
        DeviceKind.ThisComputer => "This computer",
        DeviceKind.Tv => "TV",
        DeviceKind.Nas => "NAS",
        DeviceKind.Iot => "Smart home / IoT",
        DeviceKind.NetworkGear => "Network gear",
        DeviceKind.GameConsole => "Game console",
        _ => kind.ToString(),
    };

    /// <summary>Is <paramref name="ip"/> in the CIDR <paramref name="subnet"/> ("192.168.1.0/24")? False for unparsable input.</summary>
    public static bool InSubnet(string ip, string subnet) =>
        IPNetwork.TryParse(subnet, out var net) && IPAddress.TryParse(ip, out var address) && net.Contains(address);

    /// <summary>Sort key of an address: IPv4 numerically, then everything else as text.</summary>
    public static ulong SortKey(string ip) =>
        IPAddress.TryParse(ip, out var a) && a.GetAddressBytes() is { Length: 4 } b ? (ulong)b[0] << 24 | (ulong)b[1] << 16 | (ulong)b[2] << 8 | b[3] : ulong.MaxValue;
}
