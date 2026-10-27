using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Data;

namespace PostFree.Server.Features.Workspaces;

public sealed class WorkspaceEndpoints : IEndpointGroup
{
    public void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/workspaces").WithTags("Workspaces").RequireAuthorization();
        g.MapGet("/", List).WithName("ListWorkspaces");
        g.MapPost("/", Create).WithName("CreateWorkspace");
        g.MapGet("/{id:guid}", Get).WithName("GetWorkspace");
        g.MapPatch("/{id:guid}", Rename).WithName("RenameWorkspace");
        g.MapDelete("/{id:guid}", Delete).WithName("DeleteWorkspace");
    }

    static async Task<Ok<List<WorkspaceDto>>> List(ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var me = user.Id();
        return TypedResults.Ok(await Query(db, me).ToListAsync(ct));
    }

    static async Task<Results<Created<WorkspaceDto>, ValidationProblem>> Create(
        WorkspaceNameRequest req, ClaimsPrincipal user, AppDbContext db, IOptions<StorageOptions> storage, CancellationToken ct)
    {
        if (ValidateName(req.Name) is { } invalid) return invalid;
        var w = new Workspace { Name = req.Name.Trim(), CreatedBy = user.Id() };
        Repos.Init(storage.Value.RepoPath(w.Id)); // repo first: a failed save leaves an orphan dir, never a repo-less workspace
        db.Workspaces.Add(w);
        db.Members.Add(new WorkspaceMember { WorkspaceId = w.Id, UserId = w.CreatedBy, Role = WorkspaceRole.Owner });
        await db.SaveChangesAsync(ct);
        return TypedResults.Created($"/workspaces/{w.Id}", new WorkspaceDto(w.Id, w.Name, w.CreatedAt, w.CreatedBy, WorkspaceRole.Owner));
    }

    static async Task<Results<Ok<WorkspaceDto>, NotFound>> Get(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
        await Query(db, user.Id(), id).FirstOrDefaultAsync(ct) is { } w ? TypedResults.Ok(w) : TypedResults.NotFound();

    static async Task<Results<Ok<WorkspaceDto>, NotFound, ProblemHttpResult, ValidationProblem>> Rename(
        Guid id, WorkspaceNameRequest req, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var me = user.Id();
        var role = await db.RoleOfAsync(id, me, ct);
        if (role is null) return TypedResults.NotFound();
        if (role != WorkspaceRole.Owner) return Problems.Forbidden("Only owners can rename a workspace.");
        if (ValidateName(req.Name) is { } invalid) return invalid;
        var name = req.Name.Trim();
        await db.Workspaces.Where(w => w.Id == id).ExecuteUpdateAsync(s => s.SetProperty(w => w.Name, name), ct);
        return TypedResults.Ok(await Query(db, me, id).FirstAsync(ct));
    }

    static async Task<Results<NoContent, NotFound, ProblemHttpResult>> Delete(
        Guid id, ClaimsPrincipal user, AppDbContext db, IOptions<StorageOptions> storage, WorkspaceMirrors mirrors, CancellationToken ct)
    {
        var role = await db.RoleOfAsync(id, user.Id(), ct);
        if (role is null) return TypedResults.NotFound();
        if (role != WorkspaceRole.Owner) return Problems.Forbidden("Only owners can delete a workspace.");
        await DeleteAsync(db, storage.Value, mirrors, id, ct);
        return TypedResults.NoContent();
    }

    /// <summary>Deletes the workspace row (members, invites, mocks and runs cascade), its bare repo and its mirror.</summary>
    internal static async Task DeleteAsync(AppDbContext db, StorageOptions storage, WorkspaceMirrors mirrors, Guid id, CancellationToken ct)
    {
        await db.Workspaces.Where(w => w.Id == id).ExecuteDeleteAsync(ct);
        Repos.Delete(storage.RepoPath(id));
        await mirrors.DeleteAsync(id);
    }

    static IQueryable<WorkspaceDto> Query(AppDbContext db, string userId, Guid? workspaceId = null) =>
        from m in db.Members
        where m.UserId == userId && (workspaceId == null || m.WorkspaceId == workspaceId)
        join w in db.Workspaces on m.WorkspaceId equals w.Id
        orderby w.Name
        select new WorkspaceDto(w.Id, w.Name, w.CreatedAt, w.CreatedBy, m.Role);

    static ValidationProblem? ValidateName(string? name) =>
        string.IsNullOrWhiteSpace(name) || name.Trim().Length > 200
            ? Problems.Invalid("name", "Name is required and at most 200 characters.")
            : null;
}
