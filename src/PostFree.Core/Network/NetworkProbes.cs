using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PostFree.Core.Network;

/// <summary>The individual checks shared by <see cref="ConnectivityCheck"/> and <see cref="Troubleshooter"/>. Each one is
/// bounded by its timeout, honours the token and reports failures as a result, never as an exception.</summary>
internal static class NetworkProbes
{
    public static readonly IPAddress[] PublicAnycast = [IPAddress.Parse("1.1.1.1"), IPAddress.Parse("8.8.8.8")];
    static readonly IPAddress[] PublicAnycastV6 = [IPAddress.Parse("2606:4700:4700::1111"), IPAddress.Parse("2001:4860:4860::8888")];
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static CheckResult Result(string id, string title, CheckStatus status, string detail, string? advice, long start) =>
        new(id, title, status, detail, status is CheckStatus.Pass or CheckStatus.Skipped ? null : advice, Stopwatch.GetElapsedTime(start));

    /// <summary>The adapter that carries the default route (or the first up adapter with a usable address).</summary>
    public static AdapterInfo? Primary(NetworkSnapshot s) =>
        s.Adapters.FirstOrDefault(a => a.IsUp && a.IsDefaultRoute)
        ?? s.Adapters.FirstOrDefault(a => a.IsUp && a.Kind != AdapterKind.Loopback && a.Addresses.Any(x => !x.IsIPv6 && NetworkUtil.IsUsable(x)));

    /// <summary>The physical (non-VPN) adapter the traffic leaves through, for "Online through Wi-Fi "Home"".</summary>
    public static AdapterInfo? Physical(NetworkSnapshot s) =>
        s.Adapters.FirstOrDefault(a => a.IsUp && !a.IsVpn && a.Kind is (AdapterKind.Ethernet or AdapterKind.Wifi or AdapterKind.Cellular) && a.Gateways.Count > 0)
        ?? s.Adapters.FirstOrDefault(a => a.IsUp && !a.IsVpn && a.Kind != AdapterKind.Loopback && a.Gateways.Count > 0)
        ?? Primary(s);

    public static string Label(AdapterInfo a) => a.Kind switch
    {
        AdapterKind.Wifi when a.WifiSsid is not null => $"Wi-Fi \"{a.WifiSsid}\"",
        AdapterKind.Wifi => "Wi-Fi",
        AdapterKind.Ethernet => "Ethernet",
        AdapterKind.Cellular => "mobile data",
        _ => a.Name,
    };

    /// <summary>VPN adapters that are up with a routable address (macOS keeps idle utun interfaces with link-local only).</summary>
    public static List<AdapterInfo> ActiveVpns(NetworkSnapshot s) =>
        [.. s.Adapters.Where(a => a.IsUp && a.IsVpn && a.Addresses.Any(NetworkUtil.IsUsable))];

    static bool Physicalish(AdapterInfo a) => a.Kind is not (AdapterKind.Loopback or AdapterKind.Virtual or AdapterKind.Bridge);

    // ---- link and address ----

    public static CheckResult Link(NetworkSnapshot s)
    {
        var start = Stopwatch.GetTimestamp();
        var up = s.Adapters.Where(a => a.IsUp && Physicalish(a)).ToList();
        if (up.Count == 0)
            return Result("link", "Network connection", CheckStatus.Fail, "No network adapter is connected: the cable is unplugged or Wi-Fi is off or not joined.",
                "Plug in the network cable, or turn on Wi-Fi and join a network.", start);
        var a = Primary(s) ?? up[0];
        var speed = a.SpeedBitsPerSecond > 0 ? $" at {FormatSpeed(a.SpeedBitsPerSecond)}" : "";
        var signal = a.WifiSignalPercent is { } p ? $", signal {p}%" : "";
        return Result("link", "Network connection", CheckStatus.Pass, $"{Label(a)} ({a.Name}) is connected{speed}{signal}.", null, start);
    }

    public static CheckResult Address(NetworkSnapshot s)
    {
        var start = Stopwatch.GetTimestamp();
        const string title = "IP address";
        var up = s.Adapters.Where(a => a.IsUp && Physicalish(a)).ToList();
        var usable = up.FirstOrDefault(a => a.Addresses.Any(x => !x.IsIPv6 && NetworkUtil.IsUsable(x)))
            ?? up.FirstOrDefault(a => a.Addresses.Any(x => x.IsIPv6 && x.Scope == "Global"));
        if (usable is null)
        {
            var apipa = up.FirstOrDefault(a => a.Addresses.Any(x => x.Scope == "Apipa"));
            if (apipa is not null)
                return Result("address", title, CheckStatus.Fail,
                    $"{apipa.Name} has a self-assigned address ({apipa.Addresses.First(x => x.Scope == "Apipa").Address}): the router's DHCP server didn't answer.",
                    "Renew the address (reconnect the adapter) or restart the router.", start);
            return Result("address", title, CheckStatus.Fail, "The adapter is connected but has no IP address.",
                "Reconnect the adapter or restart the router so it hands out an address.", start);
        }
        if (DuplicateAddress() is { } dup)
            return Result("address-duplicate", title, CheckStatus.Fail, $"Another device on the network is using the same IP address ({dup}).",
                "Renew the address; if it was set by hand, pick a free one or switch to automatic (DHCP).", start);
        var addr = (usable.Addresses.FirstOrDefault(x => !x.IsIPv6 && NetworkUtil.IsUsable(x)) ?? usable.Addresses.First(x => x.Scope == "Global"));
        var how = addr.IsDhcp ? " from DHCP" : "";
        return Result("address", title, CheckStatus.Pass, $"{usable.Name} has {addr.Address}/{addr.PrefixLength}{how}.", null, start);
    }

    static string? DuplicateAddress() => OperatingSystem.IsWindows() ? WindowsDuplicateAddress() : null;

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static string? WindowsDuplicateAddress()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .FirstOrDefault(u => u.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Duplicate)?.Address.ToString();
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException) { return null; }
    }

    // ---- gateway ----

    public static async Task<CheckResult> GatewayAsync(NetworkSnapshot s, int timeoutMs, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        const string title = "Router (default gateway)";
        if (s.DefaultGateway is null || !IPAddress.TryParse(s.DefaultGateway, out var gw))
            return Result("gateway", title, CheckStatus.Fail, "No default gateway is set, so nothing outside this network can be reached.",
                "Reconnect to the network or renew the address; a static setup needs a gateway (usually the router's address).", start);
        for (var i = 0; i < 3; i++)
        {
            var rtt = await PingAsync(gw, Math.Min(timeoutMs, 1000), ct).ConfigureAwait(false);
            if (rtt is not null)
                return Result("gateway", title, CheckStatus.Pass, $"The router {gw} answers in {Ms(rtt.Value)}.", null, start);
        }
        return Result("gateway", title, CheckStatus.Warn, $"The router {gw} doesn't answer ping. Many routers ignore ping, so this alone isn't a fault.",
            "If nothing else works either, restart the router and check the cable or Wi-Fi.", start);
    }

    // ---- DNS ----

    public static async Task<CheckResult> DnsServerAsync(IPAddress server, string name, int timeoutMs, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        var (reply, ms, error) = await DnsWire.QueryAsync(server, name, DnsWire.A, Math.Min(timeoutMs, 2000), ct).ConfigureAwait(false);
        var title = $"DNS server {server}";
        if (reply is not null && reply.Rcode == 0)
            return Result($"dns-server:{server}", title, CheckStatus.Pass, $"{server} answers in {Ms(ms)}.", null, start);
        if (reply is not null && reply.Rcode == 3)
            return Result($"dns-server:{server}", title, CheckStatus.Warn, $"{server} answers but says {name} doesn't exist.",
                "The server may be filtering names; try another DNS server.", start);
        return Result($"dns-server:{server}", title, CheckStatus.Fail, $"{server} doesn't work: {error}.", "Use another DNS server, such as 1.1.1.1 or 8.8.8.8.", start);
    }

    /// <summary>Asks several servers at once; Pass when any answers. Used for the configured servers and for public resolvers.</summary>
    public static async Task<CheckResult> DnsGroupAsync(string id, string title, IReadOnlyList<IPAddress> servers, string name, int timeoutMs, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        if (servers.Count == 0)
            return Result(id, title, CheckStatus.Fail, "No DNS server is configured.", "Renew the address or set DNS servers by hand.", start);
        var results = await Task.WhenAll(servers.Select(s => DnsWire.QueryAsync(s, name, DnsWire.A, Math.Min(timeoutMs, 2000), ct))).ConfigureAwait(false);
        var list = string.Join(", ", servers);
        var best = results.Select((r, i) => (r, i)).Where(x => x.r.Reply is { Rcode: 0 }).OrderBy(x => x.r.Milliseconds).FirstOrDefault();
        if (best.r.Reply is not null)
            return Result(id, title, CheckStatus.Pass, $"{servers[best.i]} resolves {name} in {Ms(best.r.Milliseconds)}.", null, start);
        var errors = string.Join("; ", results.Select((r, i) => $"{servers[i]}: {r.Error}"));
        return Result(id, title, CheckStatus.Fail, $"None of {list} could resolve {name} ({errors}).", "Change DNS servers or flush the DNS cache.", start);
    }

    /// <summary>Name resolution through the OS resolver; also hands back the addresses for the ping tests.</summary>
    public static async Task<(CheckResult Result, IPAddress[] Addresses)> ResolveAsync(string host, int timeoutMs, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        const string title = "Name resolution";
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, ct).WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
            if (addresses.Length == 0)
                return (Result("dns-resolve", title, CheckStatus.Fail, $"{host} resolved to no address.", "Flush the DNS cache or change DNS servers.", start), []);
            return (Result("dns-resolve", title, CheckStatus.Pass, $"{host} resolves to {addresses[0]} in {Ms(NetworkUtil.Ms(start))}.", null, start), addresses);
        }
        catch (TimeoutException)
        {
            return (Result("dns-resolve", title, CheckStatus.Fail, $"Looking up {host} timed out.", "Flush the DNS cache or change DNS servers.", start), []);
        }
        catch (SocketException e)
        {
            return (Result("dns-resolve", title, CheckStatus.Fail, $"Looking up {host} failed: {e.Message}", "Flush the DNS cache or change DNS servers.", start), []);
        }
    }

    // ---- internet ----

    public static async Task<CheckResult> TcpAsync(int timeoutMs, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        const string title = "Internet (TCP 443)";
        var results = await Task.WhenAll(PublicAnycast.Select(ip => ConnectAsync(ip, 443, timeoutMs, ct))).ConfigureAwait(false);
        var ok = PublicAnycast.Zip(results).Where(x => x.Second is not null).ToList();
        if (ok.Count > 0)
            return Result("tcp", title, CheckStatus.Pass, $"Connected to {string.Join(" and ", ok.Select(x => $"{x.First} in {Ms(x.Second!.Value)}"))}.", null, start);
        return Result("tcp", title, CheckStatus.Fail, "Couldn't open a connection to 1.1.1.1 or 8.8.8.8 on port 443: nothing beyond the local network is reachable.",
            "Restart the router or modem; if it persists, check with your internet provider.", start);
    }

    /// <summary>HTTP reachability and captive-portal detection with two well-known probe URLs.</summary>
    public static async Task<(CheckResult Result, bool Captive)> HttpAsync(int timeoutMs, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        const string title = "Web access";
        using var http = NewHttp(timeoutMs, redirects: false);
        var google = ProbeAsync(http, "http://connectivitycheck.gstatic.com/generate_204", r => r.StatusCode == HttpStatusCode.NoContent, ct);
        var microsoft = ProbeAsync(http, "http://www.msftconnecttest.com/connecttest.txt",
            r => r.StatusCode == HttpStatusCode.OK && r.Body.StartsWith("Microsoft Connect Test", StringComparison.Ordinal), ct);
        var results = await Task.WhenAll(google, microsoft).ConfigureAwait(false);
        if (results.Any(r => r == true))
            return (Result("http", title, CheckStatus.Pass, "Web requests reach the internet without interception.", null, start), false);
        if (results.Any(r => r == false))
            return (Result("captive", title, CheckStatus.Fail, "A captive portal (a sign-in page) intercepts web requests: this network wants you to log in or accept terms first.",
                "Open a browser and go to http://neverssl.com to bring up the sign-in page.", start), true);
        return (Result("http", title, CheckStatus.Fail, "Web requests to the internet fail although the network is up.",
            "Check proxy and firewall or security software settings.", start), false);
    }

    sealed record Probe(HttpStatusCode StatusCode, string Body);

    /// <summary>True: the expected answer; false: an answer, but not the expected one (intercepted); null: no answer.</summary>
    static async Task<bool?> ProbeAsync(HttpClient http, string url, Func<Probe, bool> expected, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var body = (int)response.StatusCode == 200 ? await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : "";
            return expected(new Probe(response.StatusCode, body));
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    public static async Task<(CheckResult Result, string? V4, string? V6)> PublicIpAsync(int timeoutMs, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        const string title = "Public IP address";
        using var http = NewHttp(timeoutMs, redirects: true);
        var texts = await Task.WhenAll(GetTextAsync(http, "https://api.ipify.org", ct), GetTextAsync(http, "https://api64.ipify.org", ct)).ConfigureAwait(false);
        var v4 = IPAddress.TryParse(texts[0], out var a) && a.AddressFamily == AddressFamily.InterNetwork ? a.ToString() : null;
        var v6 = IPAddress.TryParse(texts[1], out var b) && b.AddressFamily == AddressFamily.InterNetworkV6 ? b.ToString() : null;
        if (v4 is null && v6 is null)
            return (Result("public-ip", title, CheckStatus.Warn, "Couldn't learn the public address (api.ipify.org didn't answer).", "This is informational; it may be blocked here.", start), null, null);
        var detail = string.Join(", ", new[] { v4 is null ? null : $"IPv4 {v4}", v6 is null ? null : $"IPv6 {v6}" }.Where(x => x is not null));
        return (Result("public-ip", title, CheckStatus.Pass, $"The internet sees you as {detail}.", null, start), v4, v6);
    }

    static async Task<string?> GetTextAsync(HttpClient http, string url, CancellationToken ct)
    {
        try { return (await http.GetStringAsync(url, ct).ConfigureAwait(false)).Trim(); }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { return null; }
    }

    public static async Task<CheckResult> Ipv6Async(NetworkSnapshot s, bool allowExternal, int timeoutMs, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        const string title = "IPv6";
        var global = s.Adapters.Where(a => a.IsUp && !a.IsVpn).SelectMany(a => a.Addresses).FirstOrDefault(x => x.IsIPv6 && x.Scope == "Global");
        if (global is null)
            return Result("ipv6", title, CheckStatus.Skipped, "This network has no IPv6 address; IPv4 alone works fine.", null, start);
        if (!allowExternal)
            return Result("ipv6", title, CheckStatus.Skipped, $"IPv6 address {global.Address} is set; reaching the internet over it wasn't tested (external checks are off).", null, start);
        var results = await Task.WhenAll(PublicAnycastV6.Select(ip => ConnectAsync(ip, 443, timeoutMs, ct))).ConfigureAwait(false);
        var best = results.Where(r => r is not null).Min();
        return best is not null
            ? Result("ipv6", title, CheckStatus.Pass, $"IPv6 works ({global.Address}); Cloudflare answers in {Ms(best.Value)}.", null, start)
            : Result("ipv6", title, CheckStatus.Warn, $"IPv6 is configured ({global.Address}) but doesn't reach the internet, so apps may stall before falling back to IPv4.",
                "Restart the router; if it persists, turn off IPv6 on this adapter or ask your provider.", start);
    }

    // ---- latency and MTU ----

    public sealed record LatencyStats(double? LatencyMs, double? JitterMs, double LossPercent);

    public static async Task<(CheckResult Result, LatencyStats Stats)> LatencyAsync(IPAddress? target, string targetName, int count, int timeoutMs, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        const string title = "Latency and packet loss";
        if (target is null)
            return (Result("latency", title, CheckStatus.Skipped, $"{targetName} couldn't be resolved, so there was nothing to ping.", null, start), new LatencyStats(null, null, 0));
        count = Math.Clamp(count, 1, 100);
        var rtts = new List<double>(count);
        for (var i = 0; i < count; i++)
        {
            if (i > 0) await Task.Delay(100, ct).ConfigureAwait(false);
            if (await PingAsync(target, Math.Min(timeoutMs, 1000), ct).ConfigureAwait(false) is { } rtt) rtts.Add(rtt);
        }
        var loss = 100.0 * (count - rtts.Count) / count;
        if (rtts.Count == 0)
            return (Result("latency", title, CheckStatus.Fail, $"{targetName} didn't answer any of {count} pings.", "Ping may be blocked here; if browsing also fails, restart the router.", start),
                new LatencyStats(null, null, 100));
        var mean = rtts.Average();
        double? jitter = rtts.Count > 1 ? rtts.Zip(rtts.Skip(1), (x, y) => Math.Abs(y - x)).Average() : null;
        var stats = new LatencyStats(mean, jitter, loss);
        var detail = $"{targetName}: {Ms(mean)} average, {(jitter is null ? "no" : Ms(jitter.Value))} jitter, {loss.ToString("0.#", Inv)}% loss over {count} pings.";
        var status = loss > 0 || mean > 150 || jitter > 30 ? CheckStatus.Warn : CheckStatus.Pass;
        return (Result("latency", title, status, detail,
            "Move closer to the router or use a cable, pause big downloads or streams, and restart the router if it stays slow.", start), stats);
    }

    public static async Task<CheckResult> MtuAsync(IPAddress? target, string targetName, bool vpnActive, int timeoutMs, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        const string title = "Path MTU";
        const int header = 28; // IPv4 20 + ICMP 8
        if (target is null || target.AddressFamily != AddressFamily.InterNetwork || await DfPingAsync(target, 32, timeoutMs, ct).ConfigureAwait(false) != true)
            return Result("mtu", title, CheckStatus.Skipped, $"{targetName} doesn't answer ping over IPv4, so the path MTU couldn't be probed.", null, start);
        int lo = 32, hi = 1472;
        if (await DfPingAsync(target, hi, timeoutMs, ct).ConfigureAwait(false) == true) lo = hi;
        else
        {
            hi--;
            while (lo < hi) // largest payload that passes without fragmenting
            {
                var mid = (lo + hi + 1) / 2;
                if (await DfPingAsync(target, mid, timeoutMs, ct).ConfigureAwait(false) == true) lo = mid; else hi = mid - 1;
            }
        }
        var mtu = lo + header;
        if (mtu >= 1500)
            return Result("mtu", title, CheckStatus.Pass, "Full-size 1500-byte packets pass without fragmenting.", null, start);
        var low = mtu < 1280 || (mtu < 1400 && !vpnActive);
        return Result("mtu", title, low ? CheckStatus.Warn : CheckStatus.Pass,
            $"The path MTU is {mtu} bytes, below the usual 1500{(vpnActive ? " (normal with a VPN)" : " (common with PPPoE or tunnels)")}.",
            $"If large downloads or some sites stall, set the adapter MTU to {mtu}.", start);
    }

    /// <summary>True: answered; false: too big to pass unfragmented; null: no answer.</summary>
    static async Task<bool?> DfPingAsync(IPAddress target, int payload, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(target, TimeSpan.FromMilliseconds(Math.Min(timeoutMs, 1000)), new byte[payload], new PingOptions(64, dontFragment: true), ct).ConfigureAwait(false);
            return reply.Status switch { IPStatus.Success => true, IPStatus.PacketTooBig => false, _ => null };
        }
        catch (PingException) { return null; }
    }

    // ---- proxy and VPN ----

    public static CheckResult Proxy(NetworkSnapshot s, bool webFailed)
    {
        var start = Stopwatch.GetTimestamp();
        const string title = "Proxy";
        if (s.ProxySummary is null)
            return Result("proxy", title, CheckStatus.Pass, "No proxy is configured; connections go direct.", null, start);
        return webFailed
            ? Result("proxy", title, CheckStatus.Fail, $"A proxy is configured ({s.ProxySummary}) and web requests fail: the proxy may be down or wrong.",
                "Check the proxy settings, or turn the proxy off if you don't need one.", start)
            : Result("proxy", title, CheckStatus.Pass, $"Web traffic goes through a proxy: {s.ProxySummary}.", null, start);
    }

    public static CheckResult Vpn(NetworkSnapshot s)
    {
        var start = Stopwatch.GetTimestamp();
        const string title = "VPN";
        var vpns = ActiveVpns(s);
        if (vpns.Count == 0)
            return Result("vpn", title, CheckStatus.Pass, "No VPN is active.", null, start);
        var names = string.Join(", ", vpns.Select(v => v.VpnProduct ?? v.Name));
        return vpns.Any(v => v.IsDefaultRoute)
            ? Result("vpn", title, CheckStatus.Pass, $"{names} is active and carries all internet traffic (full tunnel).", null, start)
            : Result("vpn", title, CheckStatus.Pass, $"{names} is active for some networks only (split tunnel); other traffic goes direct.", null, start);
    }

    // ---- primitives ----

    /// <summary>The round trip in milliseconds, or null when there is no reply.</summary>
    public static async Task<double?> PingAsync(IPAddress target, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            var start = Stopwatch.GetTimestamp();
            var reply = await ping.SendPingAsync(target, TimeSpan.FromMilliseconds(timeoutMs), new byte[32], null, ct).ConfigureAwait(false);
            return reply.Status != IPStatus.Success ? null : reply.RoundtripTime > 0 ? reply.RoundtripTime : NetworkUtil.Ms(start);
        }
        catch (PingException) { return null; }
    }

    /// <summary>The TCP connect time in milliseconds, or null when it fails or times out.</summary>
    public static async Task<double?> ConnectAsync(IPAddress ip, int port, int timeoutMs, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var start = Stopwatch.GetTimestamp();
        try
        {
            using var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(ip, port, cts.Token).ConfigureAwait(false);
            return NetworkUtil.Ms(start);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (SocketException) { return null; }
    }

    static HttpClient NewHttp(int timeoutMs, bool redirects) =>
        new(new SocketsHttpHandler { AllowAutoRedirect = redirects, ConnectTimeout = TimeSpan.FromMilliseconds(timeoutMs), UseCookies = false })
        {
            Timeout = TimeSpan.FromMilliseconds(timeoutMs),
        };

    public static string Ms(double ms) => ms < 10 ? $"{ms.ToString("0.#", Inv)} ms" : $"{Math.Round(ms).ToString(Inv)} ms";

    static string FormatSpeed(long bps) => bps >= 1_000_000_000 ? $"{(bps / 1e9).ToString("0.#", Inv)} Gbit/s" : $"{(bps / 1e6).ToString("0", Inv)} Mbit/s";
}
