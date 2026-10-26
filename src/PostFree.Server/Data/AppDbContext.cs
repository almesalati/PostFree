using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using PostFree.Core.Server;

namespace PostFree.Server.Data;

public sealed class User : IdentityUser
{
    [MaxLength(100)] public string? DisplayName { get; set; }
}

public sealed class Workspace
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    [MaxLength(200)] public required string Name { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public required string CreatedBy { get; init; }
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

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : IdentityDbContext<User>(options)
{
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<WorkspaceMember> Members => Set<WorkspaceMember>();
    public DbSet<Invite> Invites => Set<Invite>();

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
    }
}
