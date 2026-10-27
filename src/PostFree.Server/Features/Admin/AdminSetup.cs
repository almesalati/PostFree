using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using PostFree.Core.Server;
using PostFree.Server.Data;

namespace PostFree.Server.Features.Admin;

/// <summary>
/// Startup provisioning of the root admin from <c>Admin:Email</c> / <c>Admin:Password</c>. Idempotent: an existing
/// account only gets the Admin role, its password is left alone (unless <c>Admin:ResetPassword</c> is true).
/// </summary>
public static class AdminBootstrap
{
    public static async Task RunAsync(IServiceProvider services, IConfiguration config)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var roles = services.GetRequiredService<RoleManager<IdentityRole>>();
        var users = services.GetRequiredService<UserManager<User>>();
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AdminBootstrap).FullName!);
        var email = config["Admin:Email"]?.Trim() is { Length: > 0 } e ? e : null;
        var password = config["Admin:Password"];

        if (!await roles.RoleExistsAsync(User.AdminRole))
            Check(await roles.CreateAsync(new IdentityRole(User.AdminRole)), "create the Admin role");

        // The first boot that has the settings table decides the default: open sign-up keeps admin-less servers working
        // as before, a configured admin means the admin hands out accounts. Admins change it at runtime afterwards.
        if (await db.Settings.FindAsync(ServerSettings.SingletonId) is null)
        {
            db.Settings.Add(new ServerSettings { Registration = email is null ? RegistrationMode.Open : RegistrationMode.AdminOnly });
            await db.SaveChangesAsync();
        }

        if (email is null) return;

        var user = await users.FindByNameAsync(email);
        if (user is null)
        {
            if (string.IsNullOrEmpty(password)) throw Failure($"Admin:Password is required to create the admin account {email}.");
            user = new User { UserName = email, Email = email };
            Check(await users.CreateAsync(user, password), $"create the admin account {email}");
            log.LogInformation("Created admin account {Email}", email);
        }
        else if (bool.TryParse(config["Admin:ResetPassword"], out var reset) && reset) // empty (e.g. a blank env var) = off
        {
            // NOTE: lockout recovery switch; it resets the password on every boot while set. Remove it once you're back in
            // (an emailed reset flow would replace it).
            if (string.IsNullOrEmpty(password)) throw Failure("Admin:ResetPassword needs Admin:Password.");
            Check(await users.ResetPasswordAsync(user, await users.GeneratePasswordResetTokenAsync(user), password), $"reset the password of {email}");
            if (await users.IsLockedOutAsync(user)) Check(await users.SetLockoutEndDateAsync(user, null), $"unlock {email}");
            Check(await users.ResetAccessFailedCountAsync(user), $"unlock {email}");
            log.LogWarning("Admin:ResetPassword is set: reset the password of {Email}; remove the setting", email);
        }

        if (!await users.IsInRoleAsync(user, User.AdminRole))
        {
            Check(await users.AddToRoleAsync(user, User.AdminRole), $"make {email} an admin");
            log.LogInformation("Granted the Admin role to {Email}", email);
        }
    }

    static void Check(IdentityResult result, string what)
    {
        if (!result.Succeeded) throw Failure($"Couldn't {what}: {string.Join(" ", result.Errors.Select(e => e.Description))}");
    }

    static InvalidOperationException Failure(string message) => new($"Admin bootstrap failed. {message}");
}

/// <summary>Satisfied for users in the Admin role (checked against the database, not the token's role claims).</summary>
public sealed class AdminRequirement : IAuthorizationRequirement;

/// <summary>
/// Runs on every authorization decision, whatever the scheme (bearer API, git Basic, SignalR negotiate): fails disabled
/// or deleted accounts, whose self-contained tokens would otherwise stay valid until expiry, and satisfies
/// <see cref="AdminRequirement"/>. The status is cached per user for <see cref="Ttl"/>; admin changes evict it.
/// </summary>
public sealed class AccountStatusHandler(AppDbContext db, IMemoryCache cache) : IAuthorizationHandler
{
    static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    sealed record Status(bool Active, bool IsAdmin);

    public static string Key(string userId) => $"account-status:{userId}";

    public async Task HandleAsync(AuthorizationHandlerContext context)
    {
        if (context.User.FindFirstValue(ClaimTypes.NameIdentifier) is not { } id) return;
        var status = (await cache.GetOrCreateAsync(Key(id), entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = Ttl;
            return LoadAsync(id);
        }))!;
        if (!status.Active)
        {
            context.Fail(new AuthorizationFailureReason(this, "The account is disabled."));
            return;
        }
        if (status.IsAdmin)
            foreach (var r in context.PendingRequirements.OfType<AdminRequirement>().ToList())
                context.Succeed(r);
    }

    async Task<Status> LoadAsync(string id)
    {
        // One statement checks "exists and not disabled" and records LastSeenAt (hence its ~TTL granularity).
        var active = await db.Users
            .Where(u => u.Id == id && (u.LockoutEnd == null || u.LockoutEnd < User.DisabledFrom))
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.LastSeenAt, DateTimeOffset.UtcNow)) > 0;
        return new(active, active && await db.AdminIds.ContainsAsync(id));
    }
}
