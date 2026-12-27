using System.Net;
using System.Net.WebSockets;
using System.Text;
using PostFree.Core.Model;

namespace PostFree.Core.Http;

public enum WsDirection { Sent, Received, Closed }

public sealed record WsMessage(DateTimeOffset Timestamp, WsDirection Direction, string Text);

/// <summary>One WebSocket connection. <see cref="Message"/> fires (on a background thread) for every sent/received message and on close.
/// Uses the proxy and certificate validation of <paramref name="options"/> (pass the engine's <see cref="HttpEngine.Options"/>).</summary>
public sealed class WebSocketSession(HttpOptions? options = null) : IAsyncDisposable
{
    readonly ClientWebSocket _ws = Create(options ?? HttpOptions.Default);
    Task _receiveLoop = Task.CompletedTask;

    public event Action<WsMessage>? Message;
    public WebSocketState State => _ws.State;

    /// <summary>Uses handshake Headers, Subprotocols and auth (Basic/Bearer/ApiKey, OAuth2 with a set or locally stored access token, Digest/NTLM credentials).</summary>
    public async Task ConnectAsync(RequestItem request, VariableContext vars, CancellationToken ct = default)
    {
        var auth = request.EffectiveAuth();
        foreach (var h in request.Headers.Where(h => h.Enabled && !string.IsNullOrWhiteSpace(h.Key)))
            _ws.Options.SetRequestHeader(vars.Resolve(h.Key), vars.Resolve(h.Value));
        foreach (var p in request.WebSocket?.Subprotocols ?? []) _ws.Options.AddSubProtocol(vars.Resolve(p));
        // NOTE: OAuth2 here only uses an access token already set or stored locally; fetch one with HttpEngine.GetOAuth2TokenAsync first.
        if (HttpEngine.AuthHeader(auth, vars, vars.AccessToken(request)) is var (name, value))
            _ws.Options.SetRequestHeader(name, value);
        if (auth.Type is AuthType.Digest or AuthType.Ntlm)
            _ws.Options.Credentials = new NetworkCredential(vars.Resolve(auth.Get(AuthKeys.Username)), vars.Resolve(auth.Get(AuthKeys.Password)), vars.Resolve(auth.Get(AuthKeys.Domain)));

        await _ws.ConnectAsync(new Uri(HttpEngine.WithQueryAuth(vars.Resolve(request.Url), auth, vars)), ct).ConfigureAwait(false);
        _receiveLoop = Task.Run(ReceiveLoopAsync, CancellationToken.None);
    }

    /// <summary>Connects, sends <paramref name="messages"/>, and listens until <paramref name="listen"/> is over, <paramref name="maxReceived"/>
    /// messages came or the server closed. Returns the log; a <see cref="WsDirection.Closed"/> in it is the server's.</summary>
    public static async Task<IReadOnlyList<WsMessage>> ExchangeAsync(RequestItem request, VariableContext vars, HttpOptions? options, IReadOnlyList<string> messages,
        TimeSpan listen, int maxReceived, CancellationToken ct = default)
    {
        List<WsMessage> log = [];
        var received = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new WebSocketSession(options);
        await using var sessionScope = session.ConfigureAwait(false);
        session.Message += m =>
        {
            lock (log)
            {
                if (done.Task.IsCompleted) return;
                log.Add(m);
                if (m.Direction == WsDirection.Closed || m.Direction == WsDirection.Received && ++received >= maxReceived) done.TrySetResult();
            }
        };
        await session.ConnectAsync(request, vars, ct).ConfigureAwait(false);
        try
        {
            foreach (var text in messages) await session.SendAsync(text, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or InvalidOperationException)
        {
            session.Raise(WsDirection.Closed, ex.Message); // closed while sending: what came before still counts
        }
        await Task.WhenAny(done.Task, Task.Delay(listen, ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        lock (log) done.TrySetResult(); // the answer to our own close is not part of it
        using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await session.CloseAsync(closing.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or InvalidOperationException) { }
        return log;
    }

    static ClientWebSocket Create(HttpOptions o)
    {
        var ws = new ClientWebSocket();
        if (o.Proxy.WebProxy() is { } proxy) ws.Options.Proxy = proxy;
        else if (o.Proxy.IsNone) ws.Options.Proxy = null;
        if (!o.ValidateCertificates) ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        return ws;
    }

    public async Task SendAsync(string text, CancellationToken ct = default)
    {
        await _ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        Raise(WsDirection.Sent, text);
    }

    public async Task CloseAsync(CancellationToken ct = default)
    {
        if (_ws.State == WebSocketState.Open) await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", ct).ConfigureAwait(false);
        await _receiveLoop.WaitAsync(ct).ConfigureAwait(false);
    }

    async Task ReceiveLoopAsync()
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (true)
            {
                var r = await _ws.ReceiveAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    if (_ws.State == WebSocketState.CloseReceived)
                        await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).ConfigureAwait(false);
                    Raise(WsDirection.Closed, $"{(int?)r.CloseStatus} {r.CloseStatusDescription}".Trim());
                    return;
                }
                message.Write(buffer, 0, r.Count);
                if (!r.EndOfMessage) continue;
                Raise(WsDirection.Received, r.MessageType == WebSocketMessageType.Text
                    ? Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length)
                    : $"[binary {message.Length} bytes] {Convert.ToBase64String(message.GetBuffer(), 0, (int)message.Length)}");
                message.SetLength(0);
            }
        }
        catch (WebSocketException ex) { Raise(WsDirection.Closed, ex.Message); }
    }

    void Raise(WsDirection direction, string text) => Message?.Invoke(new WsMessage(DateTimeOffset.Now, direction, text));

    public ValueTask DisposeAsync()
    {
        _ws.Dispose(); // aborts a pending receive, which ends the loop
        return ValueTask.CompletedTask;
    }
}
