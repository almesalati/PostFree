using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Network;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Host monitor: many remote hosts side by side ("host", "host:port" or URLs, one per line or comma separated). Each round pings
/// every host, connects to its port and reads the certificate on 443, all at once (<see cref="HostMonitor"/>); one round on
/// <c>Check now</c>, or one every interval while monitoring, with each host's latency chart, loss, average and up/down events.
/// The list is kept in the app settings.
/// </summary>
public sealed partial class NetworkMonitorTabViewModel : NetworkTabViewModel
{
    public const int MaxEvents = 500;

    public NetworkMonitorTabViewModel(WorkspaceViewModel owner) : base(owner, "Host monitor")
    {
        CheckJob = NewJob();
        MonitorJob = NewJob();
        Hosts = string.Join("\n", AppSettings.Current?.MonitorHosts ?? []);
        if (Hosts.Length == 0) Hosts = "1.1.1.1\nexample.com:443";
    }

    public override string Icon => "HeartPulse24";

    public NetworkJob CheckJob { get; }
    public NetworkJob MonitorJob { get; }
    public static IReadOnlyList<int> Intervals { get; } = [5, 10, 30, 60, 300];

    /// <summary>The targets, as typed.</summary>
    [ObservableProperty] public partial string Hosts { get; set; } = "";
    [ObservableProperty] public partial int IntervalSeconds { get; set; } = 10;
    /// <summary>A latency above this (ms) counts as degraded; 0: off.</summary>
    [ObservableProperty] public partial int SlowMs { get; set; } = 300;
    [ObservableProperty] public partial string Summary { get; private set; } = "";
    public ObservableCollection<MonitorRow> Rows { get; } = [];
    public ObservableCollection<MonitorEvent> Events { get; } = [];

    partial void OnHostsChanged(string value)
    {
        if (AppSettings.Current is not { } settings || HostMonitor.ParseTargets(value) is var targets && targets.SequenceEqual(settings.MonitorHosts)) return;
        settings.MonitorHosts = [.. targets];
        settings.Save();
    }

    /// <summary>Adds <paramref name="target"/> to the list (the Network home tab and Ping &amp; ports send hosts here).</summary>
    public void Add(string target)
    {
        target = target.Trim();
        if (target.Length == 0 || HostMonitor.ParseTargets(Hosts).Contains(target, StringComparer.OrdinalIgnoreCase)) return;
        Hosts = Hosts.TrimEnd() + (Hosts.Trim().Length > 0 ? "\n" : "") + target;
    }

    [RelayCommand]
    Task CheckNow() => CheckJob.RunAsync(RoundAsync);

    [RelayCommand]
    Task Start() => MonitorJob.RunAsync(async ct =>
    {
        while (true)
        {
            await RoundAsync(ct);
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, IntervalSeconds)), ct);
        }
    });

    [RelayCommand]
    void Stop() => MonitorJob.Cancel();

    [RelayCommand]
    void ClearEvents() => Events.Clear();

    [RelayCommand]
    void Remove(MonitorRow? row)
    {
        if (row is null) return;
        Rows.Remove(row);
        Hosts = string.Join("\n", HostMonitor.ParseTargets(Hosts).Where(t => !t.Equals(row.Target, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Opens the host in Ping &amp; ports.</summary>
    [RelayCommand]
    void Diagnose(MonitorRow? row)
    {
        if (row is null) return;
        Owner.OpenNetwork(w => new NetworkHostTabViewModel(w)).Host = row.Target;
    }

    async Task RoundAsync(CancellationToken ct)
    {
        var targets = HostMonitor.ParseTargets(Hosts);
        // Rows follow the list: new targets added, removed ones dropped, history kept for the rest.
        for (var i = Rows.Count - 1; i >= 0; i--)
            if (!targets.Contains(Rows[i].Target, StringComparer.OrdinalIgnoreCase)) Rows.RemoveAt(i);
        foreach (var t in targets)
            if (Rows.All(r => !r.Target.Equals(t, StringComparison.OrdinalIgnoreCase))) Rows.Add(new MonitorRow(t));
        foreach (var r in Rows) r.IsChecking = true;
        var slow = SlowMs;
        // NOTE: every host at once; a list of hundreds would want a cap on parallel checks (a SemaphoreSlim) here.
        var results = await Task.Run(() => Task.WhenAll(targets.Select(t => HostMonitor.CheckAsync(t, ct: ct))), ct);
        foreach (var check in results)
        {
            if (Rows.FirstOrDefault(r => r.Target.Equals(check.Target, StringComparison.OrdinalIgnoreCase)) is not { } row) continue;
            var before = row.State;
            row.Apply(check, slow);
            if (before is { } was && row.State is { } now && was != now) AddEvent(new(check.At, row.Target, was, now, row.Reason));
        }
        var up = Rows.Count(r => r.State == HostState.Up);
        var degraded = Rows.Count(r => r.State == HostState.Degraded);
        var down = Rows.Count(r => r.State == HostState.Down);
        Summary = $"{up} up · {degraded} degraded · {down} down · checked {DateTime.Now:T}";
    }

    void AddEvent(MonitorEvent e)
    {
        Events.Insert(0, e);
        while (Events.Count > MaxEvents) Events.RemoveAt(Events.Count - 1);
    }
}

/// <summary>A host's state change in the Host monitor's log.</summary>
public sealed record MonitorEvent(DateTimeOffset At, string Target, HostState From, HostState To, string Reason)
{
    public string Time => At.ToLocalTime().ToString("T", CultureInfo.CurrentCulture);
    public string Text => $"{Target}: {From.ToString().ToLowerInvariant()} → {To.ToString().ToLowerInvariant()}" + (Reason.Length > 0 ? $" ({Reason})" : "");
    public bool IsDown => To == HostState.Down;
    public bool IsUp => To == HostState.Up;
    public bool IsDegraded => To == HostState.Degraded;
}

/// <summary>One monitored host: last result, latency history (a gap where it didn't answer), loss and averages over the history.</summary>
public sealed partial class MonitorRow(string target) : ObservableObject
{
    const int History = 60;
    readonly List<double> _latency = [];
    int _checks, _failures;

    public string Target { get; } = target;
    [ObservableProperty] public partial HostState? State { get; private set; }
    [ObservableProperty] public partial bool IsChecking { get; set; }
    [ObservableProperty] public partial string Address { get; private set; } = "";
    [ObservableProperty] public partial string Latency { get; private set; } = "";
    [ObservableProperty] public partial string Stats { get; private set; } = "";
    [ObservableProperty] public partial string PortText { get; private set; } = "";
    [ObservableProperty] public partial string CertText { get; private set; } = "";
    [ObservableProperty] public partial string Reason { get; private set; } = "";
    [ObservableProperty] public partial string LastChecked { get; private set; } = "";
    /// <summary>Latency per check, oldest first; NaN where nothing answered (the chart leaves a gap).</summary>
    [ObservableProperty] public partial double[] LatencyHistory { get; private set; } = [];
    [ObservableProperty] public partial double LatencyMax { get; private set; } = 1;

    public bool IsUp => State == HostState.Up;
    public bool IsDegraded => State == HostState.Degraded;
    public bool IsDown => State == HostState.Down;

    partial void OnStateChanged(HostState? value)
    {
        OnPropertyChanged(nameof(IsUp));
        OnPropertyChanged(nameof(IsDegraded));
        OnPropertyChanged(nameof(IsDown));
    }

    internal void Apply(HostCheck c, int slowMs)
    {
        IsChecking = false;
        _checks++;
        if (c.Latency is null) _failures++;
        _latency.Add(c.Latency ?? double.NaN);
        if (_latency.Count > History) _latency.RemoveAt(0);
        LatencyHistory = [.. _latency];
        var answered = _latency.Where(v => !double.IsNaN(v)).ToList();
        LatencyMax = Math.Max(1, answered.DefaultIfEmpty().Max());
        var slow = slowMs > 0 && c.Latency > slowMs;
        State = c.State == HostState.Up && slow ? HostState.Degraded : c.State;
        Address = c.Address ?? "";
        Latency = c.PingMs is { } p ? Network.Ms(p) : c.ConnectMs is { } t ? $"{Network.Ms(t)} (TCP)" : c.PingStatus.Length > 0 ? c.PingStatus : "–";
        var loss = 100.0 * _failures / _checks;
        Stats = answered.Count == 0 ? $"{loss:0}% loss"
            : $"avg {Network.Ms(answered.Average())} · min {Network.Ms(answered.Min())} · max {Network.Ms(answered.Max())} · {loss:0.#}% loss of {_checks}";
        PortText = c.Port is not { } port ? "" : c.PortState switch
        {
            PortState.Open => $"{port} open · {Network.Ms(c.ConnectMs)}",
            PortState.Closed => $"{port} closed",
            PortState.NoAnswer => $"{port} no answer",
            _ => $"{port}",
        };
        CertText = c.CertProblem is { } problem ? $"Certificate: {problem}" : c.CertDaysLeft is { } days ? $"Certificate ends in {days} days" : "";
        Reason = c.Error ?? (c.PortState is PortState.Closed or PortState.NoAnswer ? PortText
            : c.CertProblem is not null || c.CertDaysLeft < HostMonitor.CertWarnDays ? CertText
            : slow ? $"slow: {Network.Ms(c.Latency)}" : c.State == HostState.Down ? "no answer" : "");
        LastChecked = c.At.ToLocalTime().ToString("T", CultureInfo.CurrentCulture);
    }
}
