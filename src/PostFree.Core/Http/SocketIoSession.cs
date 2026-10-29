using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using PostFree.Core.Model;

namespace PostFree.Core.Http;

public enum SocketIoDirection { Sent, Received }

public enum SocketIoMessageKind { Event, Ack, Note }

/// <summary>A line of a <see cref="SocketIoSession"/> log: an event or ack sent or received (<see cref="Args"/>: a JSON array), or a
/// connection note (<see cref="Args"/>: its text; <see cref="Status"/>: <see cref="SseStatus.Closed"/> when the session ended).</summary>
public sealed record SocketIoMessage(DateTimeOffset Timestamp, SocketIoDirection Direction, SocketIoMessageKind Kind, string Event, string Args,
    int? AckId = null, SseStatus? Status = null);

/// <summary>The server refused the namespace connect (CONNECT_ERROR), e.g. an auth middleware said no.</summary>
public sealed class SocketIoException(string message) : Exception(message);

/// <summary>
/// One Socket.IO client connection (Engine.IO 4 for Socket.IO v3/v4 servers, Engine.IO 3 for v2) over a WebSocket opened by
/// <see cref="HttpEngine"/> (cookies, proxy, certificates, headers, auth and variables as an HTTP send). Joins one namespace,
/// answers the server's pings (Engine.IO 3: sends them), logs every event and ack both ways and answers the acks the server
/// asks for with an empty one. <see cref="Message"/> fires on a background thread. When the connection drops,
/// <see cref="Reconnect"/> reconnects with exponential backoff and jitter; a server-side disconnect or a CONNECT_ERROR ends the session.
/// </summary>
// NOTE: WebSocket transport only, no HTTP long-polling fallback (a server that disables the websocket transport can't be reached);
// add a polling transport behind the same packet handling if one is needed.
// NOTE: binary attachments are shown (as "[binary N bytes] base64"), not sent: args are JSON or text. Add a file arg to send them.
public sealed class SocketIoSession(HttpEngine engine) : IAsyncDisposable
{
    /// <summary>The official client's default connect timeout, for the Engine.IO open and the namespace connect.</summary>
    const int HandshakeTimeoutMs = 20_000;
    const double Jitter = 0.5;

    readonly CancellationTokenSource _stop = new();
    readonly SemaphoreSlim _sendGate = new(1, 1);
    volatile Connection? _current;
    volatile bool _closing;
    Task _loop = Task.CompletedTask;
    int _nextAck = -1;

    public event Action<SocketIoMessage>? Message;

    public bool Reconnect { get; set; }
    /// <summary>The first reconnect delay, doubled per failed attempt up to <see cref="ReconnectDelayMax"/>, ±50 % jitter (the official client's defaults).</summary>
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan ReconnectDelayMax { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The joined namespace ("/" by default).</summary>
    public string Namespace { get; private set; } = "/";

    bool Stopped => _closing || _stop.IsCancellationRequested;

    /// <summary>Opens the transport and joins the namespace. Throws when this first connection fails: <see cref="SocketIoException"/>
    /// (refused), <see cref="WebSocketException"/>, <see cref="HttpRequestException"/> (timeout), <see cref="IOException"/> (not a
    /// Socket.IO server), <see cref="ArgumentException"/> (auth payload not a JSON object) or <see cref="OperationCanceledException"/>.</summary>
    public async Task ConnectAsync(RequestItem request, VariableContext vars, CancellationToken ct = default)
    {
        var s = request.SocketIo ?? new();
        var engineIo = s.EngineIo == 3 ? 3 : 4;
        Namespace = NamespaceOf(vars.Resolve(request.Url), vars.Resolve(s.Namespace));
        // NOTE: Engine.IO 3 (Socket.IO v2) has no connect payload: the auth JSON is not sent there; v2 servers read the query instead.
        var auth = engineIo == 4 && !string.IsNullOrWhiteSpace(s.Auth) ? vars.Resolve(s.Auth).Trim() : null;
        if (auth is not null) CheckObject(auth);
        var spec = new Spec(request, vars, engineIo, auth);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var connection = await OpenAsync(spec, linked.Token).ConfigureAwait(false);
        if (Stopped) // disconnected (or disposed) while connecting
        {
            connection.Dispose();
            throw new OperationCanceledException();
        }
        _current = connection;
        Note($"Connected to {Namespace} (sid {connection.Sid})", SseStatus.Open);
        _loop = Task.Run(() => RunAsync(spec, connection), CancellationToken.None);
    }

    static void CheckObject(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return;
        }
        catch (JsonException) { }
        throw new ArgumentException("The auth payload must be a JSON object, e.g. {\"token\": \"…\"}.");
    }

    /// <summary>The namespace to join: <paramref name="ns"/> when set, else the URL's path (as the official client reads
    /// <c>io("https://host/admin")</c>), else "/".</summary>
    public static string NamespaceOf(string url, string? ns)
    {
        if (!string.IsNullOrWhiteSpace(ns)) return "/" + ns.Trim().TrimStart('/');
        if (!url.Contains("://", StringComparison.Ordinal)) url = "http://" + url;
        return Uri.TryCreate(url, UriKind.Absolute, out var u) && u.AbsolutePath.TrimEnd('/') is { Length: > 0 } path ? path : "/";
    }

    async Task<Connection> OpenAsync(Spec spec, CancellationToken ct)
    {
        var connection = new Connection(await engine.OpenSocketIoAsync(spec.Request, spec.Vars, spec.EngineIo, ct).ConfigureAwait(false), spec.EngineIo);
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
        handshake.CancelAfter(HandshakeTimeoutMs);
        try
        {
            if (await connection.ReceiveAsync(handshake.Token).ConfigureAwait(false) is not { Text: ['0', ..] open })
                throw new IOException("Not a Socket.IO server: it did not open an Engine.IO session.");
            connection.ReadOpen(open);
            if (spec.EngineIo == 4 || Namespace != "/") // Engine.IO 3 joins "/" by itself
                await SendAsync(connection, new SocketIoPacket(SocketIoPacketType.Connect, Namespace, null, spec.Auth).Encode(), handshake.Token).ConfigureAwait(false);
            while (true)
            {
                var frame = await connection.ReceiveAsync(handshake.Token).ConfigureAwait(false)
                    ?? throw new IOException("The server closed the connection during the handshake.");
                if (frame.Text is "2" && spec.EngineIo == 4) await SendAsync(connection, "3", handshake.Token).ConfigureAwait(false);
                if (frame.Text is not ['4', ..] text || !SocketIoPacket.TryDecode(text.AsSpan(1), out var p) || p.Namespace != Namespace) continue;
                if (p.Type == SocketIoPacketType.ConnectError) throw new SocketIoException(SocketIoPacket.ErrorMessage(p.Data));
                if (p.Type != SocketIoPacketType.Connect) continue;
                if (SidOf(p.Data) is { } sid) connection.Sid = sid;
                return connection;
            }
        }
        catch (OperationCanceledException ex) when (handshake.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            connection.Dispose();
            throw new IOException($"The Socket.IO handshake timed out after {HandshakeTimeoutMs / 1000} s.", ex);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    static string? SidOf(string? data)
    {
        if (string.IsNullOrEmpty(data)) return null;
        try
        {
            using var doc = JsonDocument.Parse(data);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("sid", out var sid) ? sid.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    async Task RunAsync(Spec spec, Connection? connection)
    {
        var attempt = 0;
        try
        {
            while (true)
            {
                string reason;
                var retry = true;
                try { (reason, retry) = await ReadAsync(spec, connection!).ConfigureAwait(false); }
                catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException && !Stopped)
                {
                    reason = ex is OperationCanceledException ? "Ping timeout" : ex.Message;
                }
                finally
                {
                    _current = null;
                    connection!.Dispose();
                }
                connection = null;
                if (Stopped) return;
                if (!retry || !Reconnect)
                {
                    Note(reason, SseStatus.Closed);
                    return;
                }

                while (connection is null)
                {
                    var delay = Backoff(attempt++);
                    Note($"{reason.TrimEnd('.')}. Reconnecting in {delay.TotalSeconds:0.##} s (attempt {attempt})…", SseStatus.Reconnecting);
                    await Task.Delay(delay, _stop.Token).ConfigureAwait(false);
                    try { connection = await OpenAsync(spec, _stop.Token).ConfigureAwait(false); }
                    catch (SocketIoException ex)
                    {
                        Note(ex.Message, SseStatus.Closed); // the server answered and refused: no retry
                        return;
                    }
                    catch (Exception ex) when (ex is WebSocketException or IOException or HttpRequestException && !Stopped) { reason = ex.Message; }
                    if (connection is null && !Reconnect)
                    {
                        Note(reason, SseStatus.Closed);
                        return;
                    }
                }
                if (Stopped) return; // the outer finally disposes it
                attempt = 0;
                _current = connection;
                Note($"Reconnected to {Namespace} (sid {connection.Sid})", SseStatus.Open);
            }
        }
        catch (Exception) when (Stopped) { /* disconnected */ }
        catch (Exception ex) { Note(ex.Message, SseStatus.Closed); } // never leave the session looking connected
        finally
        {
            if (connection is not null && _current is null) connection.Dispose();
            if (Stopped) Note("Disconnected", SseStatus.Closed);
        }
    }

    /// <summary>Reads one connection until it ends: the reason, and whether reconnecting makes sense.</summary>
    async Task<(string Reason, bool Retry)> ReadAsync(Spec spec, Connection c)
    {
        // Engine.IO 4: the server pings every interval; Engine.IO 3: the client does and the server's pongs keep it alive.
        var liveness = TimeSpan.FromMilliseconds(c.PingInterval + c.PingTimeout);
        using var alive = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        alive.CancelAfter(liveness);
        var heartbeat = spec.EngineIo == 3 ? HeartbeatAsync(c, alive.Token) : Task.CompletedTask;
        SocketIoPacket binary = default;
        List<byte[]> attachments = [];
        try
        {
            while (true)
            {
                if (await c.ReceiveAsync(alive.Token).ConfigureAwait(false) is not { } frame) return ("The server closed the connection", true);
                alive.CancelAfter(liveness);
                if (frame.Binary is { } bytes)
                {
                    if (binary.Attachments == attachments.Count) continue; // not part of a binary packet
                    attachments.Add(bytes);
                    if (attachments.Count == binary.Attachments)
                        await HandleAsync(c, binary with { Data = SocketIoPacket.FillAttachments(binary.Data ?? "[]", attachments) }).ConfigureAwait(false);
                    continue;
                }
                switch (frame.Text)
                {
                    case "2" when spec.EngineIo == 4:
                        await SendAsync(c, "3", alive.Token).ConfigureAwait(false);
                        continue;
                    case ['1', ..]:
                        return ("The server closed the session", true);
                    case ['4', ..] text when SocketIoPacket.TryDecode(text.AsSpan(1), out var p) && p.Namespace == Namespace:
                        switch (p.Type)
                        {
                            case SocketIoPacketType.Disconnect:
                                return ("The server disconnected the client", false);
                            case SocketIoPacketType.ConnectError:
                                return (SocketIoPacket.ErrorMessage(p.Data), false);
                            case SocketIoPacketType.BinaryEvent or SocketIoPacketType.BinaryAck when p.Attachments > 0:
                                (binary, attachments) = (p, []);
                                continue;
                            default:
                                await HandleAsync(c, p).ConfigureAwait(false);
                                continue;
                        }
                }
            }
        }
        finally
        {
            await alive.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
        }
    }

    async Task HeartbeatAsync(Connection c, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(c.PingInterval, ct).ConfigureAwait(false);
                await SendAsync(c, "2", ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException or InvalidOperationException) { }
    }

    async Task HandleAsync(Connection c, SocketIoPacket p)
    {
        switch (p.Type)
        {
            case SocketIoPacketType.Event or SocketIoPacketType.BinaryEvent:
                if (!SocketIoPacket.TrySplitEvent(p.Data ?? "", out var name, out var args)) return;
                Raise(new(DateTimeOffset.Now, SocketIoDirection.Received, SocketIoMessageKind.Event, name, args, p.Id));
                if (p.Id is not { } id) return;
                // NOTE: the server's ack requests are answered at once with no args; a scripted reply would go here.
                await SendAsync(c, new SocketIoPacket(SocketIoPacketType.Ack, Namespace, id, "[]").Encode(), _stop.Token).ConfigureAwait(false);
                Raise(new(DateTimeOffset.Now, SocketIoDirection.Sent, SocketIoMessageKind.Ack, name, "[]", id));
                break;
            case SocketIoPacketType.Ack or SocketIoPacketType.BinaryAck:
                Raise(new(DateTimeOffset.Now, SocketIoDirection.Received, SocketIoMessageKind.Ack, "", p.Data ?? "[]", p.Id));
                break;
        }
    }

    /// <summary>Emits <paramref name="eventName"/> with <paramref name="args"/> (already resolved). Throws <see cref="JsonException"/>
    /// for a JSON arg that isn't, <see cref="InvalidOperationException"/> while not connected.</summary>
    public async Task EmitAsync(string eventName, IReadOnlyList<SocketIoArg> args, bool withAck, CancellationToken ct = default)
    {
        var data = SocketIoPacket.EventData(eventName, args);
        var c = _current ?? throw new InvalidOperationException("Not connected.");
        int? id = withAck ? Interlocked.Increment(ref _nextAck) : null;
        await SendAsync(c, new SocketIoPacket(SocketIoPacketType.Event, Namespace, id, data).Encode(), ct).ConfigureAwait(false);
        SocketIoPacket.TrySplitEvent(data, out _, out var shown);
        Raise(new(DateTimeOffset.Now, SocketIoDirection.Sent, SocketIoMessageKind.Event, eventName, shown, id));
    }

    async Task SendAsync(Connection c, string text, CancellationToken ct)
    {
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try { await c.Socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct).ConfigureAwait(false); }
        finally { _sendGate.Release(); }
    }

    internal TimeSpan Backoff(int attempt)
    {
        var max = ReconnectDelayMax.TotalMilliseconds;
        var ms = Math.Min(max, ReconnectDelay.TotalMilliseconds * Math.Pow(2, Math.Min(attempt, 16)));
        ms += ms * Jitter * (Random.Shared.NextDouble() * 2 - 1);
        return TimeSpan.FromMilliseconds(Math.Min(ms, max));
    }

    void Note(string text, SseStatus status) =>
        Raise(new(DateTimeOffset.Now, SocketIoDirection.Received, SocketIoMessageKind.Note, "", text, null, status));

    void Raise(SocketIoMessage m) => Message?.Invoke(m);

    /// <summary>Leaves the namespace (DISCONNECT, then a close frame), stops any pending reconnect and waits for the loop; raises the closing note.</summary>
    public async Task DisconnectAsync()
    {
        if (Stopped) return;
        _closing = true;
        if (_current is { } c)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await SendAsync(c, new SocketIoPacket(SocketIoPacketType.Disconnect, Namespace).Encode(), timeout.Token).ConfigureAwait(false);
                await c.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        }
        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _stop.Dispose();
        _sendGate.Dispose();
    }

    sealed record Spec(RequestItem Request, VariableContext Vars, int EngineIo, string? Auth);

    readonly record struct Frame(string? Text, byte[]? Binary);

    sealed class Connection(ClientWebSocket socket, int engineIo) : IDisposable
    {
        readonly byte[] _buffer = new byte[16 * 1024];
        readonly MemoryStream _message = new();

        public ClientWebSocket Socket => socket;
        public string Sid { get; set; } = "";
        public int PingInterval { get; private set; } = 25_000;
        public int PingTimeout { get; private set; } = 20_000;

        /// <summary>The Engine.IO open packet: <c>0{"sid":…,"pingInterval":…,"pingTimeout":…}</c>.</summary>
        public void ReadOpen(string open)
        {
            try
            {
                using var doc = JsonDocument.Parse(open.AsMemory(1));
                var root = doc.RootElement;
                if (root.TryGetProperty("sid", out var sid) && sid.ValueKind == JsonValueKind.String) Sid = sid.GetString()!;
                if (root.TryGetProperty("pingInterval", out var i) && i.TryGetInt32(out var interval) && interval > 0) PingInterval = interval;
                if (root.TryGetProperty("pingTimeout", out var t) && t.TryGetInt32(out var timeout) && timeout > 0) PingTimeout = timeout;
            }
            catch (JsonException ex) { throw new IOException("Not a Socket.IO server: unreadable Engine.IO open packet.", ex); }
        }

        /// <summary>The next whole message; null when the server closed the WebSocket.</summary>
        public async Task<Frame?> ReceiveAsync(CancellationToken ct)
        {
            _message.SetLength(0);
            while (true)
            {
                var r = await socket.ReceiveAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close) return null;
                _message.Write(_buffer, 0, r.Count);
                if (!r.EndOfMessage) continue;
                if (r.MessageType == WebSocketMessageType.Text) return new Frame(Encoding.UTF8.GetString(_message.GetBuffer(), 0, (int)_message.Length), null);
                // Engine.IO 3 prefixes a binary message with its packet type (4); Engine.IO 4 sends the bytes alone.
                var skip = engineIo == 3 && _message.Length > 0 ? 1 : 0;
                return new Frame(null, _message.GetBuffer().AsSpan(skip, (int)_message.Length - skip).ToArray());
            }
        }

        public void Dispose()
        {
            socket.Dispose();
            _message.Dispose();
        }
    }
}
