using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Data;

namespace PostFree.Server.Features.Monitors;

public sealed class MonitorEndpoints : IEndpointGroup
{
    public void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/workspaces/{id:guid}/monitors").WithTags("Monitors").RequireAuthorization();
        g.MapGet("/runs", ListRuns).WithName("ListMonitorRuns");
        g.MapPost("/{monitorId:guid}/run", RunNow).WithName("RunMonitor");
    }

    static async Task<Results<Ok<List<MonitorRunDto>>, NotFound>> ListRuns(
        Guid id, Guid? monitorId, int? take, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        if (await db.RoleOfAsync(id, user.Id(), ct) is null) return TypedResults.NotFound();
        var runs = await db.MonitorRuns.AsNoTracking()
            .Where(r => r.WorkspaceId == id && (monitorId == null || r.MonitorId == monitorId))
            .OrderByDescending(r => r.StartedAt)
            .Take(Math.Clamp(take ?? 20, 1, MonitorRun.Keep))
            .ToListAsync(ct);
        return TypedResults.Ok(runs.Select(MonitorScheduler.ToDto).ToList());
    }

    static async Task<Results<Ok<MonitorRunDto>, NotFound, ProblemHttpResult>> RunNow(
        Guid id, Guid monitorId, ClaimsPrincipal user, AppDbContext db, WorkspaceMirrors mirrors, MonitorScheduler scheduler, CancellationToken ct)
    {
        var role = await db.RoleOfAsync(id, user.Id(), ct);
        if (role is null) return TypedResults.NotFound();
        if (role < WorkspaceRole.Editor) return Problems.Forbidden("Only editors can run monitors.");
        var ws = await mirrors.GetWorkspaceAsync(id, ct);
        if (ws?.Monitors.FirstOrDefault(m => m.Id == monitorId) is not { } monitor) return TypedResults.NotFound();
        return TypedResults.Ok(await scheduler.RunAsync(id, ws, monitor, ct));
    }
}
