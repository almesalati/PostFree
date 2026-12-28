using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;

namespace PostFree.Core.Vnc;

/// <summary>
/// Where a VNC session connects: a WebSocket (<c>wss://</c>, as Proxmox's <c>vncwebsocket</c> or websockify serve it) when
/// <see cref="WebSocketUri"/> is set, otherwise a plain TCP <see cref="Host"/> and <see cref="Port"/>; plus the VNC password.
/// <see cref="Headers"/> (a cookie, a token) apply to the WebSocket; <see cref="ValidateCertificate"/> to a <c>wss://</c> WebSocket and to
/// VeNCrypt's TLS.
/// </summary>
public sealed record VncTarget
{
    public const int DefaultPort = 5900;

    public Uri? WebSocketUri { get; init; }
    public string Host { get; init; } = "";
    public int Port { get; init; } = DefaultPort;
    public string? Password { get; init; }
    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; init; } = [];

    /// <summary>Asked when the server's certificate fails the system's checks (self-signed, wrong name): true accepts it.</summary>
    public Func<X509Certificate2?, bool>? ValidateCertificate { get; init; }

    public static VncTarget Tcp(string host, int port = DefaultPort, string? password = null) => new() { Host = host, Port = port, Password = password };

    public static VncTarget WebSocket(Uri uri, string? password = null, IReadOnlyList<KeyValuePair<string, string>>? headers = null,
        Func<X509Certificate2?, bool>? validateCertificate = null) =>
        new() { WebSocketUri = uri, Password = password, Headers = headers ?? [], ValidateCertificate = validateCertificate };

    /// <summary>
    /// A typed address: <c>ws://</c> or <c>wss://</c> URL; <c>host</c>, <c>host:display</c> (below 100: port 5900 + display),
    /// <c>host:port</c>, <c>host::port</c>, <c>[v6]:port</c>. Null when it isn't one.
    /// </summary>
    public static VncTarget? Parse(string address, string? password = null)
    {
        address = address.Trim();
        if (address.Length == 0) return null;
        if (address.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) || address.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(address, UriKind.Absolute, out var uri) ? WebSocket(uri, password) : null;
        string host;
        var port = "";
        if (address.StartsWith('['))
        {
            var close = address.IndexOf(']', StringComparison.Ordinal);
            if (close < 0) return null;
            host = address[1..close];
            if (address[(close + 1)..] is [':', .. var p]) port = p;
        }
        else if (address.IndexOf("::", StringComparison.Ordinal) is var dc and > 0 && address.IndexOf(':', StringComparison.Ordinal) == dc && address.LastIndexOf(':') == dc + 1)
            (host, port) = (address[..dc], ":" + address[(dc + 2)..]); // host::port
        else if (address.Count(c => c == ':') == 1)
            (host, port) = (address[..address.IndexOf(':', StringComparison.Ordinal)], address[(address.IndexOf(':', StringComparison.Ordinal) + 1)..]);
        else host = address; // a name, IPv4 or a bare IPv6 address
        if (host.Length == 0) return null;
        if (port.Length == 0) return Tcp(host, DefaultPort, password);
        var raw = port.StartsWith(':');
        if (!int.TryParse(raw ? port[1..] : port, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n is < 0 or > 65535) return null;
        return Tcp(host, !raw && n < 100 ? DefaultPort + n : n, password);
    }

    /// <summary>The address without the password, a ticket or query string.</summary>
    public override string ToString() => WebSocketUri is { } u ? u.GetLeftPart(UriPartial.Path) : Host.Contains(':', StringComparison.Ordinal) ? $"[{Host}]:{Port}" : $"{Host}:{Port}";

    /// <summary>
    /// A connection that dies silently (a cable, a VPN, a machine that lost power) ends after about 30 seconds: an idle screen sends
    /// nothing, so only the system's own probes tell. They are TCP's: every peer answers those, unlike a WebSocket ping.
    /// </summary>
    static void KeepAlive(Socket socket)
    {
        socket.NoDelay = true;
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
    }

    /// <summary>Opens the byte stream the RFB protocol runs over.</summary>
    internal async Task<Stream> OpenAsync(CancellationToken ct)
    {
        if (WebSocketUri is null)
        {
            var tcp = new TcpClient();
            try
            {
                KeepAlive(tcp.Client);
                await tcp.ConnectAsync(Host, Port, ct).ConfigureAwait(false);
                return tcp.GetStream(); // owns the socket: disposing the stream closes it
            }
            catch
            {
                tcp.Dispose();
                throw;
            }
        }
        var ws = new ClientWebSocket();
        try
        {
            ws.Options.AddSubProtocol("binary");
            foreach (var (name, value) in Headers) ws.Options.SetRequestHeader(name, value);
            using var handler = new SocketsHttpHandler
            {
                ConnectCallback = async (to, token) =>
                {
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        KeepAlive(socket);
                        await socket.ConnectAsync(to.DnsEndPoint, token).ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                },
            };
            if (ValidateCertificate is { } validate)
                handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                    errors == SslPolicyErrors.None || validate(cert as X509Certificate2 ?? (cert is null ? null : X509CertificateLoader.LoadCertificate(cert.GetRawCertData())));
            using var invoker = new HttpMessageInvoker(handler);
            await ws.ConnectAsync(WebSocketUri, invoker, ct).ConfigureAwait(false); // the connection is the socket's from here on
            return WebSocketStream.Create(ws, WebSocketMessageType.Binary, ownsWebSocket: true);
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }
}
