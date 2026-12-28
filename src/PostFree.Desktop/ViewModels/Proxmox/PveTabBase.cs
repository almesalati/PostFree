using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>A task in a details tab's Tasks list.</summary>
public sealed record PveTaskRow(PveTask Task)
{
    public string Title => $"{Task.Type} {Task.Id}".Trim();
    public string Started => Task.StartTime is { } t ? DateTimeOffset.FromUnixTimeSeconds(t).ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "";
    public bool IsRunning => Task.Status is null && Task.EndTime is null;
    public bool IsFailed => !IsRunning && Task.Status != "OK" && Task.Status?.StartsWith("WARNINGS", StringComparison.Ordinal) != true;
    public bool IsOk => !IsRunning && !IsFailed;
    public string Status => IsRunning ? "running" : Task.Status ?? "";
    public string Detail => $"{Task.User} on {Task.Node}";
}

/// <summary>
/// Base of the Proxmox details tabs (a guest, a node): the connection by id, a live refresh while the tab shows (the section on
/// screen; the shared poll at the pane's pace, charts every minute, the task list and a running task's log each tick), the charts
/// from rrddata, and the Tasks section.
/// </summary>
public abstract partial class PveTabBase : TabViewModel
{
    IDisposable? _timer;
    DateTime _due, _chartsDue;
    int _logLines;

    protected PveTabBase(WorkspaceViewModel owner, Guid connectionId) : base(owner)
    {
        ConnectionId = connectionId;
        Proxmox.Polled += OnPolled;
    }

    public Guid ConnectionId { get; }
    public ProxmoxViewModel Proxmox => Owner.Proxmox;
    public PveSession? Session => Proxmox.Session(ConnectionId);

    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string? Error { get; protected set; }

    public IReadOnlyList<PveTimeframe> Timeframes { get; } = [PveTimeframe.Hour, PveTimeframe.Day, PveTimeframe.Week];
    [ObservableProperty] public partial PveTimeframe Timeframe { get; set; } = PveTimeframe.Hour;
    public ObservableCollection<BrokerChart> Charts { get; } = [];

    [ObservableProperty] public partial IReadOnlyList<PveTaskRow> Tasks { get; private set; } = [];
    [ObservableProperty] public partial PveTaskRow? SelectedTask { get; set; }
    [ObservableProperty] public partial string TaskLog { get; private set; } = "";

    /// <summary>The Tasks section's index in <see cref="TabViewModel.SubTab"/>; the metrics show on <see cref="ChartsTab"/>.</summary>
    protected abstract int TasksTab { get; }
    protected abstract int ChartsTab { get; }

    partial void OnTimeframeChanged(PveTimeframe value) => Soon(charts: true);

    partial void OnSelectedTaskChanged(PveTaskRow? value)
    {
        (TaskLog, _logLines) = ("", 0);
        if (value is not null) Soon();
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(SubTab)) Soon(charts: SubTab == ChartsTab);
    }

    /// <summary>Refreshes at the next tick (charts too when <paramref name="charts"/>).</summary>
    protected void Soon(bool charts = false)
    {
        _due = DateTime.UtcNow;
        if (charts) _chartsDue = DateTime.UtcNow;
    }

    void OnPolled(PveSession s)
    {
        if (s.Connection.Id == ConnectionId) OnSessionPolled(s);
    }

    /// <summary>The shared poll put new values in the rows: the summary follows (UI thread).</summary>
    protected virtual void OnSessionPolled(PveSession s) { }

    // ---- Live refresh ----

    public void Start()
    {
        if (_timer is not null) return;
        _timer = Ui.StartTimer(TimeSpan.FromSeconds(1), Tick);
        Soon(charts: true);
        Tick();
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    void Tick()
    {
        if (IsBusy || DateTime.UtcNow < _due || Ui.IsMinimized) return;
        _ = RefreshNow(false);
    }

    /// <summary>F5 / the Refresh button: everything on screen again, lists included.</summary>
    [RelayCommand]
    Task Refresh() => RefreshNow(true);

    async Task RefreshNow(bool all)
    {
        if (Session is not { } s)
        {
            if (!Proxmox.IsLoaded) return; // a restored tab: the connections are still being read, the next tick tries again
            Error = "This connection is no longer in the workspace.";
            return;
        }
        IsBusy = true;
        _due = DateTime.MaxValue;
        try
        {
            var client = Proxmox.Client(s);
            if (DateTime.UtcNow >= s.Due && !s.IsPaused) await Proxmox.PollAsync(s); // the pane's poll, at its pace, when the pane doesn't run it
            var charts = all || SubTab == ChartsTab && DateTime.UtcNow >= _chartsDue;
            await RefreshCoreAsync(client, s, all, charts);
            if (SubTab == TasksTab) await RefreshTasksAsync(client);
            Error = s.Error;
        }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex)) { Error = ex.Message; }
        finally
        {
            IsBusy = false;
            _due = DateTime.UtcNow.AddSeconds(ProxmoxViewModel.PollSeconds);
        }
    }

    /// <summary>Reads the section on screen; <paramref name="all"/>: lists too (F5, after an action); <paramref name="charts"/>: the charts are due.</summary>
    protected abstract Task RefreshCoreAsync(PveClient client, PveSession s, bool all, bool charts);

    /// <summary>Is this task one of the tab's (its guest's, its node's)?</summary>
    protected abstract bool Mine(PveTask task);

    async Task RefreshTasksAsync(PveClient client)
    {
        var tasks = await client.ClusterTasksAsync(CancellationToken.None);
        var rows = tasks.Where(Mine).Take(200).Select(t => new PveTaskRow(t)).ToList();
        // Rows are records: an unchanged list (and the selected task, while it runs) stays as it is, so the list keeps its selection.
        if (!rows.SequenceEqual(Tasks))
        {
            var keep = SelectedTask?.Task.Upid;
            Tasks = rows;
            SelectedTask = keep is null ? null : rows.FirstOrDefault(r => r.Task.Upid == keep);
        }
        if (SelectedTask is not { } selected) return;
        if (_logLines > 0 && !selected.IsRunning) return; // read once it ended
        var lines = await client.TaskLogAsync(selected.Task.Upid, _logLines, CancellationToken.None);
        if (lines.Length == 0) return;
        var text = new StringBuilder(TaskLog);
        foreach (var l in lines) text.Append(l.Text).Append('\n');
        (TaskLog, _logLines) = (text.ToString(), _logLines + lines.Length);
    }

    /// <summary>Runs a Proxmox task from the tab (progress on the guest's row), then reads the lists again.</summary>
    protected async Task<bool> RunAsync(PveRow? row, string busy, string what, Func<PveClient, CancellationToken, Task<string?>> start)
    {
        if (Session is not { } s) return false;
        var ok = await Proxmox.RunTaskAsync(s, row, busy, what, start);
        await RefreshNow(true);
        return ok;
    }

    // ---- Charts ----

    /// <summary>The metrics as chart cards (CPU, memory, network, disk or load), from one rrddata read; due again in a minute.</summary>
    protected void ShowCharts(PveRrdPoint[] points, bool node)
    {
        _chartsDue = DateTime.UtcNow.AddMinutes(1);
        var step = Timeframe switch { PveTimeframe.Day => 1800, PveTimeframe.Week => 10800, _ => 60 };
        // rrddata gives ~70 points; the chart shows its last Samples.
        var recent = points.Length > BrokerChart.Samples ? points[^BrokerChart.Samples..] : points;
        List<(string Title, RabbitUnit Unit, (string Name, Func<PveRrdPoint, double?> Get)[] Lines)> defs =
        [
            ("CPU %", RabbitUnit.Count, [("CPU", p => p.Cpu * 100)]),
            ("Memory", RabbitUnit.Bytes, [("Used", p => p.Memory), ("Total", p => p.MemoryTotal)]),
            ("Network", RabbitUnit.ByteRate, [("In", p => p.NetIn), ("Out", p => p.NetOut)]),
            node ? ("Load and IO wait", RabbitUnit.Count, [("Load", p => p.LoadAvg), ("IO wait %", p => p.IoWait * 100)])
                : ("Disk IO", RabbitUnit.ByteRate, [("Read", p => p.DiskRead), ("Write", p => p.DiskWrite)]),
        ];
        for (var i = 0; i < defs.Count; i++)
        {
            var (title, unit, lineDefs) = defs[i];
            var chart = Charts.FirstOrDefault(c => c.Title == title);
            if (chart is null) Charts.Insert(Math.Min(i, Charts.Count), chart = new BrokerChart(title, unit));
            var lines = lineDefs.Select((d, slot) =>
            {
                var values = recent.Select(p => d.Get(p) ?? 0).ToArray();
                return new BrokerChartLine(d.Name, slot) { Values = values, Text = values.Length == 0 ? "–" : RabbitCharts.Format(unit, values[^1]) };
            }).ToList();
            chart.Set(lines, step);
        }
    }

    // ---- Tab plumbing ----

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Title;
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => throw new NotSupportedException();

    public override void OnClosed()
    {
        Stop();
        Proxmox.Polled -= OnPolled;
        base.OnClosed();
    }
}
