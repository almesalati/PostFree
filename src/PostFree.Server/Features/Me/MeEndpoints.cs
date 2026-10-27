using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Data;

namespace PostFree.Server.Features.Me;

public sealed class MeEndpoints : IEndpointGroup
{
    public void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/me").WithTags("Me").RequireAuthorization();
        g.MapGet("/", Get).WithName("GetMe");
        g.MapPatch("/", Update).WithName("UpdateMe");
    }

    static async Task<Ok<MeResponse>> Get(ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
        TypedResults.Ok(await Load(db, user.Id(), ct));

    static async Task<Results<Ok<MeResponse>, ValidationProblem>> Update(UpdateMeRequest req, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(req.DisplayName) ? null : req.DisplayName.Trim();
        if (name?.Length > 100) return Problems.Invalid("displayName", "Display name is at most 100 characters.");
        var id = user.Id();
        await db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.DisplayName, name), ct);
        return TypedResults.Ok(await Load(db, id, ct));
    }

    static Task<MeResponse> Load(AppDbContext db, string id, CancellationToken ct) =>
        db.Users.Where(u => u.Id == id).Select(u => new MeResponse(u.Id, u.Email!, u.DisplayName, db.AdminIds.Contains(u.Id))).FirstAsync(ct);
}
