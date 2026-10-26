using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using PostFree.Core.Model;
using PostFree.Core.Server;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

public enum RealtimeStatus { Offline, Reconnecting, Live }

/// <summary>A teammate's connection in the open workspace.</summary>
public sealed record Peer(string ConnectionId, string UserId, string DisplayName, Guid? ItemId, string Viewing, bool Online = true)
{
    static readonly Brush[] Palette = [.. new[] { 0x2F7FD8, 0xD93F3F, 0x2EA043, 0x9B59B6, 0xE08A00, 0x009E9E, 0xE10098, 0x6B7A8F }.Select(MakeBrush)];

    public string Initials
    {
        get
        {
            var name = DisplayName.Split('@')[0];
            var parts = name.Split([' ', '.', '_', '-'], StringSplitOptions.RemoveEmptyEntries);
            var initials = parts.Length >= 2 ? $"{parts[0][0]}{parts[1][0]}" : name.Length > 0 ? name[..Math.Min(2, name.Length)] : "?";
            return initials.ToUpperInvariant();
        }
    }

    /// <summary>Same color for the same user on every client (string.GetHashCode is per-process).</summary>
    public Brush Brush => Palette[UserId.Aggregate(2166136261u, (h, c) => (h ^ c) * 16777619u) % (uint)Palette.Length];

    public string Tooltip => $"{DisplayName}\n{Viewing}";

    static Brush MakeBrush(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// Live collaboration for one open, server-linked workspace: sends local file changes to teammates, applies theirs,
/// and tracks who is viewing what. Git stays the source of truth; this only makes open clients converge before the next sync.
/// Threading: file I/O and sends run off the UI thread; only peers, status and the final reload are posted to it.
/// </summary>
public sealed partial class RealtimeSession : ObservableObject, IAsyncDisposable
{
    static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(250), ReloadDelay = TimeSpan.FromMilliseconds(300),
        EchoWindow = TimeSpan.FromSeconds(2), Poll = TimeSpan.FromSeconds(1), MaxBackoff = TimeSpan.FromSeconds(30);
    static readonly string[] ItemRoots = ["collections/", "environments/", "monitors/"];

    readonly string _root;
    readonly RealtimeClient _client;
    readonly Action<Action> _post;
    readonly CancellationTokenSource _stop = new();
    readonly Channel<Func<Task>> _outbox = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    readonly Lock _gate = new();
    readonly Dictionary<string, CancellationTokenSource> _pendingWrites = [];
    readonly Dictionary<string, DateTime> _echo = []; // workspace-relative path → ignore local writes there until (UTC)
    readonly HashSet<string> _appliedBy = [];
    readonly ConcurrentDictionary<string, string> _names = new();
    CancellationTokenSource? _reloadDelay;
    volatile string? _joinedConnection;
    volatile bool _readOnly = true;
    Guid? _viewing;
    RealtimeStatus _published = RealtimeStatus.Offline;
    int _sent, _received;

    /// <summary>The session of the workspace shown in the main window (for per-row presence controls).</summary>
    public static RealtimeSession? Current { get; set; }

    /// <summary>The current session's peers changed (raised on the UI thread).</summary>
    public static event Action? PresenceUpdated;

    /// <param name="post">Runs an action on the UI thread without blocking the caller.</param>
    public RealtimeSession(WorkspaceViewModel owner, PostFreeClient api, Uri serverBase, Guid workspaceId, Action<Action> post)
    {
        (Owner, Api, WorkspaceId, _post) = (owner, api, workspaceId, post);
        _root = Path.TrimEndingDirectorySeparator(owner.Store.Root) + Path.DirectorySeparatorChar;
        _client = new RealtimeClient(serverBase, async () => await api.GetAccessTokenAsync().ConfigureAwait(false));
        _client.PresenceChanged += p =>
        {
            _names[p.UserId] = p.DisplayName;
            _post(() => OnPresence(p));
        };
        _client.ItemChanged += e => Incoming(e.WorkspaceId, () => ApplyIncomingChange(e.RelativePath, e.Json, e.UserId));
        _client.ItemDeleted += e => Incoming(e.WorkspaceId, () => ApplyIncomingDelete(e.RelativePath, e.UserId));
        _client.ItemMoved += e => Incoming(e.WorkspaceId, () => ApplyIncomingMove(e.OldPath, e.NewPath, e.UserId));
        owner.Store.Mutated += OnStoreMutated;
        owner.PropertyChanged += OnOwnerPropertyChanged;
        UpdateViewing();
        _ = Task.Run(ConnectLoopAsync);
        _ = Task.Run(SendLoopAsync);
    }

    public WorkspaceViewModel Owner { get; }
    public PostFreeClient Api { get; }
    public Guid WorkspaceId { get; }

    /// <summary>Teammates' connections (not this one). UI thread only.</summary>
    public ObservableCollection<Peer> Peers { get; } = [];

    [ObservableProperty] public partial IReadOnlyList<Peer> OnlineShown { get; private set; } = [];
    [ObservableProperty] public partial string OnlineMore { get; private set; } = "";
    [ObservableProperty] public partial string OnlineMoreTip { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(StatusTip))]
    public partial RealtimeStatus Status { get; private set; }

    /// <summary>Viewer in this workspace: local changes are not sent.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(StatusTip))]
    public partial bool IsReadOnly { get; private set; }

    public string StatusText => Status switch
    {
        RealtimeStatus.Live => IsReadOnly ? "Read-only" : "Live",
        RealtimeStatus.Reconnecting => "Reconnecting",
        _ => "Offline",
    };

    public string StatusTip => Status switch
    {
        RealtimeStatus.Live => IsReadOnly ? "Live, read-only: you see teammates' changes; yours stay local" : "Live: saved changes are shared with teammates",
        RealtimeStatus.Reconnecting => "Reconnecting to the server…",
        _ => "Offline: changes are shared on the next sync",
    };

    /// <summary>Local changes sent / teammates' changes applied (diagnostics and tests).</summary>
    public int SentCount => _sent;
    public int ReceivedCount => _received;

    public IReadOnlyList<Peer> ViewersOf(Guid itemId) => [.. Peers.Where(p => p.ItemId == itemId).DistinctBy(p => p.UserId)];

    bool IsJoined => _client.State == HubConnectionState.Connected && _joinedConnection is { } c && c == _client.ConnectionId;

    // ---- Connection ----

    /// <summary>Starts, joins and keeps joined: retries with backoff when the server is unreachable, re-joins after reconnects.</summary>
    async Task ConnectLoopAsync()
    {
        var backoff = TimeSpan.FromSeconds(2);
        while (!_stop.IsCancellationRequested)
        {
            var wait = Poll;
            try
            {
                if (_client.State == HubConnectionState.Disconnected) await _client.StartAsync(_stop.Token).ConfigureAwait(false);
                if (_client.State == HubConnectionState.Connected && _joinedConnection != _client.ConnectionId) await JoinAsync().ConfigureAwait(false);
                backoff = TimeSpan.FromSeconds(2);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is HubException or HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Forbidden })
            {
                Trace.TraceWarning($"Realtime: not a member of this workspace ({ex.Message})");
                Publish(RealtimeStatus.Offline);
                return;
            }
            catch (Exception ex)
            {
                Trace.TraceInformation($"Realtime: connect failed, retrying in {backoff.TotalSeconds:0}s ({ex.Message})");
                wait = backoff;
                backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
            }
            Publish(IsJoined ? RealtimeStatus.Live : _client.State == HubConnectionState.Disconnected ? RealtimeStatus.Offline : RealtimeStatus.Reconnecting);
            try { await Task.Delay(wait, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    async Task JoinAsync()
    {
        var role = (await Api.GetWorkspaceAsync(WorkspaceId, _stop.Token).ConfigureAwait(false)).Role;
        var present = await _client.JoinAsync(WorkspaceId, _stop.Token).ConfigureAwait(false);
        var self = _client.ConnectionId;
        foreach (var p in present) _names[p.UserId] = p.DisplayName;
        _readOnly = role < WorkspaceRole.Editor;
        _joinedConnection = self;
        var readOnly = _readOnly;
        _post(() =>
        {
            IsReadOnly = readOnly;
            Peers.Clear();
            foreach (var p in present) OnPresence(p);
            PeersChanged();
        });
        _outbox.Writer.TryWrite(SendPresenceAsync); // a (re)join resets presence on the server
    }

    void Publish(RealtimeStatus status)
    {
        if (status == _published) return;
        _published = status;
        _post(() => Status = status);
    }

    // ---- Presence ----

    void OnOwnerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceViewModel.SelectedTab)) UpdateViewing();
    }

    void UpdateViewing()
    {
        var id = (Owner.SelectedTab?.Item as TreeItem)?.Id;
        lock (_gate)
        {
            if (_viewing == id) return;
            _viewing = id;
        }
        _outbox.Writer.TryWrite(SendPresenceAsync);
    }

    async Task SendPresenceAsync()
    {
        if (!IsJoined) return; // the join sends it
        Guid? id;
        lock (_gate) id = _viewing;
        await _client.SetPresenceAsync(id, _stop.Token).ConfigureAwait(false);
    }

    /// <summary>UI thread.</summary>
    void OnPresence(PresenceDto p)
    {
        if (p.WorkspaceId != WorkspaceId || p.ConnectionId == _client.ConnectionId) return;
        var i = Peers.Select((x, n) => (x, n)).FirstOrDefault(t => t.x.ConnectionId == p.ConnectionId, (null!, -1)).n;
        if (!p.Online)
        {
            if (i >= 0) Peers.RemoveAt(i);
        }
        else
        {
            var name = p.ItemId is { } id ? Owner.Workspace.AllItems().FirstOrDefault(t => t.Id == id)?.Name ?? "an item" : null;
            var peer = new Peer(p.ConnectionId, p.UserId, p.DisplayName, p.ItemId, name is null ? "Online" : $"Viewing {name}");
            if (i >= 0) Peers[i] = peer;
            else Peers.Add(peer);
        }
        PeersChanged();
    }

    void PeersChanged()
    {
        var users = Peers.DistinctBy(p => p.UserId).ToList();
        OnlineShown = [.. users.Take(3)];
        OnlineMore = users.Count > 3 ? $"+{users.Count - 3}" : "";
        OnlineMoreTip = string.Join("\n", users.Skip(3).Select(u => u.Tooltip));
        if (Current == this) PresenceUpdated?.Invoke();
    }

    // ---- Outgoing ----

    /// <summary>Raised by the store after a local file change (usually on the UI thread): no I/O here, only queueing.</summary>
    void OnStoreMutated(StoreMutation kind, string fullPath, string? oldFullPath)
    {
        if (_readOnly || _stop.IsCancellationRequested) return;
        var path = Relative(fullPath);
        var oldPath = oldFullPath is null ? null : Relative(oldFullPath);
        if (path is null || (oldFullPath is not null && oldPath is null) || IsEcho(path) || (oldPath is not null && IsEcho(oldPath))) return;
        lock (_gate)
        {
            if (kind == StoreMutation.Written)
            {
                if (_pendingWrites.Remove(path, out var previous)) previous.Cancel();
                var cts = new CancellationTokenSource();
                _pendingWrites[path] = cts;
                _ = SendWriteAfterDelayAsync(path, cts);
                return;
            }
            // Earlier writes go first so teammates apply them before the move/delete.
            foreach (var (pending, cts) in _pendingWrites)
            {
                cts.Cancel();
                _outbox.Writer.TryWrite(() => SendWriteAsync(pending));
            }
            _pendingWrites.Clear();
            _outbox.Writer.TryWrite(kind == StoreMutation.Deleted
                ? () => Count(_client.SendItemDeletedAsync(path, _stop.Token))
                : () => Count(_client.SendItemMovedAsync(oldPath!, path, _stop.Token)));
        }
    }

    async Task SendWriteAfterDelayAsync(string path, CancellationTokenSource cts)
    {
        try { await Task.Delay(Debounce, cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        lock (_gate)
        {
            if (!_pendingWrites.TryGetValue(path, out var current) || current != cts) return;
            _pendingWrites.Remove(path);
            _outbox.Writer.TryWrite(() => SendWriteAsync(path));
        }
    }

    async Task SendWriteAsync(string path)
    {
        string json;
        // NOTE: read at send time; a file moved away within the debounce window is skipped (the next git sync carries it).
        try { json = await File.ReadAllTextAsync(Path.Combine(_root, path), _stop.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return; }
        if (IsEcho(path)) return;
        await Count(_client.SendItemChangedAsync(path, json, _stop.Token)).ConfigureAwait(false);
    }

    async Task Count(Task send)
    {
        await send.ConfigureAwait(false);
        Interlocked.Increment(ref _sent);
    }

    /// <summary>One sender, in order, off the UI thread. Failures are logged, never surfaced to save paths.</summary>
    async Task SendLoopAsync()
    {
        try
        {
            await foreach (var send in _outbox.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                // NOTE: changes made while offline are not queued; teammates get them through git sync.
                if (!IsJoined) continue;
                try { await send().ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { Trace.TraceWarning($"Realtime: send failed ({ex.Message})"); }
            }
        }
        catch (OperationCanceledException) { /* stopped */ }
    }

    string? Relative(string fullPath)
    {
        var rel = Path.GetRelativePath(_root, fullPath).Replace('\\', '/');
        return IsItemPath(rel) ? rel : null;
    }

    // ---- Echo suppression ----

    void Suppress(string path)
    {
        lock (_gate) _echo[path] = DateTime.UtcNow + EchoWindow;
    }

    bool IsEcho(string path)
    {
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            foreach (var expired in _echo.Where(e => e.Value < now).Select(e => e.Key).ToList()) _echo.Remove(expired);
            return _echo.Keys.Any(p => path == p || path.StartsWith(p + "/", StringComparison.Ordinal));
        }
    }

    // ---- Incoming (SignalR thread: file I/O here, never on the UI thread) ----

    void Incoming(Guid workspaceId, Action apply)
    {
        if (workspaceId != WorkspaceId || _stop.IsCancellationRequested) return;
        try { apply(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.TraceWarning($"Realtime: could not apply a teammate's change ({ex.Message})"); }
    }

    void ApplyIncomingChange(string path, string json, string userId)
    {
        if (Resolve(path) is not { } full || !IsValidItem(path, json)) return;
        Suppress(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var tmp = full + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, full, overwrite: true);
        // NOTE: switch to WorkspaceViewModel.ApplyRemoteChange/Delete/Move once available
        QueueReload(userId);
    }

    void ApplyIncomingDelete(string path, string userId)
    {
        if (path == WorkspaceStore.WorkspaceFile || Resolve(path) is not { } full) return;
        Suppress(path);
        if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
        else if (File.Exists(full)) File.Delete(full);
        else return;
        // NOTE: switch to WorkspaceViewModel.ApplyRemoteChange/Delete/Move once available
        QueueReload(userId);
    }

    void ApplyIncomingMove(string oldPath, string newPath, string userId)
    {
        if (Resolve(oldPath) is not { } from || Resolve(newPath) is not { } to) return;
        Suppress(oldPath);
        Suppress(newPath);
        if (Directory.Exists(from) && !newPath.EndsWith(".json", StringComparison.Ordinal))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
            {
                var hop = from + ".tmp-" + Guid.NewGuid().ToString("N")[..8]; // case-only rename on Windows
                Directory.Move(from, hop);
                from = hop;
            }
            Directory.Move(from, to);
        }
        else if (File.Exists(from) && ItemType(oldPath) is { } type && type == ItemType(newPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(from, to, overwrite: true);
        }
        else return;
        // NOTE: switch to WorkspaceViewModel.ApplyRemoteChange/Delete/Move once available
        QueueReload(userId);
    }

    /// <summary>Coalesces a burst of teammates' changes into one reload: parsed off-thread, re-bound on the UI thread.</summary>
    void QueueReload(string userId)
    {
        Interlocked.Increment(ref _received);
        lock (_gate)
        {
            _appliedBy.Add(_names.GetValueOrDefault(userId, "a teammate"));
            _reloadDelay?.Cancel();
            _reloadDelay = new();
            _ = ReloadAfterDelayAsync(_reloadDelay.Token);
        }
    }

    async Task ReloadAfterDelayAsync(CancellationToken ct)
    {
        try { await Task.Delay(ReloadDelay, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        string[] names;
        lock (_gate)
        {
            names = [.. _appliedBy];
            _appliedBy.Clear();
        }
        Workspace fresh;
        try { fresh = Owner.Store.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Trace.TraceWarning($"Realtime: reload failed ({ex.Message})");
            return;
        }
        _post(() =>
        {
            if (_stop.IsCancellationRequested) return;
            Owner.ReloadFromDisk(loaded: fresh);
            // NOTE: both clients now hold the same file content and each auto-commits it, so the next git sync
            // merges two identical changes cleanly instead of conflicting.
            foreach (var name in names) Owner.Changed($"Apply change from {name}");
        });
    }

    /// <summary>Server-validated already; re-checked here because the path decides where we write.</summary>
    string? Resolve(string? path)
    {
        if (!IsItemPath(path) || Path.IsPathRooted(path)) return null;
        var full = Path.GetFullPath(Path.Combine(_root, path!));
        return full.StartsWith(_root, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    static bool IsItemPath(string? path) =>
        path == WorkspaceStore.WorkspaceFile ||
        path is { Length: > 0 and <= 1024 } &&
        ItemRoots.Any(r => path.StartsWith(r, StringComparison.Ordinal)) &&
        path.IndexOfAny(['\\', ':', '\0']) < 0 &&
        path.Split('/').All(s => s is not ("" or "." or ".."));

    static Type? ItemType(string path) => path switch
    {
        WorkspaceStore.WorkspaceFile => typeof(WorkspaceInfo),
        _ when path.EndsWith("/" + WorkspaceStore.FolderFile, StringComparison.Ordinal) => typeof(Folder),
        _ when path.EndsWith(WorkspaceStore.RequestExt, StringComparison.Ordinal) => typeof(RequestItem),
        _ when path.EndsWith(WorkspaceStore.EnvExt, StringComparison.Ordinal) => typeof(EnvironmentModel),
        _ when path.EndsWith(WorkspaceStore.MonitorExt, StringComparison.Ordinal) => typeof(MonitorModel),
        _ => null,
    };

    /// <summary>Only well-formed item files land on disk: a bad one would stop the workspace from loading.</summary>
    static bool IsValidItem(string path, string json)
    {
        if (ItemType(path) is not { } type) return false;
        try { return JsonSerializer.Deserialize(json, type, WorkspaceStore.Json) is not null; }
        catch (JsonException) { return false; }
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;
        Owner.Store.Mutated -= OnStoreMutated;
        Owner.PropertyChanged -= OnOwnerPropertyChanged;
        var joined = IsJoined;
        _stop.Cancel();
        _outbox.Writer.TryComplete();
        try
        {
            if (joined) await _client.LeaveAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            await _client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) { Trace.TraceInformation($"Realtime: leave failed ({ex.Message})"); }
    }
}
