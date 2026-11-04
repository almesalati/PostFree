using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Data;
using PostFree.Server.Features.Members;
using PostFree.Server.Features.Realtime;
using PostFree.Server.Features.Workspaces;

namespace PostFree.Server.Features.Admin;

/// <summary>Server administration for users in the Admin role (policy <see cref="Policy"/>).</summary>
public sealed class AdminEndpoints : IEndpointGroup
{
    public const string Policy = "Admin";
    const int MaxTake = 200;

    static readonly string Version =
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
    static readonly DateTimeOffset StartedAt = ProcessStart();

    public void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/admin").WithTags("Admin").RequireAuthorization(Policy);
        g.MapGet("/stats", Stats).WithName("AdminStats");

        g.MapGet("/users", ListUsers).WithName("AdminListUsers");
        g.MapPost("/users", CreateUser).WithName("AdminCreateUser");
        g.MapPatch("/users/{userId}", UpdateUser).WithName("AdminUpdateUser");
        g.MapPost("/users/{userId}/password", ResetPassword).WithName("AdminResetPassword");
        g.MapDelete("/users/{userId}", DeleteUser).WithName("AdminDeleteUser");

        g.MapGet("/workspaces", ListWorkspaces).WithName("AdminListWorkspaces");
        g.MapDelete("/workspaces/{id:guid}", DeleteWorkspace).WithName("AdminDeleteWorkspace");
        g.MapGet("/workspaces/{id:guid}/members", ListMembers).WithName("AdminListMembers");
        g.MapPost("/workspaces/{id:guid}/members", AddMember).WithName("AdminAddMember");
        g.MapPut("/workspaces/{id:guid}/members/{userId}", SetMemberRole).WithName("AdminSetMemberRole");
        g.MapDelete("/workspaces/{id:guid}/members/{userId}", RemoveMember).WithName("AdminRemoveMember");

        g.MapGet("/settings", GetSettings).WithName("AdminGetSettings");
        g.MapPut("/settings", SetSettings).WithName("AdminSetSettings");

        ServerLogEndpoints.Map(g);
        AdminFiles.Map(g);
        AdminMaintenance.Map(g);
    }

    /// <summary>Endpoint filter for the <c>/auth</c> group: <c>POST /auth/register</c> is refused when sign-up is admin-only.</summary>
    public static async ValueTask<object?> RegistrationGate(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        if (HttpMethods.IsPost(http.Request.Method) &&
            http.Request.Path.Value?.TrimEnd('/').EndsWith("/register", StringComparison.OrdinalIgnoreCase) == true &&
            await RegistrationAsync(http.RequestServices.GetRequiredService<AppDbContext>(), http.RequestAborted) == RegistrationMode.AdminOnly)
            return Problems.Forbidden("Registration is disabled; ask the server admin.");
        return await next(ctx);
    }

    // Stats

    static async Task<Ok<ServerStatsDto>> Stats(AppDbContext db, WorkspaceMirrors mirrors, CancellationToken ct)
    {
        var ids = await db.Workspaces.Select(w => w.Id).ToListAsync(ct);
        // NOTE: monitors live in git, so they are counted from the mirrors (one ref read per workspace while the
        // scheduler keeps them warm). Index monitors in a table if this gets slow with many workspaces.
        var monitors = 0;
        foreach (var id in ids)
        {
            try { monitors += (await mirrors.GetWorkspaceAsync(id, ct))?.Monitors.Count ?? 0; }
            catch (Exception) when (!ct.IsCancellationRequested) { } // a broken mirror is logged by the scheduler; don't fail stats
        }

        return TypedResults.Ok(new ServerStatsDto(
            await db.Users.CountAsync(ct),
            await db.AdminIds.CountAsync(ct),
            await db.Users.CountAsync(u => u.LockoutEnd != null && u.LockoutEnd >= User.DisabledFrom, ct),
            ids.Count,
            monitors,
            await db.MockSettings.CountAsync(m => m.IsPublic && m.Enabled, ct),
            Version,
            StartedAt));
    }

    // Users

    static async Task<Results<Ok<AdminUserPage>, ValidationProblem>> ListUsers(
        AppDbContext db, CancellationToken ct, string? search = null, int skip = 0, int take = 50)
    {
        if (skip < 0) return Problems.Invalid("skip", "skip can't be negative.");
        if (take is < 1 or > MaxTake) return Problems.Invalid("take", $"take is between 1 and {MaxTake}.");

        var q = db.Users.AsQueryable();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToUpperInvariant();
            q = q.Where(u => u.NormalizedEmail!.Contains(s) || (u.DisplayName != null && u.DisplayName.ToUpper().Contains(s)));
        }
        var total = await q.CountAsync(ct);
        var items = await Project(db, q.OrderBy(u => u.Email).Skip(skip).Take(take)).ToListAsync(ct);
        return TypedResults.Ok(new AdminUserPage(items, total));
    }

    static async Task<Results<Created<AdminUserDto>, ValidationProblem>> CreateUser(
        CreateUserRequest req, UserManager<User> users, AppDbContext db, CancellationToken ct)
    {
        var email = req.Email?.Trim();
        if (string.IsNullOrEmpty(email) || !new EmailAddressAttribute().IsValid(email)) return Problems.Invalid("email", "A valid email is required.");
        if (string.IsNullOrEmpty(req.Password)) return Problems.Invalid("password", "A password is required.");
        if (ValidateName(req.DisplayName, out var name) is { } badName) return badName;

        var user = new User { UserName = email, Email = email, DisplayName = name };
        if (Invalid(await users.CreateAsync(user, req.Password)) is { } bad) return bad;
        if (req.IsAdmin && Invalid(await users.AddToRoleAsync(user, User.AdminRole)) is { } badRole) return badRole;
        return TypedResults.Created($"/admin/users/{user.Id}", await Project(db, db.Users.Where(u => u.Id == user.Id)).FirstAsync(ct));
    }

    static async Task<Results<Ok<AdminUserDto>, NotFound, ProblemHttpResult, ValidationProblem>> UpdateUser(
        string userId, UpdateUserRequest req, ClaimsPrincipal me, UserManager<User> users, AppDbContext db,
        IMemoryCache cache, PresenceTracker presence, CancellationToken ct)
    {
        if (ValidateName(req.DisplayName, out var name) is { } badName) return badName;
        if (await users.FindByIdAsync(userId) is not { } user) return TypedResults.NotFound();
        var demote = req.IsAdmin == false || req.IsDisabled == true;
        if (demote && userId == me.Id()) return Problems.Conflict("You can't demote or disable yourself.");
        var isAdmin = await users.IsInRoleAsync(user, User.AdminRole);
        if (demote && isAdmin && await IsLastAdminAsync(db, userId, ct)) return Problems.Conflict("The last admin can't be demoted or disabled.");

        if (req.DisplayName is not null)
        {
            user.DisplayName = name;
            if (Invalid(await users.UpdateAsync(user)) is { } bad) return bad;
        }
        if (req.IsAdmin is { } admin && admin != isAdmin &&
            Invalid(admin ? await users.AddToRoleAsync(user, User.AdminRole) : await users.RemoveFromRoleAsync(user, User.AdminRole)) is { } badRole)
            return badRole;
        if (req.IsDisabled == true)
        {
            // Lockout to the end of time blocks login; the new security stamp kills refresh tokens; the status cache
            // (evicted below) blocks the access tokens already out there.
            if ((Invalid(await users.SetLockoutEnabledAsync(user, true)) ?? Invalid(await users.SetLockoutEndDateAsync(user, User.DisabledUntil))
                    ?? Invalid(await users.UpdateSecurityStampAsync(user))) is { } bad)
                return bad;
        }
        else if (req.IsDisabled == false && await users.GetLockoutEndDateAsync(user) >= User.DisabledFrom)
        {
            if ((Invalid(await users.SetLockoutEndDateAsync(user, null)) ?? Invalid(await users.ResetAccessFailedCountAsync(user))) is { } bad)
                return bad;
        }

        // Losing the admin role also drops the hub connections: they may be watching the server log.
        Evict(cache, presence, userId, disconnect: req.IsDisabled == true || (isAdmin && req.IsAdmin == false));
        return TypedResults.Ok(await Project(db, db.Users.Where(u => u.Id == userId)).FirstAsync(ct));
    }

    static async Task<Results<NoContent, NotFound, ValidationProblem>> ResetPassword(
        string userId, ResetPasswordRequest req, UserManager<User> users)
    {
        if (string.IsNullOrEmpty(req.NewPassword)) return Problems.Invalid("newPassword", "A password is required.");
        if (await users.FindByIdAsync(userId) is not { } user) return TypedResults.NotFound();
        // Also rotates the security stamp, so the user's refresh tokens stop working.
        if (Invalid(await users.ResetPasswordAsync(user, await users.GeneratePasswordResetTokenAsync(user), req.NewPassword)) is { } bad) return bad;
        return TypedResults.NoContent();
    }

    static async Task<Results<NoContent, NotFound, ProblemHttpResult, ValidationProblem>> DeleteUser(
        string userId, ClaimsPrincipal me, UserManager<User> users, AppDbContext db, IMemoryCache cache, PresenceTracker presence, CancellationToken ct)
    {
        if (userId == me.Id()) return Problems.Conflict("You can't delete yourself.");
        if (await users.FindByIdAsync(userId) is not { } user) return TypedResults.NotFound();
        if (await users.IsInRoleAsync(user, User.AdminRole) && await IsLastAdminAsync(db, userId, ct)) return Problems.Conflict("The last admin can't be deleted.");

        var soleOwner = await (
            from m in db.Members
            where m.UserId == userId && m.Role == WorkspaceRole.Owner &&
                  db.Members.Count(o => o.WorkspaceId == m.WorkspaceId && o.Role == WorkspaceRole.Owner) == 1
            join w in db.Workspaces on m.WorkspaceId equals w.Id
            orderby w.Name
            select new { w.Id, w.Name }).ToListAsync(ct);
        if (soleOwner.Count > 0)
            return TypedResults.Problem(
                title: "The user is the only owner of some workspaces; add another owner or delete them first.",
                detail: string.Join(", ", soleOwner.Select(w => w.Name)),
                statusCode: StatusCodes.Status409Conflict,
                extensions: new Dictionary<string, object?> { ["workspaces"] = soleOwner });

        if (Invalid(await users.DeleteAsync(user)) is { } bad) return bad; // memberships cascade
        Evict(cache, presence, userId, disconnect: true);
        return TypedResults.NoContent();
    }

    // Workspaces

    static async Task<Ok<List<AdminWorkspaceDto>>> ListWorkspaces(AppDbContext db, IOptions<StorageOptions> storage, CancellationToken ct)
    {
        var rows = await (
            from w in db.Workspaces
            orderby w.Name
            select new
            {
                w.Id, w.Name, w.CreatedAt,
                Owner = (from m in db.Members
                         where m.WorkspaceId == w.Id && m.Role == WorkspaceRole.Owner
                         join u in db.Users on m.UserId equals u.Id
                         orderby u.Email
                         select u.Email).FirstOrDefault(),
                Members = db.Members.Count(m => m.WorkspaceId == w.Id),
            }).ToListAsync(ct);

        // NOTE: walks every bare repo on each call (off the request thread); cache sizes if repos get big or many.
        var sizes = await Task.Run(() => rows.Select(r => RepoSize(storage.Value.RepoPath(r.Id))).ToList(), ct);
        return TypedResults.Ok(rows.Select((r, i) => new AdminWorkspaceDto(r.Id, r.Name, r.CreatedAt, r.Owner ?? "", r.Members, sizes[i])).ToList());
    }

    static async Task<Results<NoContent, NotFound>> DeleteWorkspace(
        Guid id, AppDbContext db, IOptions<StorageOptions> storage, WorkspaceMirrors mirrors, CancellationToken ct)
    {
        if (!await db.Workspaces.AnyAsync(w => w.Id == id, ct)) return TypedResults.NotFound();
        await WorkspaceEndpoints.DeleteAsync(db, storage.Value, mirrors, id, ct);
        return TypedResults.NoContent();
    }

    static async Task<Results<Ok<List<MemberDto>>, NotFound>> ListMembers(Guid id, AppDbContext db, CancellationToken ct) =>
        await db.Workspaces.AnyAsync(w => w.Id == id, ct)
            ? TypedResults.Ok(await MemberEndpoints.MembersOf(db, id).ToListAsync(ct))
            : TypedResults.NotFound();

    static async Task<Results<NoContent, NotFound, ProblemHttpResult, ValidationProblem>> AddMember(
        Guid id, AdminAddMemberRequest req, UserManager<User> users, AppDbContext db, CancellationToken ct)
    {
        if (!Enum.IsDefined(req.Role)) return Problems.Invalid("role", "Unknown role.");
        if (string.IsNullOrWhiteSpace(req.Email)) return Problems.Invalid("email", "An email is required.");
        if (!await db.Workspaces.AnyAsync(w => w.Id == id, ct)) return TypedResults.NotFound();
        var email = users.NormalizeEmail(req.Email.Trim());
        if (await db.Users.Where(u => u.NormalizedEmail == email).Select(u => u.Id).FirstOrDefaultAsync(ct) is not { } userId)
            return TypedResults.Problem(title: "No user has that email.", statusCode: StatusCodes.Status404NotFound);
        if (await db.Members.FindAsync([id, userId], ct) is not null) return Problems.Conflict("The user is already a member; change their role instead.");
        db.Members.Add(new WorkspaceMember { WorkspaceId = id, UserId = userId, Role = req.Role });
        await db.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    static async Task<Results<NoContent, NotFound, ProblemHttpResult, ValidationProblem>> SetMemberRole(
        Guid id, string userId, RoleRequest req, AppDbContext db, CancellationToken ct)
    {
        if (!Enum.IsDefined(req.Role)) return Problems.Invalid("role", "Unknown role.");
        if (await db.Members.FindAsync([id, userId], ct) is not { } target) return TypedResults.NotFound();
        if (req.Role != WorkspaceRole.Owner && await MemberEndpoints.IsLastOwner(db, target, ct)) return Problems.Conflict("The last owner can't be demoted.");
        target.Role = req.Role;
        await db.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    static async Task<Results<NoContent, NotFound, ProblemHttpResult>> RemoveMember(Guid id, string userId, AppDbContext db, CancellationToken ct)
    {
        if (await db.Members.FindAsync([id, userId], ct) is not { } target) return TypedResults.NotFound();
        if (await MemberEndpoints.IsLastOwner(db, target, ct)) return Problems.Conflict("The last owner can't be removed; add another owner or delete the workspace.");
        db.Members.Remove(target);
        await db.SaveChangesAsync(ct);
        return TypedResults.NoContent();
    }

    // Settings

    static async Task<Ok<ServerSettingsDto>> GetSettings(AppDbContext db, CancellationToken ct) =>
        TypedResults.Ok(new ServerSettingsDto(await RegistrationAsync(db, ct)));

    static async Task<Results<Ok<ServerSettingsDto>, ValidationProblem>> SetSettings(ServerSettingsDto req, AppDbContext db, CancellationToken ct)
    {
        if (!Enum.IsDefined(req.Registration)) return Problems.Invalid("registration", "Unknown registration mode.");
        if (await db.Settings.FindAsync([ServerSettings.SingletonId], ct) is { } row) row.Registration = req.Registration;
        else db.Settings.Add(new ServerSettings { Registration = req.Registration });
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(new ServerSettingsDto(req.Registration));
    }

    // Helpers

    static async Task<RegistrationMode> RegistrationAsync(AppDbContext db, CancellationToken ct) =>
        await db.Settings.Select(s => (RegistrationMode?)s.Registration).FirstOrDefaultAsync(ct) ?? RegistrationMode.Open;

    static IQueryable<AdminUserDto> Project(AppDbContext db, IQueryable<User> users) =>
        users.Select(u => new AdminUserDto(
            u.Id, u.Email!, u.DisplayName,
            db.AdminIds.Contains(u.Id),
            u.LockoutEnd != null && u.LockoutEnd >= User.DisabledFrom,
            u.LastSeenAt,
            db.Members.Count(m => m.UserId == u.Id)));

    // NOTE: check-then-act like the last-owner guard; two admins demoting each other at once could both pass.
    // Add a serializable transaction if that ever matters.
    static async Task<bool> IsLastAdminAsync(AppDbContext db, string userId, CancellationToken ct) =>
        !await db.Users.AnyAsync(u => u.Id != userId && db.AdminIds.Contains(u.Id) &&
                                      (u.LockoutEnd == null || u.LockoutEnd < User.DisabledFrom), ct);

    /// <summary>Makes an account change take effect now: drops the cached status and, if asked, the user's hub connections.</summary>
    static void Evict(IMemoryCache cache, PresenceTracker presence, string userId, bool disconnect)
    {
        cache.Remove(AccountStatusHandler.Key(userId));
        if (disconnect) presence.Abort(userId);
    }

    static ValidationProblem? ValidateName(string? displayName, out string? name)
    {
        name = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim();
        return name?.Length > 100 ? Problems.Invalid("displayName", "Display name is at most 100 characters.") : null;
    }

    static ValidationProblem? Invalid(IdentityResult result) =>
        result.Succeeded
            ? null
            : TypedResults.ValidationProblem(result.Errors.GroupBy(e => e.Code).ToDictionary(g => g.Key, g => g.Select(e => e.Description).ToArray()));

    internal static long RepoSize(string path) =>
        Directory.Exists(path)
            ? new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Sum(f => f.Length)
            : 0;

    static DateTimeOffset ProcessStart()
    {
        using var p = Process.GetCurrentProcess();
        return new DateTimeOffset(p.StartTime).ToUniversalTime();
    }
}
