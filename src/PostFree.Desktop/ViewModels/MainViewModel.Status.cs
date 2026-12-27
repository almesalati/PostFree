using System.ComponentModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

public enum SyncState { LocalOnly, Idle, Syncing, Synced, Error, Conflict }

/// <summary>One row of the environment quick peek; <see cref="Commit"/> keeps an edited value as the current value (the view masks secrets).</summary>
public sealed partial class EnvPeekRow(WorkspaceViewModel workspace, EnvironmentModel? environment, string key, string value, bool secret) : ObservableObject
{
    string _saved = value;

    public string Key => key;
    public bool Secret => secret;
    [ObservableProperty] public partial string Value { get; set; } = value;
    /// <summary>The peek's search, for the matches shown in the name.</summary>
    [ObservableProperty] public partial Regex? Pattern { get; set; }

    public bool Matches(string search) => Key.Contains(search, StringComparison.OrdinalIgnoreCase) || !Secret && Value.Contains(search, StringComparison.OrdinalIgnoreCase);

    public void Commit()
    {
        if (Value == _saved) return;
        workspace.SetCurrentValue(Key, Value, environment);
        _saved = Value = workspace.EffectiveValue(Key, environment) ?? "";
    }

    public void Revert() => Value = _saved;
}

/// <summary>Toolbar and status bar state: sync, monitors, mocks, account, environment peek and the DEBUG stall indicator.</summary>
public sealed partial class MainViewModel
{
    static readonly TimeSpan AgoInterval = TimeSpan.FromSeconds(30);

    IDisposable? _agoTimer;
    MockServerViewModel? _mocks;

    void ShellWorkspaceChanged(WorkspaceViewModel? oldValue, WorkspaceViewModel? newValue)
    {
        TrackTabs(oldValue, newValue);
        LastSynced = null;
        HookMocks(newValue?.Mocks);
        WeakReferenceMessenger.Default.UnregisterAll(this);
        if (newValue is not null)
        {
            WeakReferenceMessenger.Default.Register<MainViewModel, WorkspaceChanged>(this, static (main, m) => main.OnModelChanged(m));
            if (MonitorScheduler.For(newValue) is { } scheduler)
            {
                scheduler.RunCompleted += (_, _) => UpdateMonitorBadge();
                scheduler.RunsLoaded += UpdateMonitorBadge;
                newValue.Sidebar.RefreshMonitors(); // it was built before the scheduler
            }
        }
        UpdateMonitorBadge();
        UpdateSyncState();
    }

    void OnModelChanged(WorkspaceChanged m)
    {
        if (m.Workspace != Workspace) return;
        if (m.Item is MonitorModel or null) UpdateMonitorBadge();
        if (m.Item is null || m.Item == _mocks?.Collection) OnPropertyChanged(nameof(MocksTip));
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

    internal static string Ago(DateTime t) => (DateTime.Now - t) switch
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
            _agoTimer ??= Ui.StartTimer(AgoInterval, () => { OnPropertyChanged(nameof(SyncText)); OnPropertyChanged(nameof(SyncTip)); }, UiPriority.Background);
        }
        OnPropertyChanged(nameof(SyncText));
        OnPropertyChanged(nameof(SyncTip));
    }

    // ---- Monitors and mocks ----

    /// <summary>Enabled monitors whose last local run had failed tests or errors.</summary>
    // NOTE: local runs only; server-side runs show in the Monitors window.
    [ObservableProperty] public partial int FailingMonitors { get; private set; }

    void UpdateMonitorBadge()
    {
        FailingMonitors = Workspace is { } ws && MonitorScheduler.For(ws) is { } s
            ? ws.Workspace.Monitors.Count(m => m.Enabled && s.LastRun(m.Id) is { } r && (r.FailedTests > 0 || r.Errors > 0))
            : 0;
    }

    public bool MocksRunning => _mocks?.IsRunning == true;
    public string MocksTip => MocksRunning ? $"Mocks: serving \"{_mocks!.Collection?.Name}\" on {_mocks.Url}" : "Mocks: local mock server (stopped)";
    public string MocksPort => MocksRunning ? $":{_mocks!.Port}" : "";

    internal void HookMocks(MockServerViewModel? mocks)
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
                OnServerRoleChanged();
            }
        };
    }

    // ---- Environment peek ----

    /// <summary>The active environment's enabled variables with current values, plus keys only a script set (pf.environment.set);
    /// with no environment selected, the values scripts kept for "No environment".</summary>
    public IReadOnlyList<EnvPeekRow> PeekEnvironment()
    {
        if (Workspace is not { } ws) return [];
        var env = ws.ActiveEnvironment;
        var current = ws.State.CurrentValues(env?.Id ?? LocalState.NoEnvironmentScope);
        var defined = env?.Variables ?? [];
        return [.. defined.Where(v => v.Enabled && v.Key.Length > 0).Select(v =>
                new EnvPeekRow(ws, env, v.Key, current.GetValueOrDefault(v.Key) ?? v.Value, v.Secret)),
            .. current.Where(kv => defined.All(v => v.Key != kv.Key)).Select(kv => new EnvPeekRow(ws, env, kv.Key, kv.Value, false))];
    }
}
