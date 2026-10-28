using System.Runtime.CompilerServices;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using PostFree.Core.Mocks;
using PostFree.Core.Model;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Data;

namespace PostFree.Server.Features.Mocks;

/// <summary>Hosted mock servers: a collection's saved examples served from the workspace mirror.</summary>
public sealed class MockEndpoints : IEndpointGroup
{
    // Keyed by the loaded collection, so a mirror refresh (new Folder instances) naturally invalidates it.
    static readonly ConditionalWeakTable<Folder, MockMatcher> Matchers = new();

    public void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/workspaces/{id:guid}/mocks").WithTags("Mocks").RequireAuthorization();
        g.MapGet("/{collectionId:guid}", Get).WithName("GetMockSettings");
        g.MapPut("/{collectionId:guid}", Set).WithName("SetMockSettings");

        // Any method; auth is decided per collection inside (public mocks are anonymous).
        app.Map("/mock/{workspaceId:guid}/{collectionId:guid}/{**path}", Serve).WithTags("Mocks").ExcludeFromDescription();
    }

    static async Task<Results<Ok<MockSettingsDto>, NotFound, ProblemHttpResult>> Get(
        Guid id, Guid collectionId, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var role = await db.RoleOfAsync(id, user.Id(), ct);
        if (role is null) return TypedResults.NotFound();
        if (role < WorkspaceRole.Editor) return EditorsOnly;
        var s = await db.MockSettings.AsNoTracking().FirstOrDefaultAsync(m => m.WorkspaceId == id && m.CollectionId == collectionId, ct);
        return TypedResults.Ok(new MockSettingsDto(id, collectionId, s?.IsPublic ?? false, s?.Enabled ?? false));
    }

    static async Task<Results<Ok<MockSettingsDto>, NotFound, ProblemHttpResult>> Set(
        Guid id, Guid collectionId, MockSettingsRequest req, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var role = await db.RoleOfAsync(id, user.Id(), ct);
        if (role is null) return TypedResults.NotFound();
        if (role < WorkspaceRole.Editor) return EditorsOnly;
        var s = await db.MockSettings.FindAsync([id, collectionId], ct);
        if (s is null) db.MockSettings.Add(s = new MockSettings { WorkspaceId = id, CollectionId = collectionId });
        (s.IsPublic, s.Enabled) = (req.IsPublic, req.Enabled);
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(new MockSettingsDto(id, collectionId, s.IsPublic, s.Enabled));
    }

    static ProblemHttpResult EditorsOnly => Problems.Forbidden("Only editors can manage mocks.");

    static async Task<Results<EmptyHttpResult, NotFound, UnauthorizedHttpResult>> Serve(
        Guid workspaceId, Guid collectionId, string? path, HttpContext ctx, AppDbContext db, WorkspaceMirrors mirrors, CancellationToken ct)
    {
        var settings = await db.MockSettings.AsNoTracking()
            .FirstOrDefaultAsync(m => m.WorkspaceId == workspaceId && m.CollectionId == collectionId && m.Enabled, ct);
        if (settings is null) return TypedResults.NotFound();
        if (!settings.IsPublic)
        {
            var auth = await ctx.AuthenticateAsync(IdentityConstants.BearerScheme);
            if (!auth.Succeeded) return TypedResults.Unauthorized();
            if (await db.RoleOfAsync(workspaceId, auth.Principal.Id(), ct) is null) return TypedResults.NotFound();
        }

        var ws = await mirrors.GetWorkspaceAsync(workspaceId, ct);
        if (ws?.Collections.FirstOrDefault(c => c.Id == collectionId) is not { } collection) return TypedResults.NotFound();

        var headers = ctx.Request.Headers;
        string? body = null;
        if (ctx.Request.ContentLength > 0 || ctx.Request.Headers.TransferEncoding.Count > 0)
        {
            using var reader = new StreamReader(ctx.Request.Body);
            body = await reader.ReadToEndAsync(ct); // bounded by Kestrel's MaxRequestBodySize
        }
        var mock = Matchers.GetValue(collection, c => new MockMatcher(c))
            .Match(ctx.Request.Method, "/" + path + ctx.Request.QueryString, name => headers.TryGetValue(name, out var v) ? v.ToString() : null, body);

        ctx.Response.StatusCode = mock.Status;
        foreach (var h in mock.Headers)
        {
            if (h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) || h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
            ctx.Response.Headers.Append(h.Key, h.Value);
        }
        await ctx.Response.WriteAsync(mock.Body, ct);
        return TypedResults.Empty;
    }
}
