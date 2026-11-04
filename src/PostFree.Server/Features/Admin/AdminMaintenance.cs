using System.Diagnostics;
using LibGit2Sharp;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Data;
using PostFree.Server.Features.Realtime;

namespace PostFree.Server.Features.Admin;

/// <summary>Requests and 5xx answers in the last minute (per-second buckets) and since start. Lock-free except at a bucket's rollover.
/// NOTE: per instance, like presence; a metrics pipeline (OpenTelemetry) is the upgrade for several instances or history.</summary>
public sealed class RequestCounter
{
    const int Window = 60;
    readonly long[] _second = new long[Window], _requests = new long[Window], _errors = new long[Window];
    long _total, _totalErrors;

    public long Total => Interlocked.Read(ref _total);
    public long TotalErrors => Interlocked.Read(ref _totalErrors);

    public async Task Middleware(HttpContext ctx, RequestDelegate next)
    {
        try
        {
            await next(ctx);
            Record(ctx.Response.StatusCode >= 500);
        }
        catch
        {
            Record(true);
            throw;
        }
    }

    public void Record(bool error)
    {
        var now = Environment.TickCount64 / 1000;
        var i = (int)(now % Window);
        if (Volatile.Read(ref _second[i]) != now)
            lock (_second)
                if (_second[i] != now)
                {
                    (_requests[i], _errors[i]) = (0, 0);
                    Volatile.Write(ref _second[i], now);
                }
        Interlocked.Increment(ref _requests[i]);
        Interlocked.Increment(ref _total);
        if (!error) return;
        Interlocked.Increment(ref _errors[i]);
        Interlocked.Increment(ref _totalErrors);
    }

    public (long Requests, long Errors) LastMinute()
    {
        var now = Environment.TickCount64 / 1000;
        long requests = 0, errors = 0;
        for (var i = 0; i < Window; i++)
            if (now - Volatile.Read(ref _second[i]) < Window)
                (requests, errors) = (requests + Interlocked.Read(ref _requests[i]), errors + Interlocked.Read(ref _errors[i]));
        return (requests, errors);
    }
}

/// <summary>Health and resources, realtime connections, per-workspace repo info and <c>git gc</c>.</summary>
static class AdminMaintenance
{
    internal static void Map(RouteGroupBuilder g)
    {
        g.MapGet("/health", Health).WithName("AdminHealth");
        g.MapGet("/connections", Connections).WithName("AdminConnections");
        g.MapGet("/workspaces/{id:guid}/repo", RepoInfo).WithName("AdminRepoInfo");
        g.MapPost("/workspaces/{id:guid}/gc", Gc).WithName("AdminRepoGc");
    }

    static async Task<Ok<ServerHealthDto>> Health(
        AppDbContext db, IOptions<StorageOptions> storage, RequestCounter requests, PresenceTracker presence, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        string? dbError = null;
        bool dbOk;
        try
        {
            dbOk = await db.Database.CanConnectAsync(ct);
            if (!dbOk) dbError = "Can't connect to the database.";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            (dbOk, dbError) = (false, LogScrubber.Scrub(ex.Message));
        }
        var latency = watch.Elapsed.TotalMilliseconds;

        long free = 0, total = 0;
        try
        {
            var drive = new DriveInfo(storage.Value.ReposRoot); // statvfs of that path on Unix, its volume on Windows
            (free, total) = (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { } // shown as 0

        using var process = Process.GetCurrentProcess();
        var (lastMinute, errorsLastMinute) = requests.LastMinute();
        return TypedResults.Ok(new ServerHealthDto(
            dbOk, latency, dbError, free, total,
            process.WorkingSet64, GC.GetGCMemoryInfo().HeapSizeBytes, GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
            process.Threads.Count, ThreadPool.ThreadCount, process.TotalProcessorTime.TotalSeconds, DateTimeOffset.UtcNow - process.StartTime.ToUniversalTime(),
            lastMinute, errorsLastMinute, requests.Total, requests.TotalErrors, presence.ConnectionCount));
    }

    static async Task<Ok<List<AdminConnectionDto>>> Connections(PresenceTracker presence, AppDbContext db, CancellationToken ct)
    {
        var connections = presence.Connections();
        var userIds = connections.Select(c => c.Connection.Context.UserIdentifier).OfType<string>().Distinct().ToList();
        var workspaceIds = connections.SelectMany(c => c.Workspaces).Distinct().ToList();
        var users = await db.Users.Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => (u.Email, u.DisplayName), ct);
        var names = await db.Workspaces.Where(w => workspaceIds.Contains(w.Id)).ToDictionaryAsync(w => w.Id, w => w.Name, ct);
        return TypedResults.Ok(connections
            .Select(c =>
            {
                var userId = c.Connection.Context.UserIdentifier ?? "";
                var (email, name) = users.GetValueOrDefault(userId);
                return new AdminConnectionDto(c.Connection.Context.ConnectionId, userId, email ?? userId, name, c.Connection.ConnectedAt,
                    c.Connection.RemoteAddress, [.. c.Workspaces.Select(id => names.GetValueOrDefault(id) ?? id.ToString()).Order(StringComparer.OrdinalIgnoreCase)]);
            })
            .OrderBy(c => c.Email, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.ConnectedAt)
            .ToList());
    }

    static async Task<Results<Ok<AdminRepoInfoDto>, NotFound>> RepoInfo(Guid id, AppDbContext db, IOptions<StorageOptions> storage, CancellationToken ct) =>
        await db.Workspaces.AnyAsync(w => w.Id == id, ct)
            ? TypedResults.Ok(await Task.Run(() => ReadRepo(storage.Value, id), ct))
            : TypedResults.NotFound();

    /// <summary>
    /// Runs <c>git gc</c> on the workspace's bare repo while holding its write lock (pushes wait), off the request: the request's own
    /// cancellation only applies while waiting for the lock; then <c>Git:GcTimeoutSeconds</c> (default 300) bounds it.
    /// NOTE: holding the write lock is the simple safe choice; git gc can run beside pushes, so drop the lock if a big repo's gc stalls pushes.
    /// </summary>
    static async Task<Results<Ok<AdminRepoInfoDto>, NotFound, ProblemHttpResult>> Gc(
        Guid id, AppDbContext db, IOptions<StorageOptions> storage, RepoLocks locks, IConfiguration config, ILoggerFactory logs, CancellationToken ct)
    {
        var log = logs.CreateLogger(typeof(AdminMaintenance).FullName!);
        var path = storage.Value.RepoPath(id);
        if (!await db.Workspaces.AnyAsync(w => w.Id == id, ct) || !Directory.Exists(path)) return TypedResults.NotFound();
        var timeout = TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Git:GcTimeoutSeconds", 300), 5, 3600));

        var watch = Stopwatch.StartNew();
        using (await locks.AcquireAsync(id, ct))
        {
            using var limit = new CancellationTokenSource(timeout);
            var psi = new ProcessStartInfo(config["Git:Executable"] ?? "git")
            {
                WorkingDirectory = path, RedirectStandardOutput = true, RedirectStandardError = true, ArgumentList = { "gc", "--quiet" },
            };
            using var git = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git gc.");
            var stdout = git.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderr = git.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await git.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                try { git.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } // already exited
                log.LogWarning("git gc of workspace {WorkspaceId} timed out after {Timeout}", id, timeout);
                return TypedResults.Problem(title: $"git gc timed out after {timeout.TotalSeconds:0} s.", statusCode: StatusCodes.Status504GatewayTimeout);
            }
            await stdout;
            if (git.ExitCode != 0)
            {
                var error = LogScrubber.Scrub((await stderr).Trim());
                log.LogWarning("git gc of workspace {WorkspaceId} failed: {Error}", id, error);
                return TypedResults.Problem(title: "git gc failed.", detail: error, statusCode: StatusCodes.Status500InternalServerError);
            }
        }
        log.LogInformation("git gc of workspace {WorkspaceId} took {Ms} ms", id, watch.ElapsedMilliseconds);
        return TypedResults.Ok(await Task.Run(() => ReadRepo(storage.Value, id), CancellationToken.None));
    }

    static AdminRepoInfoDto ReadRepo(StorageOptions storage, Guid id)
    {
        var path = storage.RepoPath(id);
        DateTimeOffset? last = null;
        var branches = 0;
        if (Repository.IsValid(path))
        {
            using var repo = new Repository(path);
            foreach (var b in repo.Branches)
            {
                branches++;
                if (b.Tip?.Committer.When is { } when && (last is null || when > last)) last = when;
            }
        }
        var objects = Path.Combine(path, "objects");
        var loose = Directory.Exists(objects)
            ? Directory.EnumerateDirectories(objects).Where(d => Path.GetFileName(d).Length == 2).Sum(d => Directory.EnumerateFiles(d).Count())
            : 0;
        var pack = Path.Combine(objects, "pack");
        var packs = Directory.Exists(pack) ? Directory.EnumerateFiles(pack, "*.pack").Count() : 0;
        return new(id, AdminEndpoints.RepoSize(path), AdminEndpoints.RepoSize(storage.MirrorPath(id)), last, branches, loose, packs);
    }
}
