using System.Buffers.Text;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Data;

namespace PostFree.Server.Features.Invites;

public sealed class InviteEndpoints : IEndpointGroup
{
    public void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/workspaces/{id:guid}/invites").WithTags("Invites").RequireAuthorization();
        g.MapPost("/", Create).WithName("CreateInvite");
        g.MapGet("/", List).WithName("ListInvites");
        g.MapDelete("/{code}", Revoke).WithName("RevokeInvite");
        app.MapPost("/invites/{code}/redeem", Redeem).WithTags("Invites").WithName("RedeemInvite").RequireAuthorization();
    }

    static async Task<Results<Created<InviteDto>, NotFound, ProblemHttpResult>> Create(
        Guid id, RoleRequest req, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var me = user.Id();
        var role = await db.RoleOfAsync(id, me, ct);
        if (role is null) return TypedResults.NotFound();
        if (role != WorkspaceRole.Owner) return OwnersOnly;
        // 128 random bits, URL-safe base64 (22 chars).
        var invite = new Invite { Code = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)), WorkspaceId = id, Role = req.Role, CreatedBy = me };
        db.Invites.Add(invite);
        await db.SaveChangesAsync(ct);
        return TypedResults.Created($"/workspaces/{id}/invites/{invite.Code}", ToDto(invite));
    }

    // Owners only: a code is a capability, so a Viewer seeing an Owner invite would be an escalation.
    static async Task<Results<Ok<List<InviteDto>>, NotFound, ProblemHttpResult>> List(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var role = await db.RoleOfAsync(id, user.Id(), ct);
        if (role is null) return TypedResults.NotFound();
        if (role != WorkspaceRole.Owner) return OwnersOnly;
        var invites = await db.Invites.Where(i => i.WorkspaceId == id).OrderByDescending(i => i.ExpiresAt).ToListAsync(ct);
        return TypedResults.Ok(invites.Select(ToDto).ToList());
    }

    static async Task<Results<NoContent, NotFound, ProblemHttpResult>> Revoke(Guid id, string code, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var role = await db.RoleOfAsync(id, user.Id(), ct);
        if (role is null) return TypedResults.NotFound();
        if (role != WorkspaceRole.Owner) return OwnersOnly;
        var deleted = await db.Invites.Where(i => i.WorkspaceId == id && i.Code == code).ExecuteDeleteAsync(ct);
        return deleted == 0 ? TypedResults.NotFound() : TypedResults.NoContent();
    }

    static async Task<Results<Ok<WorkspaceDto>, NotFound, ProblemHttpResult>> Redeem(string code, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var me = user.Id();
        var now = DateTimeOffset.UtcNow;
        if (await db.Invites.AsNoTracking().FirstOrDefaultAsync(i => i.Code == code, ct) is not { } invite) return TypedResults.NotFound();
        if (invite.RedeemedBy is not null || invite.ExpiresAt <= now) return Problems.Gone("This invite has expired or was already used.");
        if (await db.RoleOfAsync(invite.WorkspaceId, me, ct) is not null) return Problems.Conflict("You're already a member of this workspace.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Conditional update is the single-use guard: of two concurrent redeemers only one matches.
        var claimed = await db.Invites
            .Where(i => i.Code == code && i.RedeemedBy == null && i.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.RedeemedBy, me).SetProperty(i => i.RedeemedAt, (DateTimeOffset?)now), ct);
        if (claimed == 0) return Problems.Gone("This invite has expired or was already used.");
        db.Members.Add(new WorkspaceMember { WorkspaceId = invite.WorkspaceId, UserId = me, Role = invite.Role });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return TypedResults.Ok(await db.Workspaces.Where(w => w.Id == invite.WorkspaceId)
            .Select(w => new WorkspaceDto(w.Id, w.Name, w.CreatedAt, w.CreatedBy, invite.Role)).FirstAsync(ct));
    }

    static ProblemHttpResult OwnersOnly => Problems.Forbidden("Only owners can manage invites.");

    static InviteDto ToDto(Invite i) => new(i.Code, i.WorkspaceId, i.Role, i.ExpiresAt, i.CreatedBy, i.RedeemedBy, i.RedeemedAt);
}
