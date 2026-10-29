using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace PostFree.Core.Network;

/// <summary>One echo request of <see cref="HostTools.PingAsync"/>: the reply time, or why there was none.</summary>
public sealed record PingSample(int Sequence, string? From, string Status, double? Ms, int? Ttl, int Bytes);

/// <summary>Statistics over pings: min / average / max round trip, jitter (mean difference of consecutive replies), loss.</summary>
public sealed record PingSummary(int Sent, int Received, double? MinMs, double? AvgMs, double? MaxMs, double? JitterMs)
{
    public double LossPercent => Sent == 0 ? 0 : 100.0 * (Sent - Received) / Sent;

    public static PingSummary Of(IReadOnlyCollection<PingSample> samples)
    {
        double? min = null, max = null, prev = null;
        double sum = 0, jitter = 0;
        int received = 0, pairs = 0;
        foreach (var s in samples)
        {
            if (s.Ms is not { } ms) continue;
            received++;
            sum += ms;
            min = min is null ? ms : Math.Min(min.Value, ms);
            max = max is null ? ms : Math.Max(max.Value, ms);
            if (prev is { } p) { jitter += Math.Abs(ms - p); pairs++; }
            prev = ms;
        }
        return new(samples.Count, received, min, received == 0 ? null : sum / received, max, pairs == 0 ? null : jitter / pairs);
    }
}

public enum PortState { Open, Closed, NoAnswer }

/// <summary>A TCP port of <see cref="HostTools.ScanAsync"/>: open (connected), closed (refused) or no answer (filtered or down).</summary>
public sealed record PortProbe(int Port, string? Service, PortState State, double? Ms);

/// <summary>The TLS handshake and certificate of <see cref="HostTools.TlsAsync"/>. <see cref="Problem"/> is null when the
/// certificate is valid for the host and chains to a trusted root.</summary>
public sealed record TlsReport(
    string Address, double HandshakeMs, string Protocol, string? Cipher, string? Alpn,
    string Subject, string Issuer, DateTimeOffset NotBefore, DateTimeOffset NotAfter,
    IReadOnlyList<string> Names, IReadOnlyList<string> Chain, string KeyAlgorithm, string Thumbprint, string? Problem);

/// <summary>Remote host diagnostics: ping, TCP connect / port scan, TLS certificate. Failures to reach the host come back as
/// results; an unresolvable name or bad input throws <see cref="ArgumentException"/>, a timeout <see cref="TimeoutException"/>.</summary>
public static class HostTools
{
    /// <summary>Well-known TCP services; the keys are also the "common" port set of <see cref="ParsePorts"/>.</summary>
    static readonly Dictionary<int, string> Services = new()
    {
        [20] = "FTP data", [21] = "FTP", [22] = "SSH", [23] = "Telnet", [25] = "SMTP", [53] = "DNS", [80] = "HTTP", [88] = "Kerberos",
        [110] = "POP3", [111] = "RPC", [135] = "MS RPC", [139] = "NetBIOS", [143] = "IMAP", [179] = "BGP", [389] = "LDAP", [443] = "HTTPS",
        [445] = "SMB", [465] = "SMTPS", [514] = "Syslog", [515] = "LPD", [548] = "AFP", [554] = "RTSP", [587] = "SMTP submission",
        [631] = "IPP", [636] = "LDAPS", [873] = "rsync", [993] = "IMAPS", [995] = "POP3S", [1080] = "SOCKS", [1194] = "OpenVPN",
        [1433] = "SQL Server", [1521] = "Oracle", [1723] = "PPTP", [1883] = "MQTT", [2049] = "NFS", [2375] = "Docker", [2376] = "Docker TLS",
        [3000] = "Dev server", [3128] = "Proxy", [3306] = "MySQL", [3389] = "RDP", [5000] = "UPnP / dev", [5060] = "SIP", [5432] = "PostgreSQL",
        [5672] = "AMQP", [5900] = "VNC", [5985] = "WinRM", [5986] = "WinRM TLS", [6379] = "Redis", [6443] = "Kubernetes API",
        [8000] = "HTTP alt", [8008] = "HTTP alt", [8080] = "HTTP proxy", [8081] = "HTTP alt", [8443] = "HTTPS alt", [8883] = "MQTT TLS",
        [9000] = "HTTP alt", [9090] = "Prometheus", [9092] = "Kafka", [9100] = "Printer (raw)", [9200] = "Elasticsearch",
        [11211] = "Memcached", [27017] = "MongoDB", [62078] = "Apple sync",
    };

    /// <summary>Well-known UDP services; the keys are the "common" UDP set.</summary>
    static readonly Dictionary<int, string> UdpServices = new()
    {
        [53] = "DNS", [67] = "DHCP", [69] = "TFTP", [123] = "NTP", [137] = "NetBIOS name", [161] = "SNMP", [500] = "IKE (IPsec)",
        [514] = "Syslog", [1194] = "OpenVPN", [1900] = "SSDP / UPnP", [3478] = "STUN", [4500] = "IPsec NAT-T", [5353] = "mDNS", [51820] = "WireGuard",
    };

    public static string? ServiceName(int port, bool udp = false) => (udp ? UdpServices : Services).GetValueOrDefault(port);

    /// <summary>"common" (or empty): the well-known TCP (or UDP) ports; else "22, 80, 8000-8100" (commas or spaces, ranges inclusive).</summary>
    public static IReadOnlyList<int> ParsePorts(string spec, bool udp = false)
    {
        spec = spec.Trim();
        if (spec.Length == 0 || spec.Equals("common", StringComparison.OrdinalIgnoreCase)) return [.. (udp ? UdpServices : Services).Keys.Order()];
        var set = new SortedSet<int>();
        foreach (var token in spec.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var dash = token.IndexOf('-', StringComparison.Ordinal);
            if (!(dash < 0 ? TryPort(token, out var from) && TryPort(token, out var to) : TryPort(token[..dash], out from) && TryPort(token[(dash + 1)..], out to)) || from > to)
                throw new ArgumentException($"\"{token}\" isn't a port or range (1-65535, such as 80 or 8000-8100).");
            for (var p = from; p <= to; p++) set.Add(p);
        }
        return [.. set];

        static bool TryPort(string s, out int port) => int.TryParse(s, out port) && port is >= 1 and <= 65535;
    }

    /// <summary>The host and port of "example.com", "example.com:8443", "[::1]:22" or "https://example.com/path".</summary>
    public static (string Host, int? Port) ParseTarget(string text)
    {
        text = text.Trim();
        if (text.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Host.Length > 0)
            return (uri.Host.Trim('[', ']'), uri.Port > 0 ? uri.Port : null);
        if (text.StartsWith('[') && text.IndexOf(']', StringComparison.Ordinal) is var close and > 0)
            return (text[1..close], text.Length > close + 2 && text[close + 1] == ':' && int.TryParse(text[(close + 2)..], out var p6) ? p6 : null);
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0 && colon == text.LastIndexOf(':') && int.TryParse(text[(colon + 1)..], out var p) && p is >= 1 and <= 65535)
            return (text[..colon], p);
        return (text, null);
    }

    /// <summary>The address to probe (IPv4 first): throws <see cref="ArgumentException"/> when the name doesn't resolve.</summary>
    public static async Task<IPAddress> ResolveAsync(string host, CancellationToken ct)
    {
        host = host.Trim();
        if (host.Length == 0) throw new ArgumentException("Enter a host name or address.");
        return await Traceroute.ResolveAsync(host, 3000, ct).ConfigureAwait(false) ?? throw new ArgumentException($"{host} doesn't resolve to an address.");
    }

    // ---- ping ----

    /// <summary>
    /// Pings <paramref name="host"/> <paramref name="count"/> times (0: until <paramref name="ct"/> is cancelled), one request every
    /// <paramref name="intervalMs"/>, each reported as it completes.
    /// </summary>
    public static async Task<PingSummary> PingAsync(string host, int count = 4, int intervalMs = 1000, int size = 32, bool dontFragment = false,
        int timeoutMs = 2000, IProgress<PingSample>? progress = null, CancellationToken ct = default)
    {
        var target = await ResolveAsync(host, ct).ConfigureAwait(false);
        var samples = new List<PingSample>();
        var buffer = new byte[Math.Clamp(size, 0, 65500)];
        var options = new PingOptions(128, dontFragment);
        using var ping = new Ping();
        for (var seq = 1; count <= 0 || seq <= count; seq++)
        {
            if (seq > 1) await Task.Delay(Math.Max(intervalMs, 100), ct).ConfigureAwait(false);
            var start = Stopwatch.GetTimestamp();
            PingSample sample;
            try
            {
                var r = await ping.SendPingAsync(target, TimeSpan.FromMilliseconds(timeoutMs), buffer, options, ct).ConfigureAwait(false);
                var ok = r.Status == IPStatus.Success;
                var from = r.Address is { } a && !a.Equals(IPAddress.Any) && !a.Equals(IPAddress.IPv6Any) ? a.ToString() : null;
                sample = new(seq, from, StatusText(r.Status), ok ? (r.RoundtripTime > 0 ? r.RoundtripTime : NetworkUtil.Ms(start)) : null, ok ? r.Options?.Ttl : null, buffer.Length);
            }
            catch (PingException e)
            {
                sample = new(seq, null, e.InnerException?.Message ?? e.Message, null, null, buffer.Length);
            }
            samples.Add(sample);
            progress?.Report(sample);
        }
        return PingSummary.Of(samples);
    }

    static string StatusText(IPStatus status) => status switch
    {
        IPStatus.Success => "Reply",
        IPStatus.TimedOut => "Request timed out",
        IPStatus.DestinationHostUnreachable => "Destination host unreachable",
        IPStatus.DestinationNetworkUnreachable => "Destination network unreachable",
        IPStatus.DestinationUnreachable => "Destination unreachable",
        IPStatus.TtlExpired or IPStatus.TimeExceeded => "TTL expired in transit",
        IPStatus.PacketTooBig => "Packet too big (needs fragmenting)",
        IPStatus.BadDestination => "Bad destination",
        _ => status.ToString(),
    };

    // ---- TCP ----

    /// <summary>Probes each port with a TCP connect, <paramref name="parallel"/> at a time; every result is reported as it comes.
    /// Returned in port order.</summary>
    public static async Task<IReadOnlyList<PortProbe>> ScanAsync(string host, IReadOnlyList<int> ports, int timeoutMs = 1500, int parallel = 64,
        IProgress<PortProbe>? progress = null, CancellationToken ct = default)
    {
        var target = await ResolveAsync(host, ct).ConfigureAwait(false);
        var results = new PortProbe[ports.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, ports.Count), new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(parallel, 1, 256), CancellationToken = ct },
            async (i, token) =>
            {
                var (state, ms) = await ProbeAsync(target, ports[i], timeoutMs, token).ConfigureAwait(false);
                results[i] = new PortProbe(ports[i], ServiceName(ports[i]), state, ms);
                progress?.Report(results[i]);
            }).ConfigureAwait(false);
        return results;
    }

    /// <summary>
    /// Probes UDP ports, <paramref name="parallel"/> at a time: a datagram the service answers (a DNS, NTP, SNMP, NetBIOS, SSDP, mDNS,
    /// TFTP or STUN request on its port, else an empty one). A reply is open, an ICMP "port unreachable" closed, silence no answer.
    /// </summary>
    // NOTE: most UDP services ignore a datagram they don't understand and hosts rate-limit ICMP unreachables (Linux: about one a
    // second), so "no answer" means open or filtered, and closed ports of a big scan read as no answer too. Upgrade: retries
    // with a per-host pace, and more service payloads.
    public static async Task<IReadOnlyList<PortProbe>> ScanUdpAsync(string host, IReadOnlyList<int> ports, int timeoutMs = 2000, int parallel = 16,
        IProgress<PortProbe>? progress = null, CancellationToken ct = default)
    {
        var target = await ResolveAsync(host, ct).ConfigureAwait(false);
        var results = new PortProbe[ports.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, ports.Count), new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(parallel, 1, 64), CancellationToken = ct },
            async (i, token) =>
            {
                var (state, ms) = await ProbeUdpAsync(target, ports[i], timeoutMs, token).ConfigureAwait(false);
                results[i] = new PortProbe(ports[i], ServiceName(ports[i], udp: true), state, ms);
                progress?.Report(results[i]);
            }).ConfigureAwait(false);
        return results;
    }

    static async Task<(PortState State, double? Ms)> ProbeUdpAsync(IPAddress ip, int port, int timeoutMs, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var start = Stopwatch.GetTimestamp();
        try
        {
            using var s = new Socket(ip.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(ip, port); // a connected UDP socket surfaces the ICMP "port unreachable" as a reset on the next receive
            await s.SendAsync(UdpPayload(port), SocketFlags.None, cts.Token).ConfigureAwait(false);
            var buffer = new byte[2048];
            await s.ReceiveAsync(buffer, SocketFlags.None, cts.Token).ConfigureAwait(false);
            return (PortState.Open, NetworkUtil.Ms(start));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (PortState.NoAnswer, null); }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused) { return (PortState.Closed, NetworkUtil.Ms(start)); }
        catch (SocketException) { return (PortState.NoAnswer, null); }
    }

    /// <summary>A request the service on <paramref name="port"/> answers; empty for the others.</summary>
    internal static byte[] UdpPayload(int port) => port switch
    {
        53 => DnsWire.EncodeQuery(0x5046, "", DnsWire.Ns), // ". NS": any resolver answers, an authoritative-only server refuses (a reply too)
        69 => [0, 1, (byte)'p', 0, .. "octet"u8, 0],         // TFTP read request: an error reply means a server
        123 => [0x1B, .. new byte[47]],                       // NTP v3 client request
        137 => LanNames.EncodeNetBiosQuery(0x5046),
        161 => SnmpGetSysDescr,
        1900 => LanNames.MSearch,
        3478 => [0, 1, 0, 0, 0x21, 0x12, 0xA4, 0x42, .. new byte[12]], // STUN binding request (magic cookie, zero transaction id)
        5353 => DnsWire.EncodeQuery(0, "_services._dns-sd._udp.local", DnsWire.Ptr),
        _ => [],
    };

    /// <summary>SNMP v1 GetRequest, community "public", for sysDescr.0 (1.3.6.1.2.1.1.1.0).</summary>
    static readonly byte[] SnmpGetSysDescr =
    [
        0x30, 0x26, 0x02, 0x01, 0x00, 0x04, 0x06, (byte)'p', (byte)'u', (byte)'b', (byte)'l', (byte)'i', (byte)'c',
        0xA0, 0x19, 0x02, 0x01, 0x01, 0x02, 0x01, 0x00, 0x02, 0x01, 0x00,
        0x30, 0x0E, 0x30, 0x0C, 0x06, 0x08, 0x2B, 0x06, 0x01, 0x02, 0x01, 0x01, 0x01, 0x00, 0x05, 0x00,
    ];

    // NOTE: Windows retries a refused connect for about a second before it fails, so a timeout under ~1.2 s reports closed ports
    // there as "no answer". Upgrade: set TCP_MAXRTMS on the socket.
    static async Task<(PortState State, double? Ms)> ProbeAsync(IPAddress ip, int port, int timeoutMs, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var start = Stopwatch.GetTimestamp();
        try
        {
            using var s = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await s.ConnectAsync(ip, port, cts.Token).ConfigureAwait(false);
            return (PortState.Open, NetworkUtil.Ms(start));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (PortState.NoAnswer, null); }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused) { return (PortState.Closed, NetworkUtil.Ms(start)); }
        catch (SocketException) { return (PortState.NoAnswer, null); }
    }

    /// <summary>Why a connect failed, in words.</summary>
    internal static string Describe(SocketException e, string host, int port) => e.SocketErrorCode switch
    {
        SocketError.ConnectionRefused => $"{host} refused port {port}: the host is up but nothing listens there (or a firewall rejects it).",
        SocketError.HostUnreachable or SocketError.NetworkUnreachable => $"There is no route to {host}: check the address, the gateway and any VPN.",
        SocketError.TimedOut => $"{host} didn't answer on port {port}: a firewall drops it, or the host is down.",
        _ => e.Message,
    };

    // ---- TLS ----

    /// <summary>Connects, runs a TLS handshake (SNI <paramref name="host"/>, ALPN h2 / http/1.1, no revocation check) and reads the
    /// server certificate. The certificate is accepted whatever its errors so they can be reported.</summary>
    public static async Task<TlsReport> TlsAsync(string host, int port = 443, int timeoutMs = 5000, CancellationToken ct = default)
    {
        var target = await ResolveAsync(host, ct).ConfigureAwait(false);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        SslPolicyErrors errors = SslPolicyErrors.None;
        List<string> chain = [], chainStatus = [];
        try
        {
            try { await socket.ConnectAsync(target, port, cts.Token).ConfigureAwait(false); }
            catch (SocketException e) { throw new IOException(Describe(e, host, port), e); }
            using var ssl = new SslStream(new NetworkStream(socket, ownsSocket: true), false, (_, _, c, e) =>
            {
                errors = e;
                if (c is not null)
                {
                    chain = [.. c.ChainElements.Select(x => x.Certificate.GetNameInfo(X509NameType.SimpleName, false))];
                    chainStatus = [.. c.ChainStatus.Select(s => s.StatusInformation.Trim()).Where(s => s.Length > 0).Distinct()];
                }
                return true;
            });
            var start = Stopwatch.GetTimestamp();
            try
            {
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    ApplicationProtocols = [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11],
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                }, cts.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is AuthenticationException or IOException)
            {
                throw new IOException($"The TLS handshake with {host}:{port} failed: {e.InnerException?.Message ?? e.Message}", e);
            }
            var handshake = NetworkUtil.Ms(start);
            if (ssl.RemoteCertificate is not X509Certificate2 cert) throw new IOException($"{host}:{port} sent no certificate.");

            var names = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>()
                .SelectMany(x => x.EnumerateDnsNames().Concat(x.EnumerateIPAddresses().Select(a => a.ToString())))
                .ToList();
            string? cipher = null;
            try { cipher = ssl.NegotiatedCipherSuite.ToString(); } catch (NotSupportedException) { }
            var problems = new List<string>();
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)) problems.Add($"The certificate isn't issued for {host}.");
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
                problems.Add(chainStatus.Count > 0 ? string.Join(" ", chainStatus) : "The certificate doesn't chain to a trusted root.");
            if (cert.NotAfter < DateTime.Now) problems.Add($"It expired on {cert.NotAfter:yyyy-MM-dd}.");
            return new TlsReport(
                target.ToString(), handshake, ProtocolName(ssl.SslProtocol), cipher,
                ssl.NegotiatedApplicationProtocol == default ? null : ssl.NegotiatedApplicationProtocol.ToString(),
                cert.Subject, cert.Issuer, cert.NotBefore, cert.NotAfter, names, chain,
                cert.PublicKey.Oid.FriendlyName ?? cert.PublicKey.Oid.Value ?? "", cert.Thumbprint,
                problems.Count == 0 ? null : string.Join(" ", problems.Distinct()));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{host}:{port} didn't complete a TLS handshake within {timeoutMs / 1000.0:0.#} s.");
        }
        finally { socket.Dispose(); }
    }

    static string ProtocolName(SslProtocols p) => p switch
    {
        SslProtocols.Tls13 => "TLS 1.3",
        SslProtocols.Tls12 => "TLS 1.2",
#pragma warning disable SYSLIB0039 // reported, not used
        SslProtocols.Tls11 => "TLS 1.1",
        SslProtocols.Tls => "TLS 1.0",
#pragma warning restore SYSLIB0039
        _ => p.ToString(),
    };
}

/// <summary>
/// An open TCP connection to type to, as with telnet: what the server sends is reported as text as it arrives, telnet option
/// requests are refused so a telnet server falls back to plain text. Ends when the server closes or on <see cref="DisposeAsync"/>.
/// </summary>
public sealed class TcpConsole : IAsyncDisposable
{
    const byte Iac = 255, Will = 251, Wont = 252, Do = 253, Dont = 254, Sb = 250, Se = 240;

    readonly Socket _socket;
    readonly CancellationTokenSource _cts = new();
    readonly Decoder _decoder = Encoding.UTF8.GetDecoder();

    TcpConsole(Socket socket, double connectMs)
    {
        _socket = socket;
        ConnectMs = connectMs;
        Remote = socket.RemoteEndPoint?.ToString() ?? "";
        Local = socket.LocalEndPoint?.ToString() ?? "";
    }

    public double ConnectMs { get; }
    public string Remote { get; }
    public string Local { get; }

    /// <summary>Completes when the connection ends; its result says why ("closed by the server").</summary>
    public Task<string> Completion { get; private set; } = Task.FromResult("");

    /// <summary>Connects within <paramref name="timeoutMs"/>; a refusal or timeout throws <see cref="IOException"/> / <see cref="TimeoutException"/>.</summary>
    public static async Task<TcpConsole> ConnectAsync(string host, int port, IProgress<string> received, int timeoutMs = 5000, CancellationToken ct = default)
    {
        var target = await HostTools.ResolveAsync(host, ct).ConfigureAwait(false);
        var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var start = Stopwatch.GetTimestamp();
        try { await socket.ConnectAsync(target, port, cts.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            socket.Dispose();
            if (e is SocketException se) throw new IOException(HostTools.Describe(se, host, port), se);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"{host} didn't answer on port {port} within {timeoutMs / 1000.0:0.#} s: a firewall drops it, or the host is down.");
        }
        var console = new TcpConsole(socket, NetworkUtil.Ms(start));
        console.Completion = console.ReadAsync(received);
        return console;
    }

    /// <summary>Sends <paramref name="text"/> as UTF-8.</summary>
    public async Task SendAsync(string text, CancellationToken ct = default) =>
        await _socket.SendAsync(Encoding.UTF8.GetBytes(text), SocketFlags.None, ct).ConfigureAwait(false);

    async Task<string> ReadAsync(IProgress<string> received)
    {
        var buffer = new byte[8192];
        var data = new byte[buffer.Length];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        try
        {
            while (true)
            {
                var n = await _socket.ReceiveAsync(buffer, SocketFlags.None, _cts.Token).ConfigureAwait(false);
                if (n == 0) return "The server closed the connection.";
                var (length, reply) = StripTelnet(buffer.AsSpan(0, n), data);
                if (reply.Count > 0) await _socket.SendAsync(reply.ToArray(), SocketFlags.None, _cts.Token).ConfigureAwait(false);
                var count = _decoder.GetChars(data, 0, length, chars, 0);
                if (count > 0) received.Report(new string(chars, 0, count));
            }
        }
        catch (OperationCanceledException) { return "Disconnected."; }
        catch (SocketException e) { return $"The connection ended: {e.Message}"; }
        catch (ObjectDisposedException) { return "Disconnected."; }
    }

    /// <summary>Copies <paramref name="input"/> to <paramref name="output"/> without telnet commands (IAC ...), and the refusals to
    /// send back: WONT for each DO, DONT for each WILL.</summary>
    // NOTE: a command split across two reads passes through as data. Upgrade: keep the parser state between reads.
    internal static (int Length, List<byte> Reply) StripTelnet(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var reply = new List<byte>();
        var n = 0;
        for (var i = 0; i < input.Length; i++)
        {
            if (input[i] != Iac || i + 1 >= input.Length) { output[n++] = input[i]; continue; }
            var cmd = input[++i];
            if (cmd == Iac) output[n++] = Iac; // escaped 255
            else if (cmd is Will or Wont or Do or Dont && i + 1 < input.Length)
            {
                var option = input[++i];
                if (cmd == Do) reply.AddRange([Iac, Wont, option]);
                else if (cmd == Will) reply.AddRange([Iac, Dont, option]);
            }
            else if (cmd == Sb)
            {
                while (i + 1 < input.Length && !(input[i] == Iac && input[i + 1] == Se)) i++;
                i++; // past SE
            }
        }
        return (n, reply);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try { _socket.Shutdown(SocketShutdown.Both); } catch (SocketException) { }
        _socket.Dispose();
        await Completion.ConfigureAwait(false);
        _cts.Dispose();
    }
}
