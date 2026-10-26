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
