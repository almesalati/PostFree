using System.Collections.Concurrent;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using PostFree.Core.Server;
using PostFree.Server.Common;
using PostFree.Server.Data;
using PostFree.Server.Features.Admin;
using H =PostFree.Core.Server.WorkspaceHubContract;

namespace PostFree.Server.Features.Realtime;

public sealed class RealtimeEndpoints : IEndpointGroup
{
    // Bearer explicitly: the default policy scheme only forwards to bearer when an Authorization header is present,
    // but browsers' WebSockets send the token as ?access_token= (see OnMessageReceived in Program.cs).
    public void Map(IEndpointRouteBuilder app) =>
        app.MapHub<WorkspaceHub>(H.Path)
            .RequireAuthorization(p => p.AddAuthenticationSchemes(IdentityConstants.BearerScheme).RequireAuthenticatedUser());
}

/// <summary>
/// Who is connected to which workspace and what they're viewing.
/// NOTE: in-memory, so single-instance only; scaling out needs a Redis backplane and shared presence.
/// </summary>
public sealed class PresenceTracker
{
    /// <summary>An open hub connection, for the admin connections list.</summary>
    public sealed record Connection(HubCallerContext Context, DateTimeOffset ConnectedAt, string? RemoteAddress);

    readonly ConcurrentDictionary<(Guid WorkspaceId, string ConnectionId), PresenceDto> _presence = new();
    readonly ConcurrentDictionary<string, Connection> _connections = new();

    public void Connected(HubCallerContext connection) =>
        _connections[connection.ConnectionId] = new(connection, DateTimeOffset.UtcNow, connection.GetHttpContext()?.Connection.RemoteIpAddress?.ToString());

    public void Disconnected(string connectionId) => _connections.TryRemove(connectionId, out _);

    public int ConnectionCount => _connections.Count;

    /// <summary>Every open connection with the workspaces it joined.</summary>
    public List<(Connection Connection, List<Guid> Workspaces)> Connections()
    {
        var joined = _presence.Keys.ToLookup(k => k.ConnectionId, k => k.WorkspaceId);
        return [.. _connections.Values.Select(c => (c, joined[c.Context.ConnectionId].ToList()))];
    }

    /// <summary>Closes every hub connection of the user (disabled or deleted account, lost admin role); reconnects then fail
    /// authorization or have to join again.</summary>
    public void Abort(string userId)
    {
        foreach (var c in _connections.Values)
            if (c.Context.UserIdentifier == userId) c.Context.Abort();
    }

    public PresenceDto Set(PresenceDto p) => _presence[(p.WorkspaceId, p.ConnectionId)] = p;

    public PresenceDto? Get(Guid workspaceId, string connectionId) => _presence.GetValueOrDefault((workspaceId, connectionId));

    public PresenceDto? Remove(Guid workspaceId, string connectionId) =>
        _presence.TryRemove((workspaceId, connectionId), out var p) ? p : null;

    // NOTE: linear scans; fine for the connection counts one instance can hold.
    public List<PresenceDto> In(Guid workspaceId) => [.. _presence.Values.Where(p => p.WorkspaceId == workspaceId)];

    public List<PresenceDto> RemoveConnection(string connectionId) =>
        [.. _presence.Keys.Where(k => k.ConnectionId == connectionId).Select(k => Remove(k.WorkspaceId, k.ConnectionId)).OfType<PresenceDto>()];
}

/// <summary>
/// Live collaboration relay. Nothing here is persisted: clients auto-commit and sync through git, which stays the
/// source of truth; these messages only make other open clients update before the next sync (last writer wins).
/// </summary>
public sealed class WorkspaceHub(AppDbContext db, PresenceTracker presence, ServerLog log) : Hub
{
    static readonly string[] ItemRoots = ["collections/", "environments/", "monitors/"];

    public async Task<List<PresenceDto>> JoinWorkspace(Guid workspaceId)
    {
        await RequireRoleAsync(workspaceId, WorkspaceRole.Viewer);
        var userId = Context.User!.Id();
        var name = await db.Users.Where(u => u.Id == userId).Select(u => u.DisplayName ?? u.Email).FirstOrDefaultAsync(Context.ConnectionAborted);
        // Group first: anyone listed as present already receives the workspace's events.
        await Groups.AddToGroupAsync(Context.ConnectionId, Group(workspaceId), Context.ConnectionAborted);
        var me = presence.Set(new(workspaceId, userId, name ?? userId, null, Context.ConnectionId));
        await Clients.OthersInGroup(Group(workspaceId)).SendAsync(H.PresenceChanged, me, Context.ConnectionAborted);
        return presence.In(workspaceId);
    }

    public async Task LeaveWorkspace(Guid workspaceId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, Group(workspaceId), Context.ConnectionAborted);
        if (presence.Remove(workspaceId, Context.ConnectionId) is { } p)
            await Clients.Group(Group(workspaceId)).SendAsync(H.PresenceChanged, p with { Online = false }, Context.ConnectionAborted);
    }

    public async Task SetPresence(Guid workspaceId, Guid? itemId)
    {
        var current = presence.Get(workspaceId, Context.ConnectionId) ?? throw new HubException("Join the workspace first.");
        var updated = presence.Set(current with { ItemId = itemId });
        await Clients.OthersInGroup(Group(workspaceId)).SendAsync(H.PresenceChanged, updated, Context.ConnectionAborted);
    }

    public async Task ItemChanged(Guid workspaceId, string relativePath, string json)
    {
        await RequireEditorAsync(workspaceId, relativePath);
        await Clients.OthersInGroup(Group(workspaceId)).SendAsync(H.ItemChanged,
            new ItemChangedDto(workspaceId, relativePath, json, Context.User!.Id()), Context.ConnectionAborted);
    }

    public async Task ItemDeleted(Guid workspaceId, string relativePath)
    {
        await RequireEditorAsync(workspaceId, relativePath);
        await Clients.OthersInGroup(Group(workspaceId)).SendAsync(H.ItemDeleted,
            new ItemDeletedDto(workspaceId, relativePath, Context.User!.Id()), Context.ConnectionAborted);
    }

    public async Task ItemMoved(Guid workspaceId, string oldPath, string newPath)
    {
        await RequireEditorAsync(workspaceId, oldPath, newPath);
        await Clients.OthersInGroup(Group(workspaceId)).SendAsync(H.ItemMoved,
            new ItemMovedDto(workspaceId, oldPath, newPath, Context.User!.Id()), Context.ConnectionAborted);
    }

    /// <summary>Admins only: the connection receives <see cref="H.ServerLog"/> batches. Losing the admin role closes the connection.</summary>
    public async Task WatchServerLog()
    {
        if (!await db.AdminIds.ContainsAsync(Context.User!.Id(), Context.ConnectionAborted)) throw new HubException("Admins only.");
        await Groups.AddToGroupAsync(Context.ConnectionId, ServerLog.Group, Context.ConnectionAborted);
        log.Watch(Context.ConnectionId);
    }

    public async Task UnwatchServerLog()
    {
        log.Unwatch(Context.ConnectionId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, ServerLog.Group, Context.ConnectionAborted);
    }

    public override Task OnConnectedAsync()
    {
        presence.Connected(Context);
        return base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        presence.Disconnected(Context.ConnectionId);
        log.Unwatch(Context.ConnectionId);
        foreach (var p in presence.RemoveConnection(Context.ConnectionId))
            await Clients.Group(Group(p.WorkspaceId)).SendAsync(H.PresenceChanged, p with { Online = false });
        await base.OnDisconnectedAsync(exception);
    }

    internal static string Group(Guid workspaceId) => $"ws:{workspaceId}";

    async Task RequireEditorAsync(Guid workspaceId, params string[] paths)
    {
        foreach (var path in paths)
            if (!IsItemPath(path)) throw new HubException($"Invalid item path '{path}'.");
        await RequireRoleAsync(workspaceId, WorkspaceRole.Editor);
        if (presence.Get(workspaceId, Context.ConnectionId) is null) throw new HubException("Join the workspace first.");
    }

    // Re-checked per call (one indexed lookup) so removed members and demoted editors are cut off immediately.
    async Task RequireRoleAsync(Guid workspaceId, WorkspaceRole min)
    {
        var role = await db.RoleOfAsync(workspaceId, Context.User!.Id(), Context.ConnectionAborted);
        if (role is null) throw new HubException("Workspace not found.");
        if (role < min) throw new HubException("Viewers can't edit this workspace.");
    }

    /// <summary>Workspace-relative, forward slashes, no traversal, inside the item folders (or workspace.json).</summary>
    internal static bool IsItemPath(string? path) =>
        path == "workspace.json" ||
        path is { Length: > 0 and <= 1024 } &&
        ItemRoots.Any(r => path.StartsWith(r, StringComparison.Ordinal)) &&
        path.IndexOfAny(['\\', ':', '\0']) < 0 &&
        path.Split('/').All(s => s is not ("" or "." or ".."));
}
