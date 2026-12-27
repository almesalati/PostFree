using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using PostFree.Core.Model;
using PostFree.Core.Server;

namespace PostFree.Desktop.ViewModels;

/// <summary>A folder choice in the monitor editor; <see cref="Folder"/> null = the whole collection.</summary>
public sealed record MonitorFolderOption(Folder? Folder, string Label);

/// <summary>One row of the monitor list.</summary>
public sealed class MonitorItemViewModel(MonitorModel monitor) : ObservableObject
{
    Workspace? _ws;
    MonitorRunDto? _last;

    public MonitorModel Monitor { get; private set; } = monitor;

    public string Name => Monitor.Name;
    public string Target => _ws is null ? "" : MonitorsViewModel.TargetLabel(_ws, Monitor);
    public string EnvironmentName => _ws?.Environments.FirstOrDefault(e => e.Id == Monitor.EnvironmentId)?.Name ?? "No environment";
    public string Interval => $"every {Monitor.IntervalMinutes} min";
    public bool Enabled => Monitor.Enabled;
    public bool LastFailed => _last is { } r && MonitorsViewModel.IsFailed(r);
    public string LastStatus => _last is not { } r ? "Never run" : $"{(LastFailed ? "Failed" : "Passed")} {r.StartedAt.ToLocalTime():g}";

    public void Update(MonitorModel monitor, Workspace ws, MonitorRunDto? last)
    {
        (Monitor, _ws, _last) = (monitor, ws, last);
        OnPropertyChanged(string.Empty);
    }
}

/// <summary>A per-request row of a run.</summary>
public sealed record MonitorResultRow(string Name, int? StatusCode, string Status, long Ms, string FailedTests, string? Error);

/// <summary>One run (local or server) in the history.</summary>
public sealed class MonitorRunViewModel(MonitorRunDto run, string source)
{
    public MonitorRunDto Run => run;
    public string Source => source;
    public string Time => run.StartedAt.ToLocalTime().ToString("g");
    public string Duration => $"{run.Duration.TotalSeconds:0.0} s";
    public bool Failed => MonitorsViewModel.IsFailed(run);
    public string Summary => $"{run.PassedTests}/{run.TotalTests} tests passed · {run.FailedTests} failed · {run.Errors} error(s)";
    public IReadOnlyList<MonitorResultRow> Results { get; } = [.. run.Results.Select(r => new MonitorResultRow(
        r.Name, r.Status, r.Status?.ToString() ?? "—", r.Ms, string.Join(", ", r.FailedTests), r.Error))];
}

/// <summary>The Monitors window of one workspace: list, editor, run history and "Run now".</summary>
public sealed partial class MonitorsViewModel : ObservableObject, IRecipient<WorkspaceChanged>, IDisposable
{
    const int ServerHistory = 20;
    readonly WorkspaceViewModel _ws;
    readonly MonitorScheduler _scheduler;
    readonly Dictionary<Guid, MonitorRunDto> _serverLast = [];
    bool _loading;

    public MonitorsViewModel(MonitorScheduler scheduler, Folder? collection)
    {
        (_scheduler, _ws) = (scheduler, scheduler.Workspace);
        _scheduler.RunCompleted += OnRunCompleted;
        _scheduler.RunsLoaded += Refresh;
        WeakReferenceMessenger.Default.Register(this);
        Refresh();
        Focus(collection);
        _ = LoadServerLastRunsAsync();
    }

    public void Dispose()
    {
        _scheduler.RunCompleted -= OnRunCompleted;
        _scheduler.RunsLoaded -= Refresh;
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }

    /// <summary>Monitors changed (here, by a teammate or a pull): the open window shows it.</summary>
    public void Receive(WorkspaceChanged m)
    {
        if (m.Workspace == _ws && m.Item is MonitorModel or null) Refresh();
    }

    static readonly Dictionary<WorkspaceViewModel, MonitorsViewModel> Shown = [];

    /// <summary>Shows (or brings forward) the workspace's modeless Monitors window; <paramref name="collection"/> focuses its monitor.</summary>
    public static void Open(WorkspaceViewModel workspace, Folder? collection)
    {
        if (Shown.TryGetValue(workspace, out var open))
        {
            open.Refresh();
            open.Focus(collection);
            Ui.Show(open);
            return;
        }
        if (MonitorScheduler.For(workspace) is not { } scheduler) return;
        var vm = Shown[workspace] = new MonitorsViewModel(scheduler, collection);
        Ui.Show(vm, () =>
        {
            vm.Dispose();
            Shown.Remove(workspace);
        });
    }

    public static void CloseFor(WorkspaceViewModel workspace)
    {
        if (Shown.TryGetValue(workspace, out var open)) Ui.Close(open);
    }

    public ObservableCollection<MonitorItemViewModel> Items { get; } = [];
    public ObservableCollection<MonitorRunViewModel> Runs { get; } = [];

    [ObservableProperty] public partial IReadOnlyList<Folder> Collections { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<EnvironmentModel> Environments { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEditor))]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand), nameof(RunLocalCommand), nameof(RunOnServerCommand))]
    public partial MonitorItemViewModel? Selected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEditor))]
    public partial bool IsNew { get; private set; }

    public bool HasEditor => Selected is not null || IsNew;

    // Editor
    [ObservableProperty] public partial string EditName { get; set; } = "";
    [ObservableProperty] public partial Folder? EditCollection { get; set; }
    [ObservableProperty] public partial IReadOnlyList<MonitorFolderOption> FolderOptions { get; private set; } = [];
    [ObservableProperty] public partial MonitorFolderOption? EditFolder { get; set; }
    [ObservableProperty] public partial EnvironmentModel? EditEnvironment { get; set; }
    [ObservableProperty] public partial int EditInterval { get; set; } = 60;
    [ObservableProperty] public partial bool EditEnabled { get; set; } = true;
    [ObservableProperty] public partial bool ServerOnly { get; set; }

    public bool IsLinked => _scheduler.ServerWorkspaceId is not null;
    bool CanUseServer => IsLinked && _scheduler.Session is { IsSignedIn: true };

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunLocalCommand), nameof(RunOnServerCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial string? FailureMessage { get; set; }
    [ObservableProperty] public partial bool IsFailureOpen { get; set; }

    public static bool IsFailed(MonitorRunDto run) => run.FailedTests > 0 || run.Errors > 0;

    public static string TargetLabel(Workspace ws, MonitorModel m)
    {
        var collection = ws.Collections.FirstOrDefault(c => c.Id == m.CollectionId);
        if (collection is null) return "(missing collection)";
        if (m.FolderId is not { } folderId) return collection.Name;
        var folder = ws.AllItems().OfType<Folder>().FirstOrDefault(f => f.Id == folderId && f.Collection == collection);
        return folder is null ? $"{collection.Name} / (missing folder)" : string.Join(" / ", folder.Chain().Select(i => i.Name));
    }

    /// <summary>Re-syncs the list with the workspace (a pull may have replaced the monitor objects). Keeps the selection and editor.</summary>
    public void Refresh()
    {
        var ws = _ws.Workspace;
        Collections = [.. ws.Collections];
        Environments = [WorkspaceViewModel.NoEnvironment, .. ws.Environments];
        for (var i = Items.Count - 1; i >= 0; i--)
            if (!ws.Monitors.Any(m => m.Id == Items[i].Monitor.Id)) Items.RemoveAt(i);
        foreach (var m in ws.Monitors)
        {
            var item = Items.FirstOrDefault(i => i.Monitor.Id == m.Id);
            if (item is null) Items.Add(item = new MonitorItemViewModel(m));
            item.Update(m, ws, LastRun(m.Id));
        }
        OnPropertyChanged(nameof(IsLinked));
        RunOnServerCommand.NotifyCanExecuteChanged();
    }

    MonitorRunDto? LastRun(Guid id)
    {
        var local = _scheduler.LastRun(id);
        var server = _serverLast.GetValueOrDefault(id);
        return local is null ? server : server is null || local.StartedAt >= server.StartedAt ? local : server;
    }

    /// <summary>Selects the monitor for <paramref name="collection"/>, or starts a new one for it.</summary>
    public void Focus(Folder? collection)
    {
        if (collection is null)
        {
            Selected ??= Items.FirstOrDefault();
            return;
        }
        if (Items.FirstOrDefault(i => i.Monitor.CollectionId == collection.Id) is { } item) Selected = item;
        else New(collection);
    }

    MonitorModel? Current => Selected is { } s ? _ws.Workspace.Monitors.FirstOrDefault(m => m.Id == s.Monitor.Id) : null;

    partial void OnSelectedChanged(MonitorItemViewModel? value)
    {
        if (value is null) return;
        IsNew = false;
        LoadEditor(value.Monitor);
        _ = LoadHistory();
    }

    void LoadEditor(MonitorModel m)
    {
        _loading = true;
        EditName = m.Name;
        EditCollection = Collections.FirstOrDefault(c => c.Id == m.CollectionId);
        EditFolder = FolderOptions.FirstOrDefault(o => o.Folder?.Id == m.FolderId) ?? FolderOptions.FirstOrDefault();
        EditEnvironment = Environments.FirstOrDefault(e => e.Id == m.EnvironmentId) ?? WorkspaceViewModel.NoEnvironment;
        EditInterval = m.IntervalMinutes;
        EditEnabled = m.Enabled;
        ServerOnly = _scheduler.IsServerOnly(m.Id);
        Status = "";
        _loading = false;
    }

    partial void OnEditCollectionChanged(Folder? value)
    {
        FolderOptions = value is null ? [] :
        [
            new(null, "(whole collection)"),
            .. _ws.Workspace.AllItems().OfType<Folder>().Where(f => f.Parent is not null && f.Collection == value)
                .Select(f => new MonitorFolderOption(f, string.Join(" / ", f.Chain().Skip(1).Select(i => i.Name)))),
        ];
        if (!_loading) EditFolder = FolderOptions.FirstOrDefault();
    }

    // ---- Editing ----

    [RelayCommand]
    void New(Folder? collection)
    {
        Selected = null;
        Runs.Clear();
        IsNew = true;
        var target = collection ?? Collections.FirstOrDefault();
        LoadEditor(new MonitorModel { Name = target is null ? "New monitor" : $"{target.Name} monitor", CollectionId = target?.Id ?? Guid.Empty });
        if (target is null) Status = "Add a collection first: a monitor runs a collection or one of its folders.";
    }

    [RelayCommand]
    void Save()
    {
        var name = EditName.Trim();
        if (name.Length == 0) { Status = "Name is required."; return; }
        if (EditCollection is null) { Status = "Pick a collection."; return; }
        if (EditInterval < 1) { Status = "Interval must be at least 1 minute."; return; }
        try
        {
            var m = IsNew ? _ws.Store.CreateMonitor(_ws.Workspace, name, EditCollection.Id) : Current;
            if (m is null) { Status = "This monitor no longer exists (deleted by a sync)."; Refresh(); return; }
            m.Name = name;
            m.CollectionId = EditCollection.Id;
            m.FolderId = EditFolder?.Folder?.Id;
            m.EnvironmentId = EditEnvironment is { } env && env != WorkspaceViewModel.NoEnvironment ? env.Id : null;
            m.IntervalMinutes = EditInterval;
            m.Enabled = EditEnabled;
            _ws.Store.Save(m);
            _scheduler.SetServerOnly(m.Id, ServerOnly);
            IsNew = false;
            _ws.MonitorChanged(m, ChangeKind.Updated);
            Refresh();
            Selected = Items.FirstOrDefault(i => i.Monitor.Id == m.Id);
            Status = "Saved";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Could not save: {ex.Message}";
        }
    }

    bool HasSelection => Selected is not null;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    async Task Delete()
    {
        if (Current is not { } m) return;
        if (!await Ui.ConfirmAsync("Delete monitor", $"Delete monitor \"{m.Name}\"? Its server run history stays on the server.", "Delete", danger: true)) return;
        try
        {
            _ws.Store.Delete(_ws.Workspace, m);
            Selected = null;
            Runs.Clear();
            _ws.MonitorChanged(m, ChangeKind.Deleted);
            Refresh();
            Selected = Items.FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Could not delete: {ex.Message}";
        }
    }

    // ---- Running ----

    bool CanRunLocal => Selected is not null && !IsBusy;
    bool CanRunOnServer => Selected is not null && !IsBusy && CanUseServer;

    [RelayCommand(CanExecute = nameof(CanRunLocal))]
    async Task RunLocal()
    {
        if (Current is not { } m) return;
        IsBusy = true;
        Status = $"Running \"{m.Name}\" locally…";
        var run = await _scheduler.RunNowAsync(m); // history and status update via RunCompleted
        if (run is null) Status = "This monitor is already running.";
        IsBusy = false;
    }

    [RelayCommand(CanExecute = nameof(CanRunOnServer))]
    async Task RunOnServer()
    {
        if (Current is not { } m || _scheduler.Session?.Client is not { } client || _scheduler.ServerWorkspaceId is not { } wsId) return;
        IsBusy = true;
        Status = $"Running \"{m.Name}\" on the server…";
        try
        {
            // The server runs the monitor as last pushed: sync first so it sees local edits.
            if (_ws.HasRemote) await _ws.SyncCoreAsync(quiet: true);
            var run = await client.RunMonitorAsync(wsId, m.Id);
            _serverLast[m.Id] = run;
            if (Selected?.Monitor.Id == m.Id) Runs.Insert(0, new MonitorRunViewModel(run, "Server"));
            Status = IsFailed(run) ? "Server run failed" : "Server run passed";
            Refresh();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            Status = $"Server run failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    void OnRunCompleted(MonitorModel monitor, MonitorRunDto run)
    {
        Refresh();
        if (Selected?.Monitor.Id == monitor.Id)
        {
            Runs.Insert(0, new MonitorRunViewModel(run, "Local"));
            Status = IsFailed(run) ? "Local run failed" : "Local run passed";
        }
        if (IsFailed(run))
        {
            FailureMessage = $"\"{monitor.Name}\" failed at {run.StartedAt.ToLocalTime():t}: {run.FailedTests} failed test(s), {run.Errors} error(s).";
            IsFailureOpen = true;
        }
    }

    // ---- History ----

    [RelayCommand]
    async Task LoadHistory()
    {
        if (Selected is not { } item) return;
        var id = item.Monitor.Id;
        Runs.Clear();
        foreach (var r in _scheduler.Runs(id)) Runs.Add(new MonitorRunViewModel(r, "Local"));
        if (!CanUseServer) return;
        try
        {
            var server = await _scheduler.Session!.Client!.ListMonitorRunsAsync(_scheduler.ServerWorkspaceId!.Value, id, ServerHistory);
            if (Selected?.Monitor.Id != id) return; // selection moved on while loading
            List<MonitorRunViewModel> all = [.. Runs, .. server.Select(r => new MonitorRunViewModel(r, "Server"))];
            Runs.Clear();
            foreach (var r in all.OrderByDescending(r => r.Run.StartedAt)) Runs.Add(r);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            if (Selected?.Monitor.Id == id) Status = $"Server runs unavailable: {ex.Message}";
        }
    }

    /// <summary>Last server run per monitor, for the list's "last run" column.</summary>
    async Task LoadServerLastRunsAsync()
    {
        if (!CanUseServer) return;
        try
        {
            var runs = await _scheduler.Session!.Client!.ListMonitorRunsAsync(_scheduler.ServerWorkspaceId!.Value, null, 100);
            foreach (var r in runs.OrderBy(r => r.StartedAt)) _serverLast[r.MonitorId] = r;
            Refresh();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException) { /* list shows local runs only */ }
    }
}
