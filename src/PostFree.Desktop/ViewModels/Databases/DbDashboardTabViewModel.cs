using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Sql;

namespace PostFree.Desktop.ViewModels;

public sealed record DbSessionRow(int Pid, string User, string Database, string Application, string Client, string State, string Wait,
    DateTime? QueryStart, string Query)
{
    public string Running => QueryStart is { } t && State == "active" ? Duration(DateTime.Now - t.ToLocalTime()) : "";
    public bool IsActive => State == "active";
    public bool IsIdleInTransaction => State.StartsWith("idle in transaction", StringComparison.Ordinal);
    public string QueryLine => Query.ReplaceLineEndings(" ");

    static string Duration(TimeSpan d) => d.TotalSeconds < 60 ? d.TotalSeconds.ToString("0.0 's'", CultureInfo.CurrentCulture)
        : d.TotalMinutes < 60 ? $"{(int)d.TotalMinutes}m {d.Seconds}s" : $"{(int)d.TotalHours}h {d.Minutes}m";
}

public sealed record DbLockRow(int Pid, string Type, string Mode, bool Granted, string Target, string Query)
{
    public string QueryLine => Query.ReplaceLineEndings(" ");
}

public sealed record DbSizeRow(string Name, long Bytes, double Share)
{
    public string Size => Core.Sql.SqlTypes.Size(Bytes);
}

/// <summary>
/// A PostgreSQL server at a glance: sessions (pg_stat_activity, filterable, cancel or terminate a backend), locks, database sizes,
/// and transactions per second and connections as sparklines. Refreshes every two seconds while the tab shows
/// (<see cref="Start"/> / <see cref="Stop"/> from the view); nothing runs while it is hidden.
/// </summary>
public sealed partial class DbDashboardTabViewModel : DbTabViewModel
{
    public const int Samples = 60;
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    IDisposable? _timer;
    (long Tx, DateTime At)? _last;
    List<DbSessionRow> _sessions = [];

    public DbDashboardTabViewModel(WorkspaceViewModel owner, DbConnectionModel? connection, string? database) : base(owner, connection, database)
    {
        Title = $"Dashboard · {connection?.Name ?? "…"}";
    }

    protected override void OnConnectionRestored() => Title = $"Dashboard · {Connection?.Name}";

    public override string Icon => "DataLine";
    public NetworkJob Job { get; } = new();

    public ObservableCollection<DbSessionRow> Sessions { get; } = [];
    [ObservableProperty] public partial IReadOnlyList<DbLockRow> Locks { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<DbSizeRow> Sizes { get; private set; } = [];
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial bool ShowIdle { get; set; } = true;
    [ObservableProperty] public partial DbSessionRow? SelectedSession { get; set; }

    /// <summary>The last <see cref="Samples"/> readings, oldest first.</summary>
    [ObservableProperty] public partial IReadOnlyList<double> Tps { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<double> ConnectionCounts { get; private set; } = [];
    [ObservableProperty] public partial string TpsText { get; private set; } = "–";
    [ObservableProperty] public partial string ConnectionsText { get; private set; } = "–";
    [ObservableProperty] public partial string SessionSummary { get; private set; } = "";

    /// <summary>The tab shows: refresh now and every <see cref="Interval"/>.</summary>
    public void Start()
    {
        if (_timer is not null) return;
        _timer = Ui.StartTimer(Interval, () => { if (!Job.IsBusy) _ = Refresh(); });
        _ = Refresh();
    }

    /// <summary>The tab is hidden or closed: no more polling.</summary>
    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    [RelayCommand]
    Task Refresh() => Job.RunAsync(async ct =>
    {
        if (Connection is null) return; // restored, its connection not read yet
        var (sessions, locks, sizes, counters) = await WithSessionAsync(async (_, c, token) => (
            await PostgresEngine.SessionsAsync(c, token).ConfigureAwait(false),
            await PostgresEngine.LocksAsync(c, token).ConfigureAwait(false),
            await PostgresEngine.DatabaseSizesAsync(c, token).ConfigureAwait(false),
            await PostgresEngine.CountersAsync(c, token).ConfigureAwait(false)), ct);
        static string S(object? v) => v?.ToString() ?? "";
        _sessions = [.. sessions.Select(r => new DbSessionRow(Convert.ToInt32(r[0], CultureInfo.InvariantCulture), S(r[1]), S(r[2]), S(r[3]), S(r[4]), S(r[5]), S(r[6]), r[9] as DateTime?, S(r[10])))];
        ApplyFilter();
        Locks = [.. locks.Select(r => new DbLockRow(Convert.ToInt32(r[0], CultureInfo.InvariantCulture), S(r[1]), S(r[2]), r[3] is true, S(r[4]), S(r[5])))];
        var max = Math.Max(1, sizes.Select(r => Convert.ToInt64(r[1], CultureInfo.InvariantCulture)).DefaultIfEmpty(1).Max());
        Sizes = [.. sizes.Select(r => Convert.ToInt64(r[1], CultureInfo.InvariantCulture) is var b ? new DbSizeRow(S(r[0]), b, b / (double)max) : null!)];
        var now = DateTime.UtcNow;
        if (_last is { } last && now > last.At)
        {
            var tps = Math.Max(0, (counters.Transactions - last.Tx) / (now - last.At).TotalSeconds);
            Tps = Append(Tps, tps);
            TpsText = tps.ToString("0.#", CultureInfo.CurrentCulture);
        }
        _last = (counters.Transactions, now);
        ConnectionCounts = Append(ConnectionCounts, counters.Connections);
        ConnectionsText = counters.Connections.ToString(CultureInfo.CurrentCulture);
    });

    static IReadOnlyList<double> Append(IReadOnlyList<double> list, double value) => [.. list.Skip(Math.Max(0, list.Count - Samples + 1)), value];

    partial void OnFilterChanged(string value) => ApplyFilter();
    partial void OnShowIdleChanged(bool value) => ApplyFilter();

    void ApplyFilter()
    {
        var f = Filter.Trim();
        var shown = _sessions.Where(s => (ShowIdle || s.State != "idle")
            && (f.Length == 0 || s.User.Contains(f, StringComparison.OrdinalIgnoreCase) || s.Database.Contains(f, StringComparison.OrdinalIgnoreCase)
                || s.Application.Contains(f, StringComparison.OrdinalIgnoreCase) || s.Query.Contains(f, StringComparison.OrdinalIgnoreCase)
                || s.Pid.ToString(CultureInfo.InvariantCulture) == f || s.State.Contains(f, StringComparison.OrdinalIgnoreCase))).ToList();
        var selected = SelectedSession?.Pid;
        Sessions.Clear();
        foreach (var s in shown) Sessions.Add(s);
        SelectedSession = Sessions.FirstOrDefault(s => s.Pid == selected);
        SessionSummary = $"{_sessions.Count(s => s.IsActive)} active · {_sessions.Count} sessions";
    }

    [RelayCommand] Task CancelBackend(DbSessionRow? row) => Signal(row, terminate: false);
    [RelayCommand] Task TerminateBackend(DbSessionRow? row) => Signal(row, terminate: true);

    async Task Signal(DbSessionRow? row, bool terminate)
    {
        if (row is null) return;
        var (verb, effect) = terminate ? ("Terminate", "closes its connection (an open transaction is rolled back)") : ("Cancel", "stops its running query");
        if (!await Ui.ConfirmAsync($"{verb} backend {row.Pid}", $"{verb} {row.User}'s session on {row.Database}? This {effect}.\n\n{row.QueryLine}", verb, danger: true)) return;
        await Job.RunAsync(async ct =>
        {
            var done = await WithSessionAsync((_, c, token) => PostgresEngine.SignalBackendAsync(c, row.Pid, terminate, token), ct);
            if (!done) _ = Ui.AlertAsync(verb, $"Backend {row.Pid} was not signalled (it ended, or you lack the permission).");
        });
        await Refresh();
    }

    public override void OnClosed()
    {
        Stop();
        base.OnClosed();
    }
}
