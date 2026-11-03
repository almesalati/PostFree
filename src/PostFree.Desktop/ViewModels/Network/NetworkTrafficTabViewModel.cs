using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Network;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Traffic &amp; connections: live throughput of every adapter and of all together (two minutes of history as charts), packets,
/// totals, peaks, errors and discards (<see cref="TrafficSampler"/>), and this computer's TCP connections and listeners with a
/// filter and counts by state.
/// </summary>
public sealed partial class NetworkTrafficTabViewModel : NetworkTabViewModel
{
    readonly IDisposable _sampling;
    readonly Dictionary<string, TrafficRow> _rows = [];
    IReadOnlyList<ConnectionRow> _connections = [];

    public NetworkTrafficTabViewModel(WorkspaceViewModel owner) : base(owner, "Traffic & connections")
    {
        ConnectionsJob = NewJob();
        TrafficSampler.Shared.Sampled += OnSampled;
        _sampling = TrafficSampler.Shared.Subscribe();
        _ = RefreshConnections();
    }

    public override string Icon => "DataUsage24";

    // ---- traffic ----

    public ObservableCollection<TrafficRow> Adapters { get; } = [];
    [ObservableProperty] public partial double[] TotalIn { get; private set; } = [];
    [ObservableProperty] public partial double[] TotalOut { get; private set; } = [];
    [ObservableProperty] public partial double TotalMax { get; private set; } = 1;
    [ObservableProperty] public partial string TotalInText { get; private set; } = "–";
    [ObservableProperty] public partial string TotalOutText { get; private set; } = "–";
    [ObservableProperty] public partial string PeakText { get; private set; } = "";
    /// <summary>Paused: the charts and numbers stand still (sampling goes on for the other views).</summary>
    [ObservableProperty] public partial bool IsPaused { get; set; }

    void OnSampled()
    {
        if (IsPaused) return;
        var s = TrafficSampler.Shared;
        (TotalIn, TotalOut) = (s.Total.InValues(), s.Total.OutValues());
        TotalMax = Math.Max(1, Math.Max(TotalIn.DefaultIfEmpty().Max(), TotalOut.DefaultIfEmpty().Max()));
        (TotalInText, TotalOutText) = (TrafficSampler.Rate(s.Total.In), TrafficSampler.Rate(s.Total.Out));
        PeakText = $"Peak ↓ {TrafficSampler.Rate(s.Total.PeakIn)} · ↑ {TrafficSampler.Rate(s.Total.PeakOut)}";
        foreach (var a in s.Adapters)
        {
            if (!_rows.TryGetValue(a.Id, out var row))
            {
                _rows[a.Id] = row = new TrafficRow(a.Id);
                Adapters.Add(row);
            }
            row.Update(a);
        }
        for (var i = Adapters.Count - 1; i >= 0; i--)
            if (s.Adapters.All(a => a.Id != Adapters[i].Id))
            {
                _rows.Remove(Adapters[i].Id);
                Adapters.RemoveAt(i);
            }
    }

    // ---- connections ----

    public NetworkJob ConnectionsJob { get; }
    public ObservableCollection<ConnectionRow> Connections { get; } = [];
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial bool ShowListeners { get; set; } = true;
    [ObservableProperty] public partial string ConnectionSummary { get; private set; } = "";

    partial void OnFilterChanged(string value) => ApplyFilter();
    partial void OnShowListenersChanged(bool value) => ApplyFilter();

    [RelayCommand]
    Task RefreshConnections() => ConnectionsJob.RunAsync(async ct =>
    {
        _connections = await Task.Run(Traffic.Connections, ct);
        var states = _connections.Where(c => c.State != "Listen").GroupBy(c => c.State).OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} {g.Key.ToLowerInvariant()}");
        var listening = _connections.Count(c => c.State == "Listen");
        ConnectionSummary = string.Join(" · ", states.Append($"{listening} listening"));
        ApplyFilter();
    });

    // NOTE: the table shows at most 2000 rows (a busy server has tens of thousands); the filter narrows it. Upgrade: virtualized drawn rows.
    void ApplyFilter()
    {
        var f = Filter.Trim();
        Connections.Clear();
        foreach (var c in _connections.Where(c => (ShowListeners || c.State != "Listen")
                     && (f.Length == 0 || c.Local.Contains(f, StringComparison.OrdinalIgnoreCase) || c.Remote.Contains(f, StringComparison.OrdinalIgnoreCase)
                         || c.State.Contains(f, StringComparison.OrdinalIgnoreCase) || c.Protocol.Equals(f, StringComparison.OrdinalIgnoreCase))).Take(2000))
            Connections.Add(c);
    }

    public override void OnClosed()
    {
        TrafficSampler.Shared.Sampled -= OnSampled;
        _sampling.Dispose();
        base.OnClosed();
    }
}

/// <summary>An adapter's line on the Traffic tab: current rates, charts, totals, packets and problems.</summary>
public sealed partial class TrafficRow(string id) : ObservableObject
{
    public string Id { get; } = id;
    [ObservableProperty] public partial string Name { get; private set; } = "";
    [ObservableProperty] public partial string Icon { get; private set; } = "Connector";
    [ObservableProperty] public partial string In { get; private set; } = "";
    [ObservableProperty] public partial string Out { get; private set; } = "";
    [ObservableProperty] public partial string Detail { get; private set; } = "";
    [ObservableProperty] public partial string? Problems { get; private set; }
    [ObservableProperty] public partial double[] InHistory { get; private set; } = [];
    [ObservableProperty] public partial double[] OutHistory { get; private set; } = [];
    [ObservableProperty] public partial double Max { get; private set; } = 1;

    internal void Update(AdapterTraffic a)
    {
        (Name, Icon) = (a.Name, Network.Icon(a.Kind));
        (In, Out) = ("↓ " + TrafficSampler.Rate(a.Series.In), "↑ " + TrafficSampler.Rate(a.Series.Out));
        (InHistory, OutHistory) = (a.Series.InValues(), a.Series.OutValues());
        Max = Math.Max(1, Math.Max(InHistory.DefaultIfEmpty().Max(), OutHistory.DefaultIfEmpty().Max()));
        var speed = Network.Speed(a.Speed);
        Detail = $"{Network.Bytes(a.ReceivedSince)} received · {Network.Bytes(a.SentSince)} sent · {a.PacketsIn:0}/{a.PacketsOut:0} packets/s"
            + (speed.Length > 0 ? $" · link {speed}" : "");
        Problems = a.Errors + a.Discards == 0 ? null
            : $"{a.Errors} errors · {a.Discards} discards since the adapter came up" + (a.NewProblems > 0 ? $" ({a.NewProblems} while watching)" : "");
    }
}
