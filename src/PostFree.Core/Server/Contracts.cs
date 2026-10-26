using System.Text.Json.Serialization;

namespace PostFree.Core.Server;

/// <summary>Ordered by privilege so <c>role &gt;= Editor</c> means "can write".</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WorkspaceRole>))]
public enum WorkspaceRole { Viewer, Editor, Owner }

public sealed record Credentials(string Email, string Password);
public sealed record RefreshRequest(string RefreshToken);
public sealed record AuthTokens(string TokenType, string AccessToken, long ExpiresIn, string RefreshToken);

public sealed record MeResponse(string Id, string Email, string? DisplayName);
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
    public const string PresenceChanged = nameof(PresenceChanged);
}

/// <summary>Who is in a workspace and what they're looking at. <c>Online</c> false: that connection left.</summary>
public sealed record PresenceDto(Guid WorkspaceId, string UserId, string DisplayName, Guid? ItemId, string ConnectionId, bool Online = true);

/// <summary>Paths are workspace-relative with forward slashes; <c>Json</c> is the item file's content.</summary>
public sealed record ItemChangedDto(Guid WorkspaceId, string RelativePath, string Json, string UserId);
public sealed record ItemDeletedDto(Guid WorkspaceId, string RelativePath, string UserId);
public sealed record ItemMovedDto(Guid WorkspaceId, string OldPath, string NewPath, string UserId);
