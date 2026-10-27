using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PostFree.Core.Git;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Data;
using PostFree.Server.Features.Branches;
using PostFree.Server.Features.Realtime;
using H = PostFree.Core.Server.WorkspaceHubContract;

namespace PostFree.Server.Features.PullRequests;

/// <summary>
/// Pull requests between branches of the workspace repo. Editors open them, any member comments, the author edits them,
/// the author or the target branch's owner closes/reopens them, and only the target branch's owner merges them (in the
/// bare repo, serialized with pushes by <see cref="RepoLocks"/>). Uploading local pull requests on publish is plain create + comment.
/// </summary>
public sealed class PullRequestEndpoints : IEndpointGroup
{
    public void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/workspaces/{id:guid}/pulls").WithTags("Pull requests").RequireAuthorization();
        g.MapGet("/", List).WithName("ListPullRequests");
        g.MapPost("/", Create).WithName("CreatePullRequest");
        g.MapGet("/{number:int}", Get).WithName("GetPullRequest");
        g.MapPatch("/{number:int}", Update).WithName("UpdatePullRequest");
        g.MapGet("/{number:int}/comments", ListComments).WithName("ListPullRequestComments");
        g.MapPost("/{number:int}/comments", AddComment).WithName("AddPullRequestComment");
        g.MapPost("/{number:int}/merge", Merge).WithName("MergePullRequest");
    }

    static async Task<Results<Ok<List<PullRequestDto>>, NotFound>> List(
        Guid id, PullRequestState? state, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        if (await db.RoleOfAsync(id, user.Id(), ct) is null) return TypedResults.NotFound();
        return TypedResults.Ok(await Query(db, id, state: state).ToListAsync(ct));
    }

    static async Task<Results<Ok<PullRequestDto>, NotFound>> Get(Guid id, int number, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        if (await db.RoleOfAsync(id, user.Id(), ct) is null) return TypedResults.NotFound();
        return await Query(db, id, number).FirstOrDefaultAsync(ct) is { } p ? TypedResults.Ok(p) : TypedResults.NotFound();
    }

    static async Task<Results<Created<PullRequestDto>, NotFound, ProblemHttpResult, ValidationProblem>> Create(
        Guid id, CreatePullRequestRequest req, ClaimsPrincipal user, AppDbContext db, IOptions<StorageOptions> storage,
        IHubContext<WorkspaceHub> hub, CancellationToken ct)
    {
        var me = user.Id();
        var role = await db.RoleOfAsync(id, me, ct);
        if (role is null) return TypedResults.NotFound();
        if (role < WorkspaceRole.Editor) return Problems.Forbidden("Viewers can't open pull requests.");
        if (ValidateText(req.Title, req.Description) is { } invalid) return invalid;
        if (string.IsNullOrWhiteSpace(req.SourceBranch) || string.IsNullOrWhiteSpace(req.TargetBranch) || req.SourceBranch == req.TargetBranch)
            return Problems.Invalid("sourceBranch", "Source and target branches are required and must differ.");
        var branches = GitSync.BareBranches(storage.Value.RepoPath(id));
        foreach (var (field, branch) in new[] { ("sourceBranch", req.SourceBranch), ("targetBranch", req.TargetBranch) })
            if (!branches.ContainsKey(branch)) return Problems.Invalid(field, $"Branch '{branch}' isn't on the server; push it first.");
        if (await OpenDuplicateAsync(db, id, req.SourceBranch, req.TargetBranch, ct) is { } dup)
            return Problems.Conflict($"Pull request #{dup} from {req.SourceBranch} into {req.TargetBranch} is already open.");

        // Atomic per-workspace counter: concurrent creates never get the same number.
        var number = (await db.Database.SqlQuery<int>(
            $"""UPDATE "Workspaces" SET "PullRequestCount" = "PullRequestCount" + 1 WHERE "Id" = {id} RETURNING "PullRequestCount" AS "Value" """)
            .ToListAsync(ct))[0];
        db.PullRequests.Add(new PullRequest
        {
            WorkspaceId = id, Number = number, Title = req.Title.Trim(), Description = Blank(req.Description),
            SourceBranch = req.SourceBranch, TargetBranch = req.TargetBranch, AuthorId = me, State = PullRequestState.Open,
        });
        await db.SaveChangesAsync(ct);
        var dto = await NotifyAsync(db, hub, id, number, ct);
        return TypedResults.Created($"/workspaces/{id}/pulls/{number}", dto);
    }

    static async Task<Results<Ok<PullRequestDto>, NotFound, ProblemHttpResult, ValidationProblem>> Update(
        Guid id, int number, UpdatePullRequestRequest req, ClaimsPrincipal user, AppDbContext db, IHubContext<WorkspaceHub> hub, CancellationToken ct)
    {
        var me = user.Id();
        var role = await db.RoleOfAsync(id, me, ct);
        if (role is null || await db.PullRequests.FindAsync([id, number], ct) is not { } pr) return TypedResults.NotFound();
        var isAuthor = pr.AuthorId == me;

        if (req.Title is not null || req.Description is not null)
        {
            if (!isAuthor) return Problems.Forbidden("Only the author can edit a pull request.");
            if (ValidateText(req.Title ?? pr.Title, req.Description) is { } invalid) return invalid;
            if (req.Title is not null) pr.Title = req.Title.Trim();
            if (req.Description is not null) pr.Description = Blank(req.Description);
        }
        if (req.State is { } state && state != pr.State)
        {
            if (state == PullRequestState.Merged) return Problems.Invalid("state", "Merge a pull request through its merge action.");
            if (pr.State == PullRequestState.Merged) return Problems.Conflict("The pull request is already merged.");
            if (!isAuthor && !BranchEndpoints.IsOwner(pr.TargetBranch, await BranchEndpoints.OwnerOfAsync(db, id, pr.TargetBranch, ct), role.Value, me))
                return Problems.Forbidden("Only the author or the target branch's owner can close or reopen a pull request.");
            if (state == PullRequestState.Open && await OpenDuplicateAsync(db, id, pr.SourceBranch, pr.TargetBranch, ct) is { } dup)
                return Problems.Conflict($"Pull request #{dup} from {pr.SourceBranch} into {pr.TargetBranch} is already open.");
            pr.State = state;
        }
        pr.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(await NotifyAsync(db, hub, id, number, ct));
    }

    static async Task<Results<Ok<List<PullRequestCommentDto>>, NotFound>> ListComments(
        Guid id, int number, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        if (await db.RoleOfAsync(id, user.Id(), ct) is null || !await db.PullRequests.AnyAsync(p => p.WorkspaceId == id && p.Number == number, ct))
            return TypedResults.NotFound();
        return TypedResults.Ok(await (
            from c in db.PullRequestComments
            where c.WorkspaceId == id && c.Number == number
            join u in db.Users on c.AuthorId equals u.Id into uj
            from u in uj.DefaultIfEmpty()
            orderby c.At
            select new PullRequestCommentDto(c.Id, c.Number, c.AuthorId, u.DisplayName ?? u.Email ?? c.AuthorId, c.Body, c.At)).ToListAsync(ct));
    }

    static async Task<Results<Created<PullRequestCommentDto>, NotFound, ValidationProblem>> AddComment(
        Guid id, int number, AddCommentRequest req, ClaimsPrincipal user, AppDbContext db, IHubContext<WorkspaceHub> hub, CancellationToken ct)
    {
        var me = user.Id();
        if (await db.RoleOfAsync(id, me, ct) is null || await db.PullRequests.FindAsync([id, number], ct) is not { } pr) return TypedResults.NotFound();
        if (string.IsNullOrWhiteSpace(req.Body) || req.Body.Length > 10000) return Problems.Invalid("body", "Comment is required and at most 10,000 characters.");
        var comment = new PullRequestComment { WorkspaceId = id, Number = number, AuthorId = me, Body = req.Body.Trim() };
        db.PullRequestComments.Add(comment);
        pr.UpdatedAt = comment.At;
        await db.SaveChangesAsync(ct);
        await NotifyAsync(db, hub, id, number, ct);
        var name = await NameAsync(db, me, ct);
        return TypedResults.Created($"/workspaces/{id}/pulls/{number}/comments",
            new PullRequestCommentDto(comment.Id, number, me, name, comment.Body, comment.At));
    }

    static async Task<Results<Ok<PullRequestDto>, NotFound, ProblemHttpResult>> Merge(
        Guid id, int number, MergePullRequestRequest req, ClaimsPrincipal user, AppDbContext db, IOptions<StorageOptions> storage,
        RepoLocks locks, WorkspaceMirrors mirrors, IHubContext<WorkspaceHub> hub, ILogger<PullRequestEndpoints> log, CancellationToken ct)
    {
        var me = user.Id();
        var role = await db.RoleOfAsync(id, me, ct);
        if (role is null || await db.PullRequests.FindAsync([id, number], ct) is not { } pr) return TypedResults.NotFound();
        if (!BranchEndpoints.IsOwner(pr.TargetBranch, await BranchEndpoints.OwnerOfAsync(db, id, pr.TargetBranch, ct), role.Value, me))
            return Problems.Forbidden($"Only the owner of {pr.TargetBranch} can merge into it.");

        var repoPath = storage.Value.RepoPath(id);
        using (await locks.AcquireAsync(id, ct))
        {
            await db.Entry(pr).ReloadAsync(ct); // a concurrent merge or close may have won the lock first
            if (pr.State != PullRequestState.Open) return Problems.Conflict("Only open pull requests can be merged.");
            var branches = GitSync.BareBranches(repoPath);
            if (!branches.ContainsKey(pr.SourceBranch) || !branches.ContainsKey(pr.TargetBranch))
                return Problems.Conflict("The source or target branch no longer exists on the server.");

            var who = await db.Users.Where(u => u.Id == me).Select(u => new { u.DisplayName, u.Email }).FirstAsync(ct);
            var author = new GitAuthor(who.DisplayName ?? who.Email ?? me, who.Email ?? $"{me}@postfree");
            var message = req.Strategy == MergeStrategy.Squash
                ? $"{pr.Title} (#{number})"
                : $"Merge pull request #{number} from {pr.SourceBranch}\n\n{pr.Title}";
            var result = GitSync.MergeBare(repoPath, pr.SourceBranch, pr.TargetBranch, author, message, req.Strategy);
            if (result.Conflicts.Count > 0)
                return TypedResults.Problem(title: "The branches have conflicting changes.", detail: string.Join(", ", result.Conflicts),
                    statusCode: StatusCodes.Status409Conflict, extensions: new Dictionary<string, object?> { ["conflicts"] = result.Conflicts });

            (pr.State, pr.MergedById, pr.MergedAt, pr.MergeSha) = (PullRequestState.Merged, me, DateTimeOffset.UtcNow, result.Sha);
            pr.UpdatedAt = pr.MergedAt.Value;
            if (req.DeleteSourceBranch && pr.SourceBranch != Repos.DefaultBranch &&
                await BranchEndpoints.OwnerOfAsync(db, id, pr.SourceBranch, ct) == me && GitSync.DeleteBareBranch(repoPath, pr.SourceBranch))
                await db.Branches.Where(b => b.WorkspaceId == id && b.Name == pr.SourceBranch).ExecuteDeleteAsync(ct);
            await db.SaveChangesAsync(ct);
        }

        if (pr.TargetBranch == Repos.DefaultBranch)
            _ = Task.Run(async () =>
            {
                try { await mirrors.RefreshAsync(id, CancellationToken.None); }
                catch (Exception ex) { log.LogError(ex, "Refreshing mirror of {WorkspaceId} failed", id); }
            }, CancellationToken.None);
        // The target moved like a push: clients on it pull.
        if (pr.MergeSha is { } sha)
            await hub.Clients.Group(WorkspaceHub.Group(id)).SendAsync(H.Pushed, new PushedDto(id, sha, me, pr.TargetBranch), CancellationToken.None);
        await BranchEndpoints.NotifyAsync(hub, id, me);
        return TypedResults.Ok(await NotifyAsync(db, hub, id, number, ct));
    }

    /// <summary>Newest first.</summary>
    static IQueryable<PullRequestDto> Query(AppDbContext db, Guid workspaceId, int? number = null, PullRequestState? state = null) =>
        from p in db.PullRequests
        where p.WorkspaceId == workspaceId && (number == null || p.Number == number) && (state == null || p.State == state)
        join a in db.Users on p.AuthorId equals a.Id into aj
        from a in aj.DefaultIfEmpty()
        join m in db.Users on p.MergedById equals m.Id into mj
        from m in mj.DefaultIfEmpty()
        orderby p.Number descending
        select new PullRequestDto(
            p.WorkspaceId, p.Number, p.Title, p.Description, p.SourceBranch, p.TargetBranch, p.AuthorId, a.DisplayName ?? a.Email ?? p.AuthorId,
            p.State, p.CreatedAt, p.UpdatedAt, p.MergedById, m.DisplayName ?? m.Email, p.MergedAt, p.MergeSha,
            db.PullRequestComments.Count(c => c.WorkspaceId == p.WorkspaceId && c.Number == p.Number));

    static async Task<PullRequestDto> NotifyAsync(AppDbContext db, IHubContext<WorkspaceHub> hub, Guid workspaceId, int number, CancellationToken ct)
    {
        var dto = await Query(db, workspaceId, number).FirstAsync(ct);
        await hub.Clients.Group(WorkspaceHub.Group(workspaceId)).SendAsync(H.PullRequestChanged, dto, CancellationToken.None);
        return dto;
    }

    // NOTE: check-then-act; the filtered unique index turns a lost race into an error instead of a second open pull request.
    static Task<int?> OpenDuplicateAsync(AppDbContext db, Guid workspaceId, string source, string target, CancellationToken ct) =>
        db.PullRequests.Where(p => p.WorkspaceId == workspaceId && p.SourceBranch == source && p.TargetBranch == target && p.State == PullRequestState.Open)
            .Select(p => (int?)p.Number).FirstOrDefaultAsync(ct);

    static Task<string> NameAsync(AppDbContext db, string userId, CancellationToken ct) =>
        db.Users.Where(u => u.Id == userId).Select(u => u.DisplayName ?? u.Email ?? u.Id).FirstAsync(ct);

    static ValidationProblem? ValidateText(string? title, string? description) =>
        string.IsNullOrWhiteSpace(title) || title.Trim().Length > 200 ? Problems.Invalid("title", "Title is required and at most 200 characters.")
        : description?.Length > 20000 ? Problems.Invalid("description", "Description is at most 20,000 characters.")
        : null;

    static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
