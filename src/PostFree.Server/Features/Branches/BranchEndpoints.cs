using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PostFree.Core.Git;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Data;
using PostFree.Server.Features.Realtime;
using H = PostFree.Core.Server.WorkspaceHubContract;

namespace PostFree.Server.Features.Branches;

/// <summary>
/// Branch ownership and the workspace's branch protection. A branch belongs to whoever pushed it first; only its owner
/// moves or deletes it. The default branch belongs to the workspace's Owners; Editors push to it too unless
/// <see cref="Workspace.RequirePullRequests"/> is on. Enforced on pushes by the git proxy (<see cref="PushDenied"/>).
/// </summary>
public sealed class BranchEndpoints : IEndpointGroup
{
    public void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/workspaces/{id:guid}").WithTags("Branches").RequireAuthorization();
        g.MapGet("/branches", List).WithName("ListBranches");
        g.MapDelete("/branches", Delete).WithName("DeleteBranch");
        g.MapGet("/settings", GetSettings).WithName("GetWorkspaceSettings");
        g.MapPut("/settings", SetSettings).WithName("SetWorkspaceSettings");
    }

    static async Task<Results<Ok<List<BranchDto>>, NotFound>> List(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        if (await db.RoleOfAsync(id, user.Id(), ct) is null) return TypedResults.NotFound();
        return TypedResults.Ok(await (
            from b in db.Branches
            where b.WorkspaceId == id
            join u in db.Users on b.OwnerId equals u.Id
            orderby b.Name == Repos.DefaultBranch descending, b.Name
            select new BranchDto(b.Name, b.OwnerId, u.DisplayName ?? u.Email ?? b.OwnerId, b.Name == Repos.DefaultBranch, b.CreatedAt)).ToListAsync(ct));
    }

    /// <summary>The branch's owner deletes it from the server repo; never the default branch.</summary>
    static async Task<Results<NoContent, NotFound, ProblemHttpResult, ValidationProblem>> Delete(
        Guid id, string? name, ClaimsPrincipal user, AppDbContext db, IOptions<StorageOptions> storage, RepoLocks locks,
        IHubContext<WorkspaceHub> hub, CancellationToken ct)
    {
        var me = user.Id();
        if (await db.RoleOfAsync(id, me, ct) is not { } role) return TypedResults.NotFound();
        if (string.IsNullOrWhiteSpace(name)) return Problems.Invalid("name", "Branch name is required.");
        if (name == Repos.DefaultBranch) return Problems.Forbidden("The default branch can't be deleted.");
        using (await locks.AcquireAsync(id, ct))
        {
            var owner = await OwnerOfAsync(db, id, name, ct);
            if (!IsOwner(name, owner, role, me)) return Problems.Forbidden("Only the branch's owner can delete it.");
            var deleted = GitSync.DeleteBareBranch(storage.Value.RepoPath(id), name);
            var rows = await db.Branches.Where(b => b.WorkspaceId == id && b.Name == name).ExecuteDeleteAsync(ct);
            if (!deleted && rows == 0) return TypedResults.NotFound();
        }
        await NotifyAsync(hub, id, me);
        return TypedResults.NoContent();
    }

    static async Task<Results<Ok<WorkspaceSettingsDto>, NotFound>> GetSettings(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        if (await db.RoleOfAsync(id, user.Id(), ct) is null) return TypedResults.NotFound();
        return TypedResults.Ok(await db.Workspaces.Where(w => w.Id == id).Select(w => new WorkspaceSettingsDto(w.RequirePullRequests)).FirstAsync(ct));
    }

    static async Task<Results<Ok<WorkspaceSettingsDto>, NotFound, ProblemHttpResult>> SetSettings(
        Guid id, WorkspaceSettingsDto req, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var role = await db.RoleOfAsync(id, user.Id(), ct);
        if (role is null) return TypedResults.NotFound();
        if (role != WorkspaceRole.Owner) return Problems.Forbidden("Only owners can change workspace settings.");
        await db.Workspaces.Where(w => w.Id == id).ExecuteUpdateAsync(s => s.SetProperty(w => w.RequirePullRequests, req.RequirePullRequests), ct);
        return TypedResults.Ok(req);
    }

    // Rules shared with the git proxy and pull requests.

    internal static Task<string?> OwnerOfAsync(AppDbContext db, Guid workspaceId, string name, CancellationToken ct) =>
        db.Branches.Where(b => b.WorkspaceId == workspaceId && b.Name == name).Select(b => b.OwnerId).FirstOrDefaultAsync(ct);

    /// <summary>
    /// Whether the user owns the branch: the default branch belongs to the workspace's Owners, any other to its recorded owner.
    /// NOTE: a branch with no owner row (pushed before ownership existed, or its owner's account was deleted) falls back to
    /// the workspace's Owners; add a "claim branch" action if that gets in the way.
    /// </summary>
    internal static bool IsOwner(string name, string? ownerId, WorkspaceRole role, string userId) =>
        name == Repos.DefaultBranch || ownerId is null ? role == WorkspaceRole.Owner : ownerId == userId;

    /// <summary>Why the push of these ref updates is refused, per ref (null: all allowed).</summary>
    internal static async Task<Dictionary<string, string>?> PushDenied(
        AppDbContext db, Guid workspaceId, string userId, WorkspaceRole role, IReadOnlyList<RefUpdate> updates, CancellationToken ct)
    {
        var names = updates.Select(u => u.Branch).OfType<string>().ToList();
        var owners = await db.Branches.Where(b => b.WorkspaceId == workspaceId && names.Contains(b.Name)).ToDictionaryAsync(b => b.Name, b => b.OwnerId, ct);
        var requirePrs = names.Contains(Repos.DefaultBranch) &&
                         await db.Workspaces.Where(w => w.Id == workspaceId).Select(w => w.RequirePullRequests).FirstAsync(ct);

        Dictionary<string, string>? denied = null;
        foreach (var u in updates)
            if (Reason(u) is { } reason) (denied ??= [])[u.Ref] = reason;
        return denied;

        string? Reason(RefUpdate u)
        {
            if (u.Ref.StartsWith("refs/tags/", StringComparison.Ordinal))
                return role == WorkspaceRole.Owner ? null : "only workspace owners can push tags";
            if (u.Branch is not { } name) return "only branches and tags can be pushed";
            if (name == Repos.DefaultBranch)
                return u.IsDelete ? "the default branch can't be deleted"
                    : role == WorkspaceRole.Owner || !requirePrs ? null
                    : $"{name} is protected: push your own branch and open a pull request";
            var owner = owners.GetValueOrDefault(name);
            return IsOwner(name, owner, role, userId) || owner is null && u.IsCreate ? null
                : "this branch belongs to someone else: push your own branch and open a pull request";
        }
    }

    /// <summary>After a push: records the pusher as owner of branches that now exist without an owner row, drops rows of
    /// branches that are gone, and tells the workspace. Returns the repo's branch tips.</summary>
    internal static async Task<Dictionary<string, string>> RecordPushAsync(
        AppDbContext db, IHubContext<WorkspaceHub> hub, string repoPath, Guid workspaceId, string userId, IReadOnlyList<RefUpdate> updates, CancellationToken ct)
    {
        var existing = GitSync.BareBranches(repoPath);
        var names = updates.Select(u => u.Branch).OfType<string>().Distinct().ToList();
        if (names.Count == 0) return existing;
        var rows = await db.Branches.Where(b => b.WorkspaceId == workspaceId && names.Contains(b.Name)).ToDictionaryAsync(b => b.Name, ct);
        foreach (var name in names)
        {
            var exists = existing.ContainsKey(name);
            if (exists && !rows.ContainsKey(name)) db.Branches.Add(new Branch { WorkspaceId = workspaceId, Name = name, OwnerId = userId });
            else if (!exists && rows.TryGetValue(name, out var row)) db.Branches.Remove(row);
        }
        await db.SaveChangesAsync(ct);
        await NotifyAsync(hub, workspaceId, userId);
        return existing;
    }

    internal static Task NotifyAsync(IHubContext<WorkspaceHub> hub, Guid workspaceId, string userId) =>
        hub.Clients.Group(WorkspaceHub.Group(workspaceId)).SendAsync(H.BranchesChanged, new BranchesChangedDto(workspaceId, userId));
}

/// <summary>One ref update of a push: <c>&lt;old&gt; &lt;new&gt; &lt;ref&gt;</c>; an all-zero id means "none".</summary>
public sealed record RefUpdate(string Old, string New, string Ref)
{
    const string Heads = "refs/heads/";

    public bool IsCreate => Old.All(c => c == '0');
    public bool IsDelete => New.All(c => c == '0');
    /// <summary>Branch name for <c>refs/heads/*</c>, else null.</summary>
    public string? Branch => Ref.StartsWith(Heads, StringComparison.Ordinal) ? Ref[Heads.Length..] : null;
}
