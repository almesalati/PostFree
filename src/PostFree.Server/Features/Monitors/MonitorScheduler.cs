using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Data;
using Workspace = PostFree.Core.Model.Workspace;

namespace PostFree.Server.Features.Monitors;

/// <summary>
/// Every 30s, runs the enabled monitors (monitors/*.monitor.json in each workspace mirror) whose interval has
/// elapsed since their last persisted run. Also serves run-now requests; both share the concurrency cap.
/// </summary>
public sealed class MonitorScheduler(IServiceScopeFactory scopes, WorkspaceMirrors mirrors, ILogger<MonitorScheduler> log) : BackgroundService
{
    static readonly TimeSpan Tick = TimeSpan.FromSeconds(30), RunTimeout = TimeSpan.FromMinutes(5);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly SemaphoreSlim _slots = new(4, 4);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(Tick);
        do
        {
            try { await RunDueAsync(stop); }
            catch (Exception ex) when (!stop.IsCancellationRequested) { log.LogError(ex, "Monitor tick failed"); }
        }
        // A tick waits for its runs, so a slow monitor is never started twice; missed ticks just coalesce.
        while (await timer.WaitForNextTickAsync(stop));
    }

    async Task RunDueAsync(CancellationToken ct)
    {
        List<Guid> workspaceIds;
        Dictionary<(Guid, Guid), DateTimeOffset> lastRuns;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            workspaceIds = await db.Workspaces.Select(w => w.Id).ToListAsync(ct);
            lastRuns = (await db.MonitorRuns
                    .GroupBy(r => new { r.WorkspaceId, r.MonitorId })
                    .Select(g => new { g.Key.WorkspaceId, g.Key.MonitorId, Last = g.Max(r => r.StartedAt) })
                    .ToListAsync(ct))
                .ToDictionary(x => (x.WorkspaceId, x.MonitorId), x => x.Last);
        }

        var now = DateTimeOffset.UtcNow;
        List<Task> runs = [];
        foreach (var id in workspaceIds)
        {
            Workspace? ws;
            try { ws = await mirrors.GetWorkspaceAsync(id, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "Can't load workspace {WorkspaceId} for monitors", id);
                continue;
            }
            foreach (var m in ws?.Monitors ?? [])
                if (m.Enabled && (!lastRuns.TryGetValue((id, m.Id), out var last) || now - last >= TimeSpan.FromMinutes(Math.Max(1, m.IntervalMinutes))))
                    runs.Add(RunAsync(id, ws!, m, ct));
        }
        await Task.WhenAll(runs);
    }

    /// <summary>Runs one monitor (waiting for a free slot), persists the run and trims history to <see cref="MonitorRun.Keep"/>.</summary>
    public async Task<MonitorRunDto> RunAsync(Guid workspaceId, Workspace ws, MonitorModel monitor, CancellationToken ct)
    {
        await _slots.WaitAsync(ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RunTimeout);
            var started = DateTimeOffset.UtcNow;
            var sw = Stopwatch.StartNew();
            MonitorRun run;
            try
            {
                // NOTE: env values are the shared values from the environment file only; secrets never reach the server,
                // so requests that need a secret fail here unless it's moved into a shared variable.
                // NOTE: HttpEngine isn't disposable; each run's handler is left to the GC.
                var summary = await MonitorRunner.RunAsync(ws, monitor, _ => null, new HttpEngine(new CookieContainer()) { ReadsLocalFiles = false }, timeout.Token);
                run = new MonitorRun
                {
                    WorkspaceId = workspaceId, MonitorId = monitor.Id, StartedAt = started, Duration = summary.Duration,
                    TotalTests = summary.TotalTests, PassedTests = summary.PassedTests, FailedTests = summary.FailedTests, Errors = summary.Errors,
                    Results = JsonSerializer.Serialize(summary.Results.Select(r => new MonitorRequestResult(
                        r.Request.Name, r.Response?.StatusCode, (long)(r.Response?.Elapsed.TotalMilliseconds ?? 0),
                        [.. r.Tests.Where(t => !t.Passed).Select(t => t.Name)], r.Error)), Json),
                };
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Bad definition (missing collection) or timeout: still a run, so the interval applies and users see why.
                var error = timeout.IsCancellationRequested ? $"Timed out after {RunTimeout.TotalMinutes:0} minutes." : ex.Message;
                run = new MonitorRun
                {
                    WorkspaceId = workspaceId, MonitorId = monitor.Id, StartedAt = started, Duration = sw.Elapsed, Errors = 1,
                    Results = JsonSerializer.Serialize(new[] { new MonitorRequestResult(monitor.Name, null, sw.ElapsedMilliseconds, [], error) }, Json),
                };
            }

            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.MonitorRuns.Add(run);
            await db.SaveChangesAsync(ct);
            await db.MonitorRuns.Where(r => r.WorkspaceId == workspaceId && r.MonitorId == monitor.Id)
                .OrderByDescending(r => r.StartedAt).Skip(MonitorRun.Keep).ExecuteDeleteAsync(ct);
            return ToDto(run);
        }
        finally
        {
            _slots.Release();
        }
    }

    public static MonitorRunDto ToDto(MonitorRun r) => new(r.Id, r.WorkspaceId, r.MonitorId, r.StartedAt, r.Duration,
        r.TotalTests, r.PassedTests, r.FailedTests, r.Errors, JsonSerializer.Deserialize<List<MonitorRequestResult>>(r.Results, Json) ?? []);
}
