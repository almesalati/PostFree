using Microsoft.AspNetCore.SignalR.Client;
using H = PostFree.Core.Server.WorkspaceHubContract;

namespace PostFree.Core.Server;

/// <summary>
/// Live presence, item edits, pull request and branch changes for one workspace at a time. Reconnects automatically and re-joins the current
/// workspace (restoring presence). Events fire on a SignalR thread; marshal to the UI thread yourself.
/// Nothing sent here is persisted: git stays the source of truth.
/// </summary>
public sealed class RealtimeClient : IAsyncDisposable
{
    readonly HubConnection _hub;
    Guid? _workspaceId;
    Guid? _itemId;
    bool _watchingLog;

    public event Action<PresenceDto>? PresenceChanged;
    public event Action<ItemChangedDto>? ItemChanged;
    public event Action<ItemDeletedDto>? ItemDeleted;
    public event Action<ItemMovedDto>? ItemMoved;
    /// <summary>A member pushed to the workspace repo: pull now instead of waiting for the next auto-sync.</summary>
    public event Action<PushedDto>? Pushed;
    public event Action<PullRequestDto>? PullRequestChanged;
    public event Action<BranchesChangedDto>? BranchesChanged;
    /// <summary>Admins after <see cref="WatchServerLogAsync"/>: a batch of new server log entries, oldest first.</summary>
    public event Action<IReadOnlyList<ServerLogEntryDto>>? ServerLog;

    /// <param name="serverBase">Server root, e.g. <c>https://host/</c>.</param>
    /// <param name="accessToken">Identity bearer token (e.g. <see cref="PostFreeClient.GetAccessTokenAsync"/>); called on every (re)connect.</param>
    public RealtimeClient(Uri serverBase, Func<Task<string?>> accessToken)
    {
        _hub = new HubConnectionBuilder()
            .WithUrl(new Uri(serverBase, H.Path.TrimStart('/')), o => o.AccessTokenProvider = accessToken)
            .WithAutomaticReconnect()
            .Build();
        _hub.On<PresenceDto>(H.PresenceChanged, p => PresenceChanged?.Invoke(p));
        _hub.On<ItemChangedDto>(H.ItemChanged, e => ItemChanged?.Invoke(e));
        _hub.On<ItemDeletedDto>(H.ItemDeleted, e => ItemDeleted?.Invoke(e));
        _hub.On<ItemMovedDto>(H.ItemMoved, e => ItemMoved?.Invoke(e));
        _hub.On<PushedDto>(H.Pushed, e => Pushed?.Invoke(e));
        _hub.On<PullRequestDto>(H.PullRequestChanged, e => PullRequestChanged?.Invoke(e));
        _hub.On<BranchesChangedDto>(H.BranchesChanged, e => BranchesChanged?.Invoke(e));
        _hub.On<ServerLogEntryDto[]>(H.ServerLog, e => ServerLog?.Invoke(e));
        _hub.Reconnected += async _ =>
        {
            // A new connection has no group membership or presence on the server.
            if (_watchingLog) await _hub.InvokeAsync(H.WatchServerLog).ConfigureAwait(false);
            if (_workspaceId is { } id)
            {
                await _hub.InvokeAsync<List<PresenceDto>>(H.JoinWorkspace, id).ConfigureAwait(false);
                if (_itemId is not null) await _hub.InvokeAsync(H.SetPresence, id, _itemId).ConfigureAwait(false);
            }
            Reconnected?.Invoke();
        };
    }

    public HubConnectionState State => _hub.State;
    public string? ConnectionId => _hub.ConnectionId;
    public Guid? WorkspaceId => _workspaceId;

    public Task StartAsync(CancellationToken ct = default) => _hub.StartAsync(ct);

    /// <summary>Joins (leaving any previous workspace) and returns who else is there. Throws <c>HubException</c> if not a member.</summary>
    public async Task<IReadOnlyList<PresenceDto>> JoinAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (_workspaceId is { } current && current != workspaceId) await LeaveAsync(ct).ConfigureAwait(false);
        var present = await _hub.InvokeAsync<List<PresenceDto>>(H.JoinWorkspace, workspaceId, ct).ConfigureAwait(false);
        (_workspaceId, _itemId) = (workspaceId, null);
        return present;
    }

    public async Task LeaveAsync(CancellationToken ct = default)
    {
        if (_workspaceId is not { } id) return;
        (_workspaceId, _itemId) = (null, null);
        await _hub.InvokeAsync(H.LeaveWorkspace, id, ct).ConfigureAwait(false);
    }

    /// <summary>What this user is viewing/editing now (null: nothing).</summary>
    public async Task SetPresenceAsync(Guid? itemId, CancellationToken ct = default)
    {
        await _hub.InvokeAsync(H.SetPresence, Current, itemId, ct).ConfigureAwait(false);
        _itemId = itemId;
    }

    /// <summary>Editors/Owners only. <paramref name="relativePath"/>: forward slashes, under collections/, environments/, monitors/, or workspace.json.</summary>
    public Task SendItemChangedAsync(string relativePath, string json, CancellationToken ct = default) =>
        _hub.InvokeAsync(H.ItemChanged, Current, relativePath, json, ct);

    public Task SendItemDeletedAsync(string relativePath, CancellationToken ct = default) =>
        _hub.InvokeAsync(H.ItemDeleted, Current, relativePath, ct);

    public Task SendItemMovedAsync(string oldPath, string newPath, CancellationToken ct = default) =>
        _hub.InvokeAsync(H.ItemMoved, Current, oldPath, newPath, ct);

    /// <summary>Admins only (throws <c>HubException</c> otherwise): <see cref="ServerLog"/> fires for new server log entries.</summary>
    public async Task WatchServerLogAsync(CancellationToken ct = default)
    {
        await _hub.InvokeAsync(H.WatchServerLog, ct).ConfigureAwait(false);
        _watchingLog = true;
    }

    public async Task UnwatchServerLogAsync(CancellationToken ct = default)
    {
        _watchingLog = false;
        if (_hub.State == HubConnectionState.Connected) await _hub.InvokeAsync(H.UnwatchServerLog, ct).ConfigureAwait(false);
    }

    /// <summary>Raised after an automatic reconnect (the server log watch is renewed first).</summary>
    public event Action? Reconnected;

    Guid Current => _workspaceId ?? throw new InvalidOperationException("Join a workspace first.");

    public ValueTask DisposeAsync() => _hub.DisposeAsync();
}
