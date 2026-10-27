using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using PostFree.Core.Server;

namespace PostFree.Server.Data;

public sealed class User : IdentityUser
{
    public const string AdminRole = "Admin";

    /// <summary>Lockout end of a disabled account; normal lockouts after failed logins end within minutes.</summary>
    public static readonly DateTimeOffset DisabledUntil = DateTimeOffset.MaxValue;
    /// <summary>Lockouts ending after this mean "disabled" (robust to how the provider stores <see cref="DisabledUntil"/>).</summary>
    public static readonly DateTimeOffset DisabledFrom = new(9000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [MaxLength(100)] public string? DisplayName { get; set; }

    /// <summary>Last authorized request, at most ~30 s stale (updated when the account status cache refreshes).</summary>
    public DateTimeOffset? LastSeenAt { get; set; }
}

/// <summary>Single-row table (<see cref="SingletonId"/>) of settings admins change at runtime.</summary>
public sealed class ServerSettings
{
    public const int SingletonId = 1;

    public int Id { get; init; } = SingletonId;
    public RegistrationMode Registration { get; set; }
}

public sealed class Workspace
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    [MaxLength(200)] public required string Name { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public required string CreatedBy { get; init; }
    /// <summary>Editors reach the default branch through pull requests only.</summary>
    public bool RequirePullRequests { get; set; }
    /// <summary>Last pull request number handed out (numbers are per workspace, from 1).</summary>
    public int PullRequestCount { get; set; }
}

/// <summary>Who owns a branch of the workspace repo: whoever pushed it first. The default branch's row is informational
/// (its owners are the workspace's Owners).</summary>
public sealed class Branch
{
    public Guid WorkspaceId { get; init; }
    [MaxLength(255)] public required string Name { get; init; }
    public required string OwnerId { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class PullRequest
{
    public Guid WorkspaceId { get; init; }
    public int Number { get; init; }
    [MaxLength(200)] public required string Title { get; set; }
    [MaxLength(20000)] public string? Description { get; set; }
    [MaxLength(255)] public required string SourceBranch { get; init; }
    [MaxLength(255)] public required string TargetBranch { get; init; }
    /// <summary>User id; not a foreign key so pull requests outlive deleted accounts.</summary>
    public required string AuthorId { get; init; }
    public PullRequestState State { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? MergedById { get; set; }
    public DateTimeOffset? MergedAt { get; set; }
    [MaxLength(64)] public string? MergeSha { get; set; }
}

public sealed class PullRequestComment
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid WorkspaceId { get; init; }
    public int Number { get; init; }
    public required string AuthorId { get; init; }
    [MaxLength(10000)] public required string Body { get; init; }
    public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class WorkspaceMember
{
    public Guid WorkspaceId { get; init; }
    public required string UserId { get; init; }
    public WorkspaceRole Role { get; set; }
}

public sealed class Invite
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    [MaxLength(64)] public required string Code { get; init; }
    public Guid WorkspaceId { get; init; }
    public WorkspaceRole Role { get; init; }
    public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.UtcNow + Lifetime;
    public required string CreatedBy { get; init; }
    public string? RedeemedBy { get; set; }
    public DateTimeOffset? RedeemedAt { get; set; }
}

public sealed class MockSettings
{
    public Guid WorkspaceId { get; init; }
    public Guid CollectionId { get; init; }
    public bool IsPublic { get; set; }
    public bool Enabled { get; set; }
}

public sealed class MonitorRun
{
    public const int Keep = 100;

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid WorkspaceId { get; init; }
    /// <summary>Id from the monitor file in git; not a foreign key.</summary>
    public Guid MonitorId { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public TimeSpan Duration { get; init; }
    public int TotalTests { get; init; }
    public int PassedTests { get; init; }
    public int FailedTests { get; init; }
    public int Errors { get; init; }
    /// <summary>JSON array of <see cref="MonitorRequestResult"/>.</summary>
    public required string Results { get; init; }
}

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : IdentityDbContext<User>(options)
{
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<WorkspaceMember> Members => Set<WorkspaceMember>();
    public DbSet<Invite> Invites => Set<Invite>();
    public DbSet<MockSettings> MockSettings => Set<MockSettings>();
    public DbSet<MonitorRun> MonitorRuns => Set<MonitorRun>();
    public DbSet<ServerSettings> Settings => Set<ServerSettings>();
    public DbSet<Branch> Branches => Set<Branch>();
    public DbSet<PullRequest> PullRequests => Set<PullRequest>();
    public DbSet<PullRequestComment> PullRequestComments => Set<PullRequestComment>();

    /// <summary>Ids of users in the <see cref="User.AdminRole"/> role.</summary>
    public IQueryable<string> AdminIds =>
        from ur in UserRoles
        join r in Roles on ur.RoleId equals r.Id
        where r.NormalizedName == "ADMIN"
        select ur.UserId;

    /// <summary>The user's role in the workspace, or null if not a member (or no such workspace).</summary>
    public Task<WorkspaceRole?> RoleOfAsync(Guid workspaceId, string userId, CancellationToken ct) =>
        Members.Where(m => m.WorkspaceId == workspaceId && m.UserId == userId)
            .Select(m => (WorkspaceRole?)m.Role).FirstOrDefaultAsync(ct);

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);

        b.Entity<WorkspaceMember>(e =>
        {
            e.HasKey(m => new { m.WorkspaceId, m.UserId });
            e.HasIndex(m => m.UserId);
            e.HasOne<Workspace>().WithMany().HasForeignKey(m => m.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade);
            e.Property(m => m.Role).HasConversion<string>().HasMaxLength(16);
        });

        b.Entity<Invite>(e =>
        {
            e.HasKey(i => i.Code);
            e.HasIndex(i => i.WorkspaceId);
            e.HasOne<Workspace>().WithMany().HasForeignKey(i => i.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
            e.Property(i => i.Role).HasConversion<string>().HasMaxLength(16);
        });

        b.Entity<MockSettings>(e =>
        {
            e.HasKey(m => new { m.WorkspaceId, m.CollectionId });
            e.HasOne<Workspace>().WithMany().HasForeignKey(m => m.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<MonitorRun>(e =>
        {
            e.HasIndex(r => new { r.WorkspaceId, r.MonitorId, r.StartedAt });
            e.HasOne<Workspace>().WithMany().HasForeignKey(r => r.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
            e.Property(r => r.Results).HasColumnType("jsonb");
        });

        b.Entity<Branch>(e =>
        {
            e.HasKey(x => new { x.WorkspaceId, x.Name });
            e.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
            // A deleted account's branches lose their owner row; only workspace Owners can then move them.
            e.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<PullRequest>(e =>
        {
            e.HasKey(p => new { p.WorkspaceId, p.Number });
            e.HasOne<Workspace>().WithMany().HasForeignKey(p => p.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
            e.Property(p => p.State).HasConversion<string>().HasMaxLength(16);
            // At most one open pull request per source -> target.
            e.HasIndex(p => new { p.WorkspaceId, p.SourceBranch, p.TargetBranch }).IsUnique().HasFilter("\"State\" = 'Open'");
        });

        b.Entity<PullRequestComment>(e =>
        {
            e.HasIndex(c => new { c.WorkspaceId, c.Number, c.At });
            e.HasOne<PullRequest>().WithMany().HasForeignKey(c => new { c.WorkspaceId, c.Number }).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ServerSettings>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Registration).HasConversion<string>().HasMaxLength(16);
        });
    }
}
