using PostFree.Core.Network;

namespace PostFree.Desktop.ViewModels;

/// <summary>Bytes per second in and out over the last <see cref="TrafficSampler.History"/> seconds, oldest first (UI thread).</summary>
public sealed class TrafficSeries
{
    readonly double[] _in = new double[TrafficSampler.History], _out = new double[TrafficSampler.History];
    int _next, _count;

    public double In { get; private set; }
    public double Out { get; private set; }
    public double PeakIn { get; private set; }
    public double PeakOut { get; private set; }

    internal void Add(double bytesIn, double bytesOut)
    {
        (_in[_next], _out[_next], In, Out) = (bytesIn, bytesOut, bytesIn, bytesOut);
        _next = (_next + 1) % _in.Length;
        _count = Math.Min(_count + 1, _in.Length);
        (PeakIn, PeakOut) = (Math.Max(PeakIn, bytesIn), Math.Max(PeakOut, bytesOut));
    }

    /// <summary>A copy for a chart, oldest first: a new array per sample, so a bound control sees the change.</summary>
    public double[] InValues() => Copy(_in);
    public double[] OutValues() => Copy(_out);

    double[] Copy(double[] ring)
    {
        var values = new double[_count];
        var start = (_next - _count + ring.Length) % ring.Length;
        for (var i = 0; i < _count; i++) values[i] = ring[(start + i) % ring.Length];
        return values;
    }
}

/// <summary>One adapter's live traffic (<see cref="TrafficSampler.Adapters"/>).</summary>
public sealed class AdapterTraffic(AdapterCounters first)
{
    public string Id { get; } = first.Id;
    public string Name { get; private set; } = first.Name;
    public AdapterKind Kind { get; } = first.Kind;
    public long Speed { get; private set; } = first.Speed;
    public TrafficSeries Series { get; } = new();
    /// <summary>Bytes since sampling started.</summary>
    public long ReceivedSince { get; private set; }
    public long SentSince { get; private set; }
    public double PacketsIn { get; private set; }
    public double PacketsOut { get; private set; }
    /// <summary>The OS's error and discard counters (since the adapter came up), and how many came during sampling.</summary>
    public long Errors { get; private set; } = first.Errors;
    public long Discards { get; private set; } = first.Discards;
    public long NewProblems { get; private set; }

    internal AdapterCounters Last { get; private set; } = first;

    internal void Rebase(AdapterCounters now) => Last = now;

    internal void Add(AdapterCounters now, TrafficRate rate)
    {
        Series.Add(rate.BytesInPerSec, rate.BytesOutPerSec);
        ReceivedSince += Math.Max(0, now.BytesIn - Last.BytesIn);
        SentSince += Math.Max(0, now.BytesOut - Last.BytesOut);
        (PacketsIn, PacketsOut, Errors, Discards, Name, Speed) = (rate.PacketsInPerSec, rate.PacketsOutPerSec, now.Errors, now.Discards, now.Name, now.Speed);
        NewProblems += rate.NewErrors + rate.NewDiscards;
        Last = now;
    }
}

/// <summary>
/// Reads every adapter's counters (<see cref="Traffic.Read"/>) once a second on the pool while anything is subscribed (the Traffic
/// tab, the Network home tab, the Network pane), and keeps two minutes of history per adapter and for all of them together.
/// Results are applied on the UI thread, then <see cref="Sampled"/> is raised there.
/// </summary>
public sealed class TrafficSampler
{
    public const int History = 120;

    public static TrafficSampler Shared { get; } = new();

    readonly Dictionary<string, AdapterTraffic> _adapters = [];
    CancellationTokenSource? _cts;
    int _subscribers;

    public IReadOnlyCollection<AdapterTraffic> Adapters => _adapters.Values;
    public TrafficSeries Total { get; } = new();
    public event Action? Sampled;

    /// <summary>Starts sampling with the first subscriber; disposing the last one stops it (UI thread).</summary>
    public IDisposable Subscribe()
    {
        if (_subscribers++ == 0) Start();
        return new Subscription(this);
    }

    sealed class Subscription(TrafficSampler owner) : IDisposable
    {
        bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (--owner._subscribers == 0) owner.Stop();
        }
    }

    void Start()
    {
        var cts = _cts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            var before = Traffic.Read().ToDictionary(c => c.Id);
            Ui.Post(() => Seed(before.Values, cts));
            while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
            {
                var now = Traffic.Read();
                List<(AdapterCounters Now, TrafficRate Rate)> rates = [];
                foreach (var c in now)
                    if (before.TryGetValue(c.Id, out var b)) rates.Add((c, TrafficRate.Between(b, c)));
                before = now.ToDictionary(c => c.Id);
                Ui.Post(() => Apply(now, rates, cts));
            }
        }, cts.Token).ContinueWith(_ => { }, TaskScheduler.Default); // cancelled when the last subscriber leaves
    }

    void Stop()
    {
        _cts?.Cancel();
        _cts = null;
    }

    void Seed(IEnumerable<AdapterCounters> counters, CancellationTokenSource cts)
    {
        if (cts.IsCancellationRequested) return;
        // A restart: totals go on from now, not across the time nothing watched.
        foreach (var c in counters)
            if (_adapters.TryGetValue(c.Id, out var a)) a.Rebase(c);
            else _adapters[c.Id] = new AdapterTraffic(c);
    }

    void Apply(IReadOnlyList<AdapterCounters> now, List<(AdapterCounters Now, TrafficRate Rate)> rates, CancellationTokenSource cts)
    {
        if (cts.IsCancellationRequested) return;
        double totalIn = 0, totalOut = 0;
        foreach (var (c, rate) in rates)
        {
            if (!_adapters.TryGetValue(c.Id, out var a)) _adapters[c.Id] = a = new AdapterTraffic(c);
            a.Add(c, rate);
            (totalIn, totalOut) = (totalIn + rate.BytesInPerSec, totalOut + rate.BytesOutPerSec);
        }
        foreach (var c in now) _adapters.TryAdd(c.Id, new AdapterTraffic(c)); // came up since the last reading
        foreach (var gone in _adapters.Keys.Where(id => now.All(c => c.Id != id)).ToList()) _adapters.Remove(gone);
        Total.Add(totalIn, totalOut);
        Sampled?.Invoke();
    }

    /// <summary>"1.2 MB/s"-style rate.</summary>
    public static string Rate(double bytesPerSecond) => Network.Bytes((long)bytesPerSecond) + "/s";
}
