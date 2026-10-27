using System.ComponentModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

public enum SyncState { LocalOnly, Idle, Syncing, Synced, Error, Conflict }

/// <summary>One row of the environment quick peek (secrets masked).</summary>
public sealed record EnvPeekRow(string Key, string Value, bool Secret);

/// <summary>Toolbar and status bar state: sync, monitors, mocks, account, environment peek and the DEBUG stall indicator.</summary>
public sealed partial class MainViewModel
{
    static readonly TimeSpan AgoInterval = TimeSpan.FromSeconds(30);

    DispatcherTimer? _agoTimer;
    MockServerViewModel? _mocks;

    void ShellWorkspaceChanged(WorkspaceViewModel? oldValue, WorkspaceViewModel? newValue)
    {
        TrackTabs(oldValue, newValue);
        LastSynced = null;
        HookMocks(newValue?.Mocks);
        if (newValue is not null && MonitorScheduler.For(newValue) is { } scheduler)
            scheduler.RunCompleted += (_, _) => UpdateMonitorBadge();
        UpdateMonitorBadge();
        UpdateSyncState();
    }

    void OnWorkspaceStatusChanged(string? property)
    {
        if (property is nameof(WorkspaceViewModel.IsSyncing) or nameof(WorkspaceViewModel.SyncStatus) or nameof(WorkspaceViewModel.HasRemote))
            UpdateSyncState();
    }

    // ---- Sync ----

    [ObservableProperty] public partial SyncState SyncState { get; private set; }
    [ObservableProperty] public partial DateTime? LastSynced { get; private set; }

    public string SyncText => SyncState switch
    {
        SyncState.LocalOnly => "Local only",
        SyncState.Syncing => "Syncing…",
        SyncState.Synced => LastSynced is { } t ? $"Synced {Ago(t)}" : "Synced",
        SyncState.Error => "Sync failed",
        SyncState.Conflict => "Conflicts",
        _ => "Not synced yet",
    };

    public string SyncTip
    {
        get
        {
            var detail = Workspace?.SyncStatus is { Length: > 0 } s ? s : SyncState == SyncState.LocalOnly
                ? "This workspace has no server remote: publish it from Server workspaces to sync."
                : "Commit, pull and push this workspace";
            return LastSynced is { } t ? $"{detail}\nLast synced {Ago(t)} ({t:t})\nSync (Ctrl+Shift+S)" : $"{detail}\nSync (Ctrl+Shift+S)";
        }
    }

    static string Ago(DateTime t) => (DateTime.Now - t) switch
    {
        { TotalMinutes: < 1 } => "just now",
        { TotalMinutes: < 60 } d => $"{(int)d.TotalMinutes}m ago",
        { TotalHours: < 24 } d => $"{(int)d.TotalHours}h ago",
        var d => $"{(int)d.TotalDays}d ago",
    };

    /// <summary>Derived from the workspace's sync flags and status text.</summary>
    // NOTE: classifies WorkspaceViewModel.SyncStatus by its wording; a typed sync result on the workspace would replace this.
    void UpdateSyncState()
    {
        var ws = Workspace;
        var status = ws?.SyncStatus ?? "";
        var was = SyncState;
        SyncState = ws switch
        {
            null => SyncState.LocalOnly,
            { IsSyncing: true } => SyncState.Syncing,
            _ when status.Contains("conflict", StringComparison.OrdinalIgnoreCase) || status.Contains("merge", StringComparison.OrdinalIgnoreCase) => SyncState.Conflict,
            _ when status.Contains("failed", StringComparison.OrdinalIgnoreCase) || status.Contains("unavailable", StringComparison.OrdinalIgnoreCase) => SyncState.Error,
            { HasRemote: false } => SyncState.LocalOnly,
            _ when status.StartsWith("Synced", StringComparison.Ordinal) || status.StartsWith("Read-only", StringComparison.Ordinal) => SyncState.Synced,
            _ => SyncState.Idle,
        };
        if (SyncState == SyncState.Synced && (was == SyncState.Syncing || LastSynced is null))
        {
            LastSynced = DateTime.Now;
            if (_agoTimer is null)
            {
                _agoTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = AgoInterval };
                _agoTimer.Tick += (_, _) => { OnPropertyChanged(nameof(SyncText)); OnPropertyChanged(nameof(SyncTip)); };
                _agoTimer.Start();
            }
        }
        OnPropertyChanged(nameof(SyncText));
        OnPropertyChanged(nameof(SyncTip));
    }

    // ---- Monitors and mocks ----

    /// <summary>Monitors whose last local run had failed tests or errors.</summary>
    // NOTE: local runs only; server-side runs show in the Monitors window.
    [ObservableProperty] public partial int FailingMonitors { get; private set; }

    void UpdateMonitorBadge()
    {
        FailingMonitors = Workspace is { } ws && MonitorScheduler.For(ws) is { } s
            ? ws.Workspace.Monitors.Count(m => s.LastRun(m.Id) is { } r && (r.FailedTests > 0 || r.Errors > 0))
            : 0;
    }

    public bool MocksRunning => _mocks?.IsRunning == true;
    public string MocksTip => MocksRunning ? $"Mocks: serving \"{_mocks!.Collection?.Name}\" on {_mocks.Url}" : "Mocks: local mock server (stopped)";
    public string MocksPort => MocksRunning ? $":{_mocks!.Port}" : "";

    void HookMocks(MockServerViewModel? mocks)
    {
        if (_mocks == mocks) return;
        if (_mocks is not null) _mocks.PropertyChanged -= OnMocksChanged;
        _mocks = mocks;
        if (_mocks is not null) _mocks.PropertyChanged += OnMocksChanged;
        OnMocksChanged(null, new(nameof(MockServerViewModel.IsRunning)));
    }

    void OnMocksChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(MocksRunning));
        OnPropertyChanged(nameof(MocksTip));
        OnPropertyChanged(nameof(MocksPort));
    }

    // ---- Account ----

    public string Initials => Initial(session.UserLabel);

    static string Initial(string name)
    {
        var words = name.Split([' ', '.', '@', '_', '-'], StringSplitOptions.RemoveEmptyEntries);
        return words switch
        {
            [] => "?",
            [var one] => one[..1].ToUpperInvariant(),
            [var first, var second, ..] => $"{char.ToUpperInvariant(first[0])}{char.ToUpperInvariant(second[0])}",
        };
    }

    public string AccountTip => session.IsSignedIn ? $"{session.UserLabel}\n{session.ServerUrl}" : "Sign in to a PostFree server";

    void HookSession()
    {
        session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ServerSession.Me) or nameof(ServerSession.IsSignedIn))
            {
                OnPropertyChanged(nameof(Initials));
                OnPropertyChanged(nameof(AccountTip));
            }
        };
    }

    // ---- Environment peek ----

    /// <summary>The active environment's enabled variables with current values; secrets masked.</summary>
    public IReadOnlyList<EnvPeekRow> PeekEnvironment()
    {
        if (Workspace is not { ActiveEnvironment: { } env } ws) return [];
        var current = ws.State.CurrentValues(env.Id);
        return [.. env.Variables.Where(v => v.Enabled && v.Key.Length > 0).Select(v =>
            new EnvPeekRow(v.Key, v.Secret ? "••••••" : current.GetValueOrDefault(v.Key) ?? v.Value, v.Secret))];
    }

    // ---- UI stall indicator (DEBUG, --perf) ----

    /// <summary>"UI stall 120 ms" for a few seconds after the dispatcher was blocked over 50 ms; DEBUG builds with --perf only.</summary>
    [ObservableProperty] public partial string StallText { get; private set; } = "";

    [System.Diagnostics.Conditional("DEBUG")]
    public void StartStallWatch()
    {
        if (!Perf.Enabled) return;
        var interval = TimeSpan.FromMilliseconds(100);
        var last = Perf.Now;
        var clearAt = DateTime.MaxValue;
        var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = interval };
        timer.Tick += (_, _) =>
        {
            var late = System.Diagnostics.Stopwatch.GetElapsedTime(last).TotalMilliseconds - interval.TotalMilliseconds;
            last = Perf.Now;
            if (late > 50)
            {
                StallText = $"UI stall {late:0} ms";
                Perf.Log("UI stall", late);
                clearAt = DateTime.Now.AddSeconds(5);
            }
            else if (DateTime.Now > clearAt) { StallText = ""; clearAt = DateTime.MaxValue; }
        };
        timer.Start();
    }
}
