using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Data;

namespace PostFree.Server.Features.Members;

public sealed class MemberEndpoints : IEndpointGroup
{
    public void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/workspaces/{id:guid}/members").WithTags("Members").RequireAuthorization();
        g.MapGet("/", List).WithName("ListMembers");
        g.MapPut("/{userId}", SetRole).WithName("SetMemberRole");
        g.MapDelete("/{userId}", Remove).WithName("RemoveMember");
    }

    static async Task<Results<Ok<List<MemberDto>>, NotFound>> List(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        if (await db.RoleOfAsync(id, user.Id(), ct) is null) return TypedResults.NotFound();
        return TypedResults.Ok(await MembersOf(db, id).ToListAsync(ct));
    }

    internal static IQueryable<MemberDto> MembersOf(AppDbContext db, Guid workspaceId) =>
        from m in db.Members
        where m.WorkspaceId == workspaceId
        join u in db.Users on m.UserId equals u.Id
        orderby u.Email
        select new MemberDto(u.Id, u.Email!, u.DisplayName, m.Role);

    static async Task<Results<NoContent, NotFound, ProblemHttpResult>> SetRole(
        Guid id, string userId, RoleRequest req, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var role = await db.RoleOfAsync(id, user.Id(), ct);
        if (role is null) return TypedResults.NotFound();
        if (role != WorkspaceRole.Owner) return Problems.Forbidden("Only owners can change roles.");
        if (await db.Members.FindAsync([id, userId], ct) is not { } target) return TypedResults.NotFound();
        if (req.Role != WorkspaceRole.Owner && await IsLastOwner(db, target, ct))
            return Problems.Conflict("The last owner can't be demoted.");
        target.Role = req.Role;
        await db.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    static async Task<Results<NoContent, NotFound, ProblemHttpResult>> Remove(
        Guid id, string userId, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var me = user.Id();
        var role = await db.RoleOfAsync(id, me, ct);
        if (role is null) return TypedResults.NotFound();
        if (userId != me && role != WorkspaceRole.Owner) return Problems.Forbidden("Only owners can remove other members.");
        if (await db.Members.FindAsync([id, userId], ct) is not { } target) return TypedResults.NotFound();
        if (await IsLastOwner(db, target, ct)) return Problems.Conflict("The last owner can't leave; promote someone else or delete the workspace.");
        db.Members.Remove(target);
        await db.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    // NOTE: check-then-act; two owners demoting each other concurrently could both pass. Add a serializable
    // transaction or row lock if that ever matters.
    internal static async Task<bool> IsLastOwner(AppDbContext db, WorkspaceMember target, CancellationToken ct) =>
        target.Role == WorkspaceRole.Owner &&
        await db.Members.CountAsync(m => m.WorkspaceId == target.WorkspaceId && m.Role == WorkspaceRole.Owner, ct) == 1;
}
