using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Network;

namespace PostFree.Desktop.ViewModels;

/// <summary>DNS and route: a DNS benchmark (response time per server as bars) and a traceroute with live hops.</summary>
public sealed partial class NetworkDnsTabViewModel : NetworkTabViewModel
{
    readonly List<TraceHop> _hops = [];

    public NetworkDnsTabViewModel(WorkspaceViewModel owner) : base(owner, "DNS & route")
    {
        Benchmark = NewJob();
        Trace = NewJob();
    }

    public override string Icon => "GlobeSearch24";

    public NetworkJob Benchmark { get; }
    public NetworkJob Trace { get; }
    public ObservableCollection<DnsRow> Servers { get; } = [];
    public ObservableCollection<HopRow> Hops { get; } = [];

    [ObservableProperty] public partial string Name { get; set; } = "example.com";
    [ObservableProperty] public partial bool IncludePublic { get; set; } = true;
    [ObservableProperty] public partial string Host { get; set; } = "example.com";
    [ObservableProperty] public partial string TraceSummary { get; private set; } = "";

    [RelayCommand]
    Task RunBenchmark() => Benchmark.RunAsync(async ct =>
    {
        Servers.Clear();
        var (name, includePublic) = (Name.Trim(), IncludePublic);
        if (name.Length == 0) throw new ArgumentException("Enter a name to look up, such as example.com.");
        var results = await Task.Run(() => DnsProbe.BenchmarkAsync(name, includePublic, ct), ct);
        var max = results.Max(r => r.Milliseconds) ?? 0;
        var fastest = results.Where(r => r.Milliseconds is not null).MinBy(r => r.Milliseconds);
        foreach (var r in results.OrderBy(r => r.Milliseconds ?? double.MaxValue)) Servers.Add(new(r, max, r == fastest));
    });

    [RelayCommand]
    Task RunTrace() => Trace.RunAsync(async ct =>
    {
        _hops.Clear();
        Hops.Clear();
        var host = Host.Trim();
        if (host.Length == 0) throw new ArgumentException("Enter a host name or address.");
        TraceSummary = $"Tracing the route to {host}…";
        var progress = new UiBatch<TraceHop>(batch => { _hops.AddRange(batch); Show(); }, ct);
        var hops = await Task.Run(() => Traceroute.RunAsync(host, progress: progress, ct: ct), ct);
        progress.Flush();
        _hops.Clear();
        _hops.AddRange(hops);
        Show();
        TraceSummary = hops.Count == 0 ? $"No route to {host}." : $"{WorkspaceHomeViewModel.Plural(hops.Count, "hop")} to {host}";
    });

    /// <summary>Rows again on each batch: the bars are relative to the slowest hop so far (at most 30 rows).</summary>
    void Show()
    {
        var max = _hops.Max(h => h.RttMs) ?? 0;
        Hops.Clear();
        foreach (var h in _hops) Hops.Add(new(h, max));
    }
}

public sealed record DnsRow(DnsServerResult Model, double Max, bool IsFastest)
{
    public string Server => Model.Server;
    public string Label => Model.Label;
    public bool IsConfigured => Model.IsConfigured;
    public string Time => Model.Milliseconds is null ? "–" : Network.Ms(Model.Milliseconds);
    public double Fraction => Model.Milliseconds is { } ms && Max > 0 ? Math.Max(0.02, ms / Max) : 0;
    public string Answers => Model.Error ?? string.Join(", ", Model.Answers);
    public bool HasError => Model.Error is not null;
}

public sealed record HopRow(TraceHop Model, double Max)
{
    public string Ttl => Model.Ttl.ToString(System.Globalization.CultureInfo.CurrentCulture);
    public string Address => Model.TimedOut ? "*" : Model.Address ?? "*";
    public string HostName => Model.HostName ?? "";
    public string Rtt => Model.TimedOut ? "*" : Network.Ms(Model.RttMs);
    public double Fraction => Model.RttMs is { } ms && Max > 0 ? Math.Max(0.02, ms / Max) : 0;
    public bool TimedOut => Model.TimedOut;
}
