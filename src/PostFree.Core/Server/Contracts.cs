using System.Text.Json.Serialization;

namespace PostFree.Core.Server;

/// <summary>Ordered by privilege so <c>role &gt;= Editor</c> means "can write".</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WorkspaceRole>))]
public enum WorkspaceRole { Viewer, Editor, Owner }

public sealed record Credentials(string Email, string Password);
public sealed record RefreshRequest(string RefreshToken);
public sealed record AuthTokens(string TokenType, string AccessToken, long ExpiresIn, string RefreshToken);

/// <summary><paramref name="IsAdmin"/>: server administrator (role "Admin"); defaults to false for older servers.</summary>
public sealed record MeResponse(string Id, string Email, string? DisplayName, bool IsAdmin = false);
public sealed record UpdateMeRequest(string? DisplayName);

public sealed record WorkspaceDto(Guid Id, string Name, DateTimeOffset CreatedAt, string CreatedBy, WorkspaceRole Role);
public sealed record WorkspaceNameRequest(string Name);

public sealed record MemberDto(string UserId, string Email, string? DisplayName, WorkspaceRole Role);
public sealed record RoleRequest(WorkspaceRole Role);

public sealed record InviteDto(
    string Code, Guid WorkspaceId, WorkspaceRole Role, DateTimeOffset ExpiresAt,
    string CreatedBy, string? RedeemedBy, DateTimeOffset? RedeemedAt);

// Hosted mocks

/// <summary>A collection's hosted mock at <c>/mock/{workspaceId}/{collectionId}/...</c>. Off until enabled.</summary>
public sealed record MockSettingsDto(Guid WorkspaceId, Guid CollectionId, bool IsPublic, bool Enabled);
public sealed record MockSettingsRequest(bool IsPublic, bool Enabled);

// Monitors

public sealed record MonitorRequestResult(string Name, int? Status, long Ms, IReadOnlyList<string> FailedTests, string? Error);

public sealed record MonitorRunDto(
    Guid Id, Guid WorkspaceId, Guid MonitorId, DateTimeOffset StartedAt, TimeSpan Duration,
    int TotalTests, int PassedTests, int FailedTests, int Errors, IReadOnlyList<MonitorRequestResult> Results);

// Realtime (SignalR)

/// <summary>Method and event names of the workspace hub, shared by server and clients.</summary>
public static class WorkspaceHubContract
{
    public const string Path = "/hubs/workspace";

    // Client -> server
    public const string JoinWorkspace = nameof(JoinWorkspace), LeaveWorkspace = nameof(LeaveWorkspace), SetPresence = nameof(SetPresence);

    // Client -> server, relayed to the rest of the group as events of the same name
    public const string ItemChanged = nameof(ItemChanged), ItemDeleted = nameof(ItemDeleted), ItemMoved = nameof(ItemMoved);

    // Server -> client
    public const string PresenceChanged = nameof(PresenceChanged), Pushed = nameof(Pushed);
    /// <summary>Payload <see cref="PullRequestDto"/>: created, edited, commented, merged, closed or reopened.</summary>
    public const string PullRequestChanged = nameof(PullRequestChanged);
    /// <summary>Payload <see cref="BranchesChangedDto"/>: a branch was created, moved, deleted or merged into on the server.</summary>
    public const string BranchesChanged = nameof(BranchesChanged);

    // Admins only: WatchServerLog subscribes the connection to ServerLog batches (ServerLogEntryDto[]) until UnwatchServerLog or disconnect.
    public const string WatchServerLog = nameof(WatchServerLog), UnwatchServerLog = nameof(UnwatchServerLog), ServerLog = nameof(ServerLog);
}

/// <summary>Who is in a workspace and what they're looking at. <c>Online</c> false: that connection left.</summary>
public sealed record PresenceDto(Guid WorkspaceId, string UserId, string DisplayName, Guid? ItemId, string ConnectionId, bool Online = true);

/// <summary>Paths are workspace-relative with forward slashes; <c>Json</c> is the item file's content.</summary>
public sealed record ItemChangedDto(Guid WorkspaceId, string RelativePath, string Json, string UserId);
public sealed record ItemDeletedDto(Guid WorkspaceId, string RelativePath, string UserId);
public sealed record ItemMovedDto(Guid WorkspaceId, string OldPath, string NewPath, string UserId);

/// <summary>Someone pushed: <paramref name="Branch"/> is now at <paramref name="Sha"/>; one per branch the push moved or created.
/// Sent to the whole workspace group, pusher included.</summary>
public sealed record PushedDto(Guid WorkspaceId, string Sha, string UserId, string Branch = "main");

// Branches and pull requests. A branch belongs to whoever created it (first push); only its owner pushes to, renames or deletes
// it. The default branch belongs to the workspace's Owners; with RequirePullRequests, Editors reach it through pull requests only.
// A pull request is merged by the owner of its target branch.

public sealed record BranchDto(string Name, string OwnerId, string OwnerName, bool IsDefault, DateTimeOffset CreatedAt);
public sealed record BranchesChangedDto(Guid WorkspaceId, string UserId);

public sealed record WorkspaceSettingsDto(bool RequirePullRequests);

[JsonConverter(typeof(JsonStringEnumConverter<PullRequestState>))]
public enum PullRequestState { Open, Merged, Closed }

/// <param name="Number">Per workspace, from 1.</param>
/// <param name="AuthorId">Server user id, or the git email in local mode.</param>
public sealed record PullRequestDto(
    Guid WorkspaceId, int Number, string Title, string? Description, string SourceBranch, string TargetBranch,
    string AuthorId, string AuthorName, PullRequestState State, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    string? MergedById = null, string? MergedByName = null, DateTimeOffset? MergedAt = null, string? MergeSha = null, int CommentCount = 0);

public sealed record PullRequestCommentDto(Guid Id, int Number, string AuthorId, string AuthorName, string Body, DateTimeOffset At);

public sealed record CreatePullRequestRequest(string Title, string? Description, string SourceBranch, string TargetBranch);
/// <summary>Null fields stay as they are; State: Closed or Open (reopen).</summary>
public sealed record UpdatePullRequestRequest(string? Title = null, string? Description = null, PullRequestState? State = null);
public sealed record AddCommentRequest(string Body);
public sealed record MergePullRequestRequest(Git.MergeStrategy Strategy = Git.MergeStrategy.MergeCommit, bool DeleteSourceBranch = false);
public sealed record MergeConflictDto(IReadOnlyList<string> Conflicts);

// Server administration (role "Admin"; the first admin is provisioned from the Admin__Email / Admin__Password settings).

/// <summary>Who may create accounts through <c>/auth/register</c>. Admins can always create users.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RegistrationMode>))]
public enum RegistrationMode { Open, AdminOnly }

public sealed record AdminUserDto(
    string Id, string Email, string? DisplayName, bool IsAdmin, bool IsDisabled, DateTimeOffset? LastSeenAt, int WorkspaceCount);

public sealed record AdminUserPage(IReadOnlyList<AdminUserDto> Items, int Total);

public sealed record CreateUserRequest(string Email, string Password, string? DisplayName, bool IsAdmin);

/// <summary>Null fields are left unchanged.</summary>
public sealed record UpdateUserRequest(string? DisplayName, bool? IsAdmin, bool? IsDisabled);

public sealed record ResetPasswordRequest(string NewPassword);

public sealed record AdminWorkspaceDto(
    Guid Id, string Name, DateTimeOffset CreatedAt, string OwnerEmail, int MemberCount, long RepoSizeBytes);

public sealed record AdminAddMemberRequest(string Email, WorkspaceRole Role);

public sealed record ServerSettingsDto(RegistrationMode Registration);

public sealed record ServerStatsDto(
    int Users, int Admins, int DisabledUsers, int Workspaces, int Monitors, int PublicMocks, string Version, DateTimeOffset StartedAt);

/// <summary>Same order and values as Microsoft.Extensions.Logging's LogLevel.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ServerLogLevel>))]
public enum ServerLogLevel { Trace, Debug, Information, Warning, Error, Critical }

/// <summary>One server log entry; secrets (tokens, passwords, Authorization values) are already masked by the server.</summary>
/// <param name="Id">Increasing per server process; page with <c>beforeId</c> / <c>afterId</c>.</param>
public sealed record ServerLogEntryDto(
    long Id, DateTimeOffset Time, ServerLogLevel Level, string Category, int EventId, string? EventName,
    string Message, string? Exception, string? TraceId, string? Scope);

/// <summary>Up to <c>take</c> matches in id order (oldest first); <paramref name="HasMore"/>: older matches exist before the first.</summary>
public sealed record ServerLogPage(IReadOnlyList<ServerLogEntryDto> Items, int Total, bool HasMore);

[JsonConverter(typeof(JsonStringEnumConverter<AdminFileKind>))]
public enum AdminFileKind { Directory, File, Link }

/// <param name="Path">Relative to the data root, forward slashes (<c>repos/{id}.git/HEAD</c>).</param>
/// <param name="Workspace">Name of the workspace a repo or mirror folder belongs to.</param>
public sealed record AdminFileEntryDto(string Name, string Path, AdminFileKind Kind, long Size, DateTimeOffset Modified, string? Workspace = null);

public sealed record AdminDirectoryDto(string Path, IReadOnlyList<AdminFileEntryDto> Entries, bool Truncated, string? Workspace = null);

/// <summary>A file's metadata and, for text files, its start. <paramref name="Text"/> is null for binary files and git objects.</summary>
public sealed record AdminFileContentDto(
    string Path, long Size, DateTimeOffset Modified, bool IsBinary, bool Truncated, string? Text, string? Note);

public sealed record ServerHealthDto(
    bool DatabaseOk, double DatabaseLatencyMs, string? DatabaseError,
    long DiskFreeBytes, long DiskTotalBytes,
    long WorkingSetBytes, long GcHeapBytes, int Gen0Collections, int Gen1Collections, int Gen2Collections,
    int Threads, int ThreadPoolThreads, double CpuSeconds, TimeSpan Uptime,
    long RequestsLastMinute, long ErrorsLastMinute, long TotalRequests, long TotalErrors, int RealtimeConnections);

/// <summary>A realtime hub connection and the workspaces it joined.</summary>
public sealed record AdminConnectionDto(
    string ConnectionId, string UserId, string Email, string? DisplayName, DateTimeOffset ConnectedAt, string? RemoteAddress,
    IReadOnlyList<string> Workspaces);

public sealed record AdminRepoInfoDto(
    Guid WorkspaceId, long SizeBytes, long MirrorSizeBytes, DateTimeOffset? LastCommitAt, int BranchCount, int LooseObjects, int Packs);
