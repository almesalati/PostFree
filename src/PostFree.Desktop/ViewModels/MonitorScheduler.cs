using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Server;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Runs a workspace's due, enabled monitors locally while the app is open, with the workspace's HttpEngine and local
/// current values (secrets included). Keeps the last <see cref="MaxRuns"/> runs per monitor in .postfree/monitor-runs.json
/// and the per-monitor "run on server only" preference in .postfree/monitor-prefs.json.
/// </summary>
public sealed class MonitorScheduler : IDisposable
{
    public const int MaxRuns = 50;
    static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(30);
    static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(10);
    static readonly ConditionalWeakTable<WorkspaceViewModel, MonitorScheduler> Schedulers = new();

    readonly WorkspaceViewModel _ws;
    readonly Func<Guid?> _serverWorkspaceId;
    readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    readonly CancellationTokenSource _stop = new();
    /// <summary>Due monitors run side by side, this many at most: each reads the whole workspace. "Run now" doesn't wait for a slot.</summary>
    readonly SemaphoreSlim _slots = new(4, 4);
    readonly Lock _lock = new(), _fileLock = new();
    readonly HashSet<Guid> _running = [];
    readonly string _runsPath, _prefsPath;
    readonly Dictionary<Guid, List<MonitorRunDto>> _runs = [];
    readonly HashSet<Guid> _serverOnly = [];
    /// <summary>Run history and preferences, read on the pool (history can be megabytes).</summary>
    readonly Task _loaded;

    MonitorScheduler(WorkspaceViewModel ws, ServerSession? session, Func<Guid?> serverWorkspaceId)
    {
        (_ws, Session, _serverWorkspaceId) = (ws, session, serverWorkspaceId);
        var dir = Path.Combine(ws.Workspace.Root, WorkspaceStore.LocalDir);
        _runsPath = Path.Combine(dir, "monitor-runs.json");
        _prefsPath = Path.Combine(dir, "monitor-prefs.json");
        // NOTE: until this finishes (milliseconds after the workspace opens) the Monitors window shows no history.
        _loaded = Task.Run(() =>
        {
            var runs = Read<Dictionary<Guid, List<MonitorRunDto>>>(_runsPath) ?? [];
            var serverOnly = Read<HashSet<Guid>>(_prefsPath) ?? [];
            lock (_lock)
            {
                foreach (var (id, list) in runs) _runs.TryAdd(id, list);
                _serverOnly.UnionWith(serverOnly);
            }
            if (runs.Count > 0) Post(() => RunsLoaded?.Invoke());
        });
    }

    /// <summary>Raised on the UI thread once the runs of earlier sessions are read (<see cref="LastRun"/> knows them from then on).</summary>
    public event Action? RunsLoaded;

    /// <summary>Raised on the UI thread after every local run.</summary>
    public event Action<MonitorModel, MonitorRunDto>? RunCompleted;

    public WorkspaceViewModel Workspace => _ws;
    public ServerSession? Session { get; }

    /// <summary>The server workspace this local folder is linked to, if any.</summary>
    public Guid? ServerWorkspaceId => _serverWorkspaceId();

    /// <summary>Creates and starts the scheduler for <paramref name="ws"/>. Call on the UI thread.</summary>
    public static MonitorScheduler Start(WorkspaceViewModel ws, ServerSession? session, Func<Guid?> serverWorkspaceId)
    {
        var scheduler = new MonitorScheduler(ws, session, serverWorkspaceId);
        Schedulers.AddOrUpdate(ws, scheduler);
        _ = Task.Run(scheduler.LoopAsync);
        return scheduler;
    }

    public static MonitorScheduler? For(WorkspaceViewModel ws) => Schedulers.TryGetValue(ws, out var s) ? s : null;

    public void Dispose()
    {
        Schedulers.Remove(_ws);
        _stop.Cancel();
    }

    // ---- Local runs ----

    /// <summary>Newest first.</summary>
    public IReadOnlyList<MonitorRunDto> Runs(Guid monitorId)
    {
        lock (_lock) return _runs.TryGetValue(monitorId, out var list) ? [.. list] : [];
    }

    public MonitorRunDto? LastRun(Guid monitorId)
    {
        lock (_lock) return _runs.TryGetValue(monitorId, out var list) ? list.FirstOrDefault() : null;
    }

    public bool IsRunning(Guid monitorId)
    {
        lock (_lock) return _running.Contains(monitorId);
    }

    // ---- "Run on server only" (local preference) ----

    public bool IsServerOnly(Guid monitorId)
    {
        lock (_lock) return _serverOnly.Contains(monitorId);
    }

    public void SetServerOnly(Guid monitorId, bool value)
    {
        string json;
        lock (_lock)
        {
            if (!(value ? _serverOnly.Add(monitorId) : _serverOnly.Remove(monitorId))) return;
            json = JsonSerializer.Serialize(_serverOnly, WorkspaceStore.Json);
        }
        _ = Task.Run(() => WriteAtomic(_prefsPath, json));
    }

    /// <summary>Server-only only applies while the workspace is linked to a server.</summary>
    bool SkipsLocal(Guid monitorId) => IsServerOnly(monitorId) && ServerWorkspaceId is not null;

    // ---- Scheduling ----

    async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(TickInterval);
        try
        {
            await _loaded;
            do
            {
                // Pick due monitors and snapshot their env values on the UI thread, which owns the workspace model.
                var due = await OnUiAsync(DueMonitors);
                // Not awaited: a slow monitor holds up neither the others nor the next tick, which skips it while it runs.
                foreach (var (monitor, values) in due) _ = RunAsync(monitor, values, _stop.Token, _slots);
            }
            while (await timer.WaitForNextTickAsync(_stop.Token));
        }
        catch (OperationCanceledException) { /* stopped */ }
    }

    List<(MonitorModel, IReadOnlyDictionary<string, string>?)> DueMonitors()
    {
        var now = DateTimeOffset.Now;
        return [.. _ws.Workspace.Monitors
            .Where(m => m.Enabled && !SkipsLocal(m.Id) && !IsRunning(m.Id)
                        && (LastRun(m.Id) is not { } last || last.StartedAt.AddMinutes(Math.Max(1, m.IntervalMinutes)) <= now))
            .Select(m => (m, EnvValues(m)))];
    }

    IReadOnlyDictionary<string, string>? EnvValues(MonitorModel m) => m.EnvironmentId is { } id ? _ws.State.CurrentValues(id) : null;

    /// <summary>"Run now" (local). Call on the UI thread. Null when the monitor is already running or the scheduler stopped.</summary>
    public Task<MonitorRunDto?> RunNowAsync(MonitorModel monitor) => RunAsync(monitor, EnvValues(monitor), _stop.Token);

    async Task<MonitorRunDto?> RunAsync(MonitorModel monitor, IReadOnlyDictionary<string, string>? values, CancellationToken ct, SemaphoreSlim? slots = null)
    {
        lock (_lock)
            if (!_running.Add(monitor.Id)) return null;
        var entered = false;
        try
        {
            if (slots is not null)
            {
                await slots.WaitAsync(ct);
                entered = true;
            }
            // Run and record (serialize + write the history) on the pool; only the event comes back to the UI thread.
            var run = await Task.Run(async () =>
            {
                var r = await ExecuteAsync(monitor, values, ct).ConfigureAwait(false);
                await _loaded.ConfigureAwait(false);
                Record(monitor.Id, r);
                return r;
            });
            Post(() => RunCompleted?.Invoke(monitor, run));
            return run;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (entered) slots!.Release();
            lock (_lock) _running.Remove(monitor.Id);
        }
    }

    /// <summary>
    /// Pool thread. Runs against a snapshot re-read from disk (the saved state, which is what a monitor runs), never the live
    /// model the UI thread mutates.
    /// </summary>
    // NOTE: a whole-workspace read per run (~0.1-0.3 s at 5,000 requests, off the UI thread); a folder moved during that read
    // surfaces as a run error and the next interval retries.
    async Task<MonitorRunDto> ExecuteAsync(MonitorModel monitor, IReadOnlyDictionary<string, string>? values, CancellationToken ct)
    {
        var started = DateTimeOffset.Now;
        var sw = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RunTimeout);
        var wsId = _ws.Workspace.Info.Id;
        try
        {
            var snapshot = new WorkspaceStore(_ws.Workspace.Root).Load();
            var s = await MonitorRunner.RunAsync(snapshot, monitor, _ => values, _ws.Engine, timeout.Token, _ws.State.GetToken, PluginService.SendInRunAsync);
            return new(Guid.NewGuid(), wsId, monitor.Id, started, s.Duration, s.TotalTests, s.PassedTests, s.FailedTests, s.Errors,
                [.. s.Results.Select(r => new MonitorRequestResult(r.Request.Name, r.Response?.StatusCode,
                    (long)(r.Response?.Elapsed.TotalMilliseconds ?? 0), [.. r.Tests.Where(t => !t.Passed).Select(t => t.Name)], r.Error))]);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Bad definition (missing collection) or timeout: still a run, so the interval applies and the user sees why.
            var error = timeout.IsCancellationRequested ? $"Timed out after {RunTimeout.TotalMinutes:0} minutes." : ex.Message;
            return new(Guid.NewGuid(), wsId, monitor.Id, started, sw.Elapsed, 0, 0, 0, 1,
                [new MonitorRequestResult(monitor.Name, null, sw.ElapsedMilliseconds, [], error)]);
        }
    }

    // NOTE: runs of deleted monitors stay in monitor-runs.json (at most MaxRuns each).
    void Record(Guid monitorId, MonitorRunDto run)
    {
        lock (_fileLock) // written in the order made, so a run that ends beside another isn't lost from the file
        {
            string json;
            lock (_lock)
            {
                if (!_runs.TryGetValue(monitorId, out var list)) _runs[monitorId] = list = [];
                list.Insert(0, run);
                if (list.Count > MaxRuns) list.RemoveRange(MaxRuns, list.Count - MaxRuns);
                json = JsonSerializer.Serialize(_runs, WorkspaceStore.Json);
            }
            WriteAtomic(_runsPath, json);
        }
    }

    // ---- Plumbing ----

    /// <summary>Temp file + move, so a crash mid-write never leaves a truncated file. Failures keep the in-memory copy.</summary>
    void WriteAtomic(string path, string json)
    {
        try
        {
            lock (_fileLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, path, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* history stays in memory for this session */ }
    }

    static T? Read<T>(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), WorkspaceStore.Json) : default; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return default; }
    }

    void Post(Action action)
    {
        if (_ui is null) action();
        else _ui.Post(_ => action(), null);
    }

    Task<T> OnUiAsync<T>(Func<T> func)
    {
        if (_ui is null) return Task.FromResult(func());
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.Post(_ =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        }, null);
        return tcs.Task;
    }
}
