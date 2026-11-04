using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Server;

namespace PostFree.Desktop.ViewModels;

public sealed class ServerLogRow(ServerLogEntryDto e)
{
    public ServerLogEntryDto Entry => e;
    public long Id => e.Id;
    public string TimeText { get; } = e.Time.ToLocalTime().ToString("HH:mm:ss.fff");
    public string LevelText => e.Level switch
    {
        ServerLogLevel.Trace => "TRACE",
        ServerLogLevel.Debug => "DEBUG",
        ServerLogLevel.Information => "INFO",
        ServerLogLevel.Warning => "WARN",
        ServerLogLevel.Error => "ERROR",
        _ => "CRIT",
    };
    public bool IsProblem => e.Level >= ServerLogLevel.Warning;
    public string ShortCategory => e.Category[(e.Category.LastIndexOf('.') + 1)..];
    public string Category => e.Category;
    /// <summary>First line only; the details pane shows all of it.</summary>
    public string Summary { get; } = FirstLine(e.Message) + (e.Exception is null ? "" : $"  [{FirstLine(e.Exception)}]");

    public string Details
    {
        get
        {
            var sb = new StringBuilder()
                .Append(e.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff zzz")).Append("  ").Append(e.Level).Append('\n')
                .Append(e.Category).Append(" [").Append(e.EventId).Append(e.EventName is { } n ? $" {n}" : "").Append("]\n");
            if (e.TraceId is { } t) sb.Append("Trace ").Append(t).Append('\n');
            if (e.Scope is { } s) sb.Append("Scope ").Append(s).Append('\n');
            sb.Append('\n').Append(e.Message).Append('\n');
            if (e.Exception is { } x) sb.Append('\n').Append(x).Append('\n');
            return sb.ToString();
        }
    }

    /// <summary>One line per entry for export.</summary>
    public string Line => $"{e.Time:O} {LevelText,-5} {e.Category}[{e.EventId}] {e.Message}{(e.Exception is null ? "" : "\n" + e.Exception)}";

    static string FirstLine(string text) => text.IndexOfAny(['\r', '\n']) is var i and >= 0 ? text[..i] : text;
}

/// <summary>A minimum-level filter chip of the Logs section.</summary>
public sealed partial class LogLevelChip(ServerLogLevel? level, string label, string tip) : ObservableObject
{
    public ServerLogLevel? Level => level;
    public string Label => label;
    public string Tip => tip;
    [ObservableProperty] public partial bool IsActive { get; set; }
}

/// <summary>
/// Logs section: the newest page of the server log for the filters, older pages on demand, and new entries live through the hub
/// (own connection, opened when the section is first shown, closed with the window). Live entries are filtered here like the server
/// filters a page, deduplicated by id, and held while paused. The list keeps at most <see cref="MaxLogRows"/> rows.
/// </summary>
public sealed partial class ServerAdminViewModel
{
    const int LogPageSize = 500, MaxLogRows = 10_000;

    readonly List<ServerLogEntryDto> _pendingLogs = [];
    RealtimeClient? _live;
    CancellationTokenSource? _logFilterDelay;
    long _lastLogId;
    int _logsSeq;
    bool _logsLoading;

    public AdminSectionState LogsState { get; } = new();

    public RowList<ServerLogRow> LogEntries { get; } = [];

    /// <summary>Raised after live rows were appended (the view scrolls to the end while following).</summary>
    public event Action? LogsAppended;

    public LogLevelChip[] LogLevels { get; } =
    [
        new(null, "All", "Every level the server logs") { IsActive = true },
        new(ServerLogLevel.Information, "Info", "Information and above"),
        new(ServerLogLevel.Warning, "Warning", "Warnings and above"),
        new(ServerLogLevel.Error, "Error", "Errors and critical failures"),
    ];

    ServerLogLevel? MinLevel => LogLevels.FirstOrDefault(c => c.IsActive)?.Level;

    [ObservableProperty] public partial string LogCategory { get; set; } = "";

    [ObservableProperty] public partial string LogSearch { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadOlderLogsCommand))]
    public partial bool HasOlderLogs { get; private set; }

    [ObservableProperty] public partial string LogsSummary { get; private set; } = "";

    /// <summary>Scroll to new entries as they arrive.</summary>
    [ObservableProperty] public partial bool IsFollowing { get; set; } = true;

    /// <summary>Hold new entries (counted in <see cref="PendingText"/>) until resumed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PauseText))]
    public partial bool IsPaused { get; set; }

    public string PauseText => IsPaused ? "Resume" : "Pause";

    [ObservableProperty] public partial string PendingText { get; private set; } = "";

    [ObservableProperty] public partial string LiveText { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedLog), nameof(LogDetail))]
    [NotifyCanExecuteChangedFor(nameof(CopyLogCommand))]
    public partial ServerLogRow? SelectedLog { get; set; }

    public bool HasSelectedLog => SelectedLog is not null;
    public string LogDetail => SelectedLog?.Details ?? "";

    partial void OnLogCategoryChanged(string value) => ReloadLogsSoon();
    partial void OnLogSearchChanged(string value) => ReloadLogsSoon();

    partial void OnIsPausedChanged(bool value)
    {
        if (!value) FlushPendingLogs();
    }

    [RelayCommand]
    Task SelectLevel(LogLevelChip? chip)
    {
        if (chip is null) return Task.CompletedTask;
        foreach (var c in LogLevels) c.IsActive = false;
        chip.IsActive = true; // also re-checks a chip clicked while active (the click unchecked it)
        return LoadLogsAsync();
    }

    [RelayCommand] void TogglePause() => IsPaused = !IsPaused;

    /// <summary>Debounced: the page reloads 300 ms after the last keystroke.</summary>
    void ReloadLogsSoon()
    {
        _logFilterDelay?.Cancel();
        _logFilterDelay?.Dispose();
        var cts = _logFilterDelay = new();
        _ = Task.Delay(300, cts.Token).ContinueWith(t => { if (!t.IsCanceled) Ui.Post(() => _ = LoadLogsAsync()); }, TaskScheduler.Default);
    }

    Task LoadLogsAsync()
    {
        var seq = ++_logsSeq;
        var (level, category, search) = (MinLevel, LogCategory.Trim(), LogSearch.Trim());
        _logsLoading = true;
        return RunAsync(LogsState, async () =>
        {
            try
            {
                await StartLiveLogAsync(); // first, so nothing logged meanwhile is missed (duplicates are dropped by id)
                var page = await Client.AdminLogsAsync(level, category, search, take: LogPageSize);
                if (seq != _logsSeq) return; // a newer filter won
                _pendingLogs.RemoveAll(e => e.Id <= (page.Items.Count > 0 ? page.Items[^1].Id : 0) || !Matches(e));
                LogEntries.ReplaceAll(page.Items.Select(e => new ServerLogRow(e)));
                _lastLogId = page.Items.Count > 0 ? page.Items[^1].Id : 0; // nothing matched yet: every live match is new
                HasOlderLogs = page.HasMore;
                LogsSummary = page.Total == 0 ? "No entries match." : $"{page.Total:N0} matching entries in the server's buffer";
                SelectedLog = null;
            }
            finally
            {
                if (seq == _logsSeq) _logsLoading = false;
            }
            if (!IsPaused) FlushPendingLogs();
            LogsAppended?.Invoke();
        });
    }

    [RelayCommand(CanExecute = nameof(HasOlderLogs))]
    Task LoadOlderLogs()
    {
        var room = Math.Min(LogPageSize, MaxLogRows - LogEntries.Count);
        if (LogEntries.Count == 0 || room <= 0) return Task.CompletedTask;
        var seq = _logsSeq;
        var before = LogEntries[0].Id;
        return RunAsync(LogsState, async () =>
        {
            var page = await Client.AdminLogsAsync(MinLevel, LogCategory.Trim(), LogSearch.Trim(), beforeId: before, take: room);
            if (seq != _logsSeq) return;
            LogEntries.InsertRange(0, [.. page.Items.Select(e => new ServerLogRow(e))]);
            HasOlderLogs = page.HasMore && LogEntries.Count < MaxLogRows;
        });
    }

    async Task StartLiveLogAsync()
    {
        if (_live is not null || _closed) return;
        var client = Client;
        var live = _live = new RealtimeClient(new Uri(ServerUrl.TrimEnd('/') + "/"), async () => await client.GetAccessTokenAsync().ConfigureAwait(false));
        live.ServerLog += batch => Ui.Post(() => OnLiveLog(batch));
        live.Reconnected += () => Ui.Post(() => _ = CatchUpLogsAsync());
        LiveText = "Connecting…";
        try
        {
            await live.StartAsync();
            await live.WatchServerLogAsync();
            LiveText = _closed ? "" : "Live";
        }
        catch (Exception ex) when (IsServerError(ex) || ex is IOException or TimeoutException or System.Net.WebSockets.WebSocketException)
        {
            LiveText = $"No live updates: {ex.Message}";
            if (_live == live) _live = null;
            await live.DisposeAsync();
        }
        catch (Exception) when (_closed) { } // the window closed while connecting; StopLiveLogAsync disposed it
        if (_closed) await StopLiveLogAsync();
    }

    async Task StopLiveLogAsync()
    {
        if (_live is not { } live) return;
        _live = null;
        await live.DisposeAsync();
    }

    /// <summary>After a reconnect: what was logged while the connection was down.</summary>
    async Task CatchUpLogsAsync()
    {
        if (_closed || _lastLogId == 0) return;
        try
        {
            var page = await Client.AdminLogsAsync(MinLevel, LogCategory.Trim(), LogSearch.Trim(), afterId: _lastLogId, take: LogPageSize);
            OnLiveLog(page.Items);
        }
        catch (Exception ex) when (IsServerError(ex)) { LiveText = $"Live, but missed entries: {ex.Message}"; }
    }

    void OnLiveLog(IReadOnlyList<ServerLogEntryDto> batch)
    {
        if (_closed) return;
        foreach (var e in batch)
            if (e.Id > _lastLogId && Matches(e)) _pendingLogs.Add(e);
        if (_pendingLogs.Count > MaxLogRows) _pendingLogs.RemoveRange(0, _pendingLogs.Count - MaxLogRows);
        if (!IsPaused && !_logsLoading) FlushPendingLogs();
        else PendingText = _pendingLogs.Count == 0 ? "" : $"{_pendingLogs.Count:N0} new";
    }

    void FlushPendingLogs()
    {
        var rows = _pendingLogs.Where(e => e.Id > _lastLogId).OrderBy(e => e.Id).Select(e => new ServerLogRow(e)).ToList();
        _pendingLogs.Clear();
        PendingText = "";
        if (rows.Count == 0) return;
        _lastLogId = rows[^1].Id;
        var over = LogEntries.Count + rows.Count - MaxLogRows;
        if (over > 0)
        {
            LogEntries.RemoveFirst(over);
            HasOlderLogs = true;
        }
        LogEntries.AddRange(rows);
        LogsAppended?.Invoke();
    }

    /// <summary>The server's filter semantics (minimum level, category and text as case-insensitive substrings).</summary>
    bool Matches(ServerLogEntryDto e)
    {
        var (category, search) = (LogCategory.Trim(), LogSearch.Trim());
        return (MinLevel is not { } min || e.Level >= min) &&
               (category.Length == 0 || e.Category.Contains(category, StringComparison.OrdinalIgnoreCase)) &&
               (search.Length == 0 || e.Message.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                e.Exception?.Contains(search, StringComparison.OrdinalIgnoreCase) == true ||
                e.Category.Contains(search, StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand(CanExecute = nameof(HasSelectedLog))]
    Task CopyLog() => SelectedLog is { } row ? Ui.CopyTextAsync(row.Details) : Task.CompletedTask;

    /// <summary>Writes the listed entries to a text file, off the UI thread.</summary>
    [RelayCommand]
    async Task ExportLogs()
    {
        if (LogEntries.Count == 0) return;
        var rows = LogEntries.ToArray();
        if (await Ui.PickSaveFileAsync("Export server log", $"postfree-server-{DateTime.Now:yyyyMMdd-HHmmss}.log", "Log files|*.log|Text files|*.txt") is not { } path)
            return;
        try
        {
            await Task.Run(async () =>
            {
                await using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
                foreach (var row in rows) await writer.WriteLineAsync(row.Line);
            });
            LogsState.Error = "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogsState.Error = $"Couldn't export: {ex.Message}";
        }
    }
}
