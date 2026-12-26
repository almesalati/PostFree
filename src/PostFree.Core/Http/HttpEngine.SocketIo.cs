using System.Net.WebSockets;
using PostFree.Core.Model;

namespace PostFree.Core.Http;

/// <summary>Opening Socket.IO transports (driven by <see cref="SocketIoSession"/>).</summary>
public sealed partial class HttpEngine
{
    /// <summary>
    /// Opens the Engine.IO WebSocket of <paramref name="request"/>: its URL (http/https/ws/wss) at the handshake path, with its
    /// query, headers and auth resolved as an HTTP send. The upgrade goes through this engine's client, so it uses the cookie
    /// jar (and stores the cookies the server sets), the proxy and the certificate settings. The request timeout covers the connect.
    /// </summary>
    // NOTE: Digest/NTLM are not offered to the handshake (the shared client has no credentials); use a header or query auth.
    internal async Task<ClientWebSocket> OpenSocketIoAsync(RequestItem request, VariableContext vars, int engineIo, CancellationToken ct)
    {
        var options = Options.With(request.Settings);
        var auth = request.EffectiveAuth();
        var uri = SocketIoUri(WithQueryAuth(vars.Resolve(request.Url), auth, vars), vars.Resolve(request.SocketIo?.Path ?? ""), engineIo);
        var ws = new ClientWebSocket();
        HashSet<string> set = new(StringComparer.OrdinalIgnoreCase);
        foreach (var h in request.Headers.Where(h => h.Enabled && !string.IsNullOrWhiteSpace(h.Key)))
        {
            var key = vars.Resolve(h.Key);
            ws.Options.SetRequestHeader(key, vars.Resolve(h.Value));
            set.Add(key);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var token = auth.Type == AuthType.OAuth2
                ? vars.AccessToken(request) is { Length: > 0 } t ? t : (await GetOAuth2TokenAsync(auth, vars, options, timeout, cached: true, ct).ConfigureAwait(false)).Token
                : null;
            if (AuthHeader(auth, vars, token) is var (name, val) && !set.Contains(name)) ws.Options.SetRequestHeader(name, val);
            if (!set.Contains("User-Agent")) ws.Options.SetRequestHeader("User-Agent", options.UserAgentOrDefault);
            if (options.TimeoutMs > 0) timeout.CancelAfter(options.TimeoutMs);
            await ws.ConnectAsync(uri, Client(options), timeout.Token).ConfigureAwait(false);
            return ws;
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            ws.Dispose();
            throw new HttpRequestException($"Connect timed out after {options.TimeoutMs / 1000.0:0.###} s.", new TimeoutException(ex.Message, ex));
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The Engine.IO WebSocket endpoint of a Socket.IO URL: ws(s) scheme, <paramref name="path"/> (default <c>/socket.io</c>) with
    /// the trailing slash the official client adds, the URL's query plus <c>EIO</c> and <c>transport=websocket</c>. The URL's own
    /// path is the namespace (see <see cref="SocketIoSession.NamespaceOf"/>), not part of the endpoint.
    /// </summary>
    internal static Uri SocketIoUri(string url, string path, int engineIo)
    {
        if (!url.Contains("://", StringComparison.Ordinal)) url = "http://" + url;
        var b = new UriBuilder(url);
        var secure = b.Scheme is "https" or "wss";
        var defaultPort = b.Uri.IsDefaultPort;
        b.Scheme = secure ? "wss" : "ws";
        if (defaultPort) b.Port = -1;
        b.Path = "/" + (path.Trim().Trim('/') is { Length: > 0 } p ? p : "socket.io") + "/";
        var query = b.Query.TrimStart('?');
        b.Query = (query.Length > 0 ? query + "&" : "") + $"EIO={engineIo}&transport=websocket";
        return b.Uri;
    }
}
