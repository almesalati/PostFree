using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Network;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// DNS and route: record lookups, whois, a DNS benchmark (response time per server as bars), a traceroute with live hops and a
/// continuous traceroute (MTR) with loss and times per hop.
/// </summary>
public sealed partial class NetworkDnsTabViewModel : NetworkTabViewModel
{
    readonly List<TraceHop> _hops = [];

    public NetworkDnsTabViewModel(WorkspaceViewModel owner) : base(owner, "DNS & route")
    {
        Benchmark = NewJob();
        Trace = NewJob();
        Lookup = NewJob();
        WhoisJob = NewJob();
        MtrJob = NewJob();
    }

    public override string Icon => "GlobeSearch24";

    public NetworkJob Benchmark { get; }
    public NetworkJob Trace { get; }
    public NetworkJob Lookup { get; }
    public NetworkJob WhoisJob { get; }
    public NetworkJob MtrJob { get; }
    public ObservableCollection<DnsRow> Servers { get; } = [];
    public ObservableCollection<HopRow> Hops { get; } = [];

    [ObservableProperty] public partial string Name { get; set; } = "example.com";
    [ObservableProperty] public partial bool IncludePublic { get; set; } = true;
    [ObservableProperty] public partial string Host { get; set; } = "example.com";
    [ObservableProperty] public partial string TraceSummary { get; private set; } = "";

    // ---- DNS lookup ----

    public IReadOnlyList<string> RecordTypes => DnsLookup.Types;
    [ObservableProperty] public partial string LookupName { get; set; } = "example.com";
    [ObservableProperty] public partial string RecordType { get; set; } = "All";
    /// <summary>The DNS server to ask (address or name); empty: this computer's.</summary>
    [ObservableProperty] public partial string LookupServer { get; set; } = "";
    public ObservableCollection<DnsRecordInfo> Records { get; } = [];
    [ObservableProperty] public partial string LookupSummary { get; private set; } = "";

    [RelayCommand]
    Task RunLookup() => Lookup.RunAsync(async ct =>
    {
        Records.Clear();
        LookupSummary = "";
        var (name, type, server) = (LookupName, RecordType, LookupServer);
        var r = await Task.Run(() => DnsLookup.LookupAsync(name, type, server, ct: ct), ct);
        foreach (var record in r.Records) Records.Add(record);
        LookupSummary = $"{r.Server} answered in {Network.Ms(r.Milliseconds)} over {r.Transport}";
        if (r.Error is not null) throw new InvalidOperationException(r.Error);
    });

    // ---- whois ----

    [ObservableProperty] public partial string WhoisQuery { get; set; } = "example.com";
    public ObservableCollection<NetworkField> WhoisFields { get; } = [];
    /// <summary>The servers asked: "whois.iana.org → whois.verisign-grs.com".</summary>
    [ObservableProperty] public partial string WhoisPath { get; private set; } = "";
    [ObservableProperty] public partial string WhoisText { get; private set; } = "";

    [RelayCommand]
    Task RunWhois() => WhoisJob.RunAsync(async ct =>
    {
        WhoisFields.Clear();
        (WhoisPath, WhoisText) = ("", "");
        var query = WhoisQuery;
        var r = await Task.Run(() => Whois.LookupAsync(query, ct), ct);
        foreach (var (label, value) in r.Summary) WhoisFields.Add(new(label, value));
        WhoisPath = $"{r.Query}: {string.Join(" → ", r.Replies.Select(x => x.Server))}";
        WhoisText = string.Join("\n\n", r.Replies.AsEnumerable().Reverse().Select(x => $"# {x.Server}\n{x.Text}"));
    });

    // ---- MTR ----

    public ObservableCollection<MtrRow> MtrHops { get; } = [];
    [ObservableProperty] public partial string MtrSummary { get; private set; } = "";

    /// <summary>Until Stop: a round a second, the table redrawn after each.</summary>
    [RelayCommand]
    Task RunMtr() => MtrJob.RunAsync(async ct =>
    {
        MtrHops.Clear();
        var host = Host.Trim();
        MtrSummary = $"Measuring the route to {host}…";
        var progress = new UiBatch<IReadOnlyList<MtrHop>>(batch =>
        {
            var hops = batch[^1];
            for (var i = 0; i < hops.Count; i++)
                if (i < MtrHops.Count) MtrHops[i] = new(hops[i]);
                else MtrHops.Add(new(hops[i]));
            while (MtrHops.Count > hops.Count) MtrHops.RemoveAt(MtrHops.Count - 1);
            MtrSummary = $"{WorkspaceHomeViewModel.Plural(hops.Count, "hop")} to {host}, {WorkspaceHomeViewModel.Plural(hops.Count == 0 ? 0 : hops.Max(h => h.Sent), "round")}";
        }, ct);
        await Task.Run(() => Mtr.RunAsync(host, progress: progress, ct: ct), ct);
    });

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

public sealed record MtrRow(MtrHop Model)
{
    public string Ttl => Model.Ttl.ToString(System.Globalization.CultureInfo.CurrentCulture);
    public string Address => Model.Address ?? "*";
    public string HostName => Model.HostName ?? "";
    public string Loss => Model.LossPercent.ToString("0.#'%'", System.Globalization.CultureInfo.CurrentCulture);
    /// <summary>Some loss at this hop (a router that rate-limits its replies shows loss that later hops don't).</summary>
    public bool Lossy => Model.LossPercent > 0;
    public string Sent => Model.Sent.ToString(System.Globalization.CultureInfo.CurrentCulture);
    public string Last => Network.Ms(Model.LastMs);
    public string Avg => Network.Ms(Model.AvgMs);
    public string Best => Network.Ms(Model.BestMs);
    public string Worst => Network.Ms(Model.WorstMs);
}
