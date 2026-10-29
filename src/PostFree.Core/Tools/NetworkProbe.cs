using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PostFree.Core.Tools;

using Field = KeyValuePair<string, string>;

/// <summary>Network checks for the Tools window: DNS (system resolver or DNS-over-HTTPS), TCP port checks and ICMP ping. Every
/// call honors the caller's token and its own timeout, and reports failures as a result instead of throwing.</summary>
public static class NetworkProbe
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly Lazy<HttpClient> DohClient = new(() => new HttpClient { Timeout = Timeout.InfiniteTimeSpan });
    public const string DohEndpoint = "https://cloudflare-dns.com/dns-query";
    public const int MaxPorts = 100, PortConcurrency = 20, MaxPings = 20;

    static string Ms(TimeSpan t) => t.TotalMilliseconds.ToString("0.#", Inv) + " ms";

    /// <summary>A host name or IP from a bare name, a URL, or host:port.</summary>
    static string HostOf(string input)
    {
        input = input.Trim();
        if (input.Contains("://", StringComparison.Ordinal)) return UrlParts.Parse(input).BareHost;
        if (input.StartsWith('[') && input.IndexOf(']') is > 0 and var close) return input[1..close];
        return input.Count(c => c == ':') == 1 ? input[..input.IndexOf(':')] : input;
    }

    /// <summary>Runs <paramref name="work"/> with <paramref name="seconds"/> as a hard timeout, mapping timeouts, cancellation and
    /// network errors to failed results.</summary>
    static async Task<ToolResult> WithTimeout(int seconds, CancellationToken ct, Func<CancellationToken, Task<ToolResult>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 120)));
        try { return await work(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return ToolResult.Fail("Cancelled"); }
        catch (OperationCanceledException) { return ToolResult.Fail($"Timed out after {seconds} s"); }
        catch (Exception e) when (e is SocketException or HttpRequestException or JsonException or FormatException or ArgumentException or PingException)
        {
            return ToolResult.Fail(e.InnerException is { } inner && e is PingException ? inner.Message : e.Message);
        }
    }

    // ---- DNS ----

    public static Task<ToolResult> Dns(string input, bool overHttps, string type, int seconds, CancellationToken ct) =>
        WithTimeout(seconds, ct, async token =>
        {
            var host = HostOf(input);
            if (host.Length == 0) return ToolResult.Fail("Enter a host name or IP address");
            if (overHttps) return await DnsOverHttps(host, type, token).ConfigureAwait(false);
            var sw = Stopwatch.StartNew();
            if (IPAddress.TryParse(host, out var ip))
            {
                var entry = await System.Net.Dns.GetHostEntryAsync(ip.ToString(), token).WaitAsync(token).ConfigureAwait(false);
                var f = new List<Field> { new("Address", ip.ToString()), new("Host name (PTR)", entry.HostName) };
                f.AddRange(entry.Aliases.Select(a => new Field("Alias", a)));
                f.Add(new("Time", Ms(sw.Elapsed)));
                return new ToolResult(entry.HostName, f);
            }
            var addresses = await System.Net.Dns.GetHostAddressesAsync(host, token).WaitAsync(token).ConfigureAwait(false);
            var fields = new List<Field> { new("Host", host) };
            fields.AddRange(addresses.Select(a => new Field(a.AddressFamily == AddressFamily.InterNetworkV6 ? "AAAA" : "A", a.ToString())));
            fields.Add(new("Time", Ms(sw.Elapsed)));
            // NOTE: the system resolver gives only A/AAAA (and PTR); CNAME, MX, TXT and the rest need a DNS client, which the BCL
            // lacks, so those go through the DNS-over-HTTPS option instead of a new package.
            fields.Add(new("Note", "System resolver: A/AAAA only. Turn on DNS-over-HTTPS for CNAME, MX, TXT, NS, SOA, CAA, SRV."));
            return new ToolResult(string.Join('\n', addresses.Select(a => a.ToString())), fields);
        });

    static readonly Dictionary<int, string> RecordTypes = new()
    {
        [1] = "A", [2] = "NS", [5] = "CNAME", [6] = "SOA", [12] = "PTR", [15] = "MX", [16] = "TXT", [28] = "AAAA", [33] = "SRV",
        [43] = "DS", [48] = "DNSKEY", [64] = "SVCB", [65] = "HTTPS", [257] = "CAA",
    };

    /// <summary>The PTR query name of an address (1.2.3.4 → 4.3.2.1.in-addr.arpa).</summary>
    public static string ReverseName(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        if (bytes.Length == 4) return string.Join('.', bytes.Reverse()) + ".in-addr.arpa";
        var hex = Convert.ToHexStringLower(bytes);
        return string.Join('.', hex.Reverse()) + ".ip6.arpa";
    }

    static async Task<ToolResult> DnsOverHttps(string host, string type, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var ip)) (host, type) = (ReverseName(ip), "PTR");
        var url = $"{DohEndpoint}?name={Uri.EscapeDataString(host)}&type={Uri.EscapeDataString(type)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Accept.ParseAdd("application/dns-json");
        var sw = Stopwatch.StartNew();
        using var res = await DohClient.Value.SendAsync(req, ct).ConfigureAwait(false);
        var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode) return ToolResult.Fail($"DNS-over-HTTPS answered {(int)res.StatusCode}: {body}");
        return ParseDohJson(host, type, body, sw.Elapsed);
    }

    /// <summary>Formats a DNS JSON API answer (Cloudflare/Google format) as one record per line.</summary>
    internal static ToolResult ParseDohJson(string host, string type, string json, TimeSpan elapsed)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var status = root.TryGetProperty("Status", out var s) ? s.GetInt32() : -1;
        var lines = new StringBuilder();
        var fields = new List<Field>
        {
            new("Query", $"{host} {type}"),
            new("Status", status switch { 0 => "NOERROR", 1 => "FORMERR", 2 => "SERVFAIL", 3 => "NXDOMAIN (no such name)", 5 => "REFUSED", var x => x.ToString(Inv) }),
        };
        if (root.TryGetProperty("Answer", out var answers))
            foreach (var a in answers.EnumerateArray())
            {
                var t = a.GetProperty("type").GetInt32();
                var name = RecordTypes.GetValueOrDefault(t, "TYPE" + t.ToString(Inv));
                var data = a.GetProperty("data").GetString() ?? "";
                var ttl = a.TryGetProperty("TTL", out var ttlEl) ? ttlEl.GetInt32() : 0;
                lines.Append(a.GetProperty("name").GetString()).Append("  ").Append(ttl.ToString(Inv)).Append("  ").Append(name).Append("  ").Append(data).Append('\n');
                fields.Add(new(name, $"{data}  (TTL {ttl} s)"));
            }
        fields.Add(new("Time", Ms(elapsed)));
        fields.Add(new("Resolver", DohEndpoint));
        return new ToolResult(lines.Length > 0 ? lines.ToString().TrimEnd('\n') : "No records", fields);
    }

    // ---- TCP ports ----

    /// <summary>"80", "80,443", "8000-8010", mixed; at most <see cref="MaxPorts"/> ports.</summary>
    public static List<int> ParsePorts(string spec)
    {
        var set = new SortedSet<int>();
        foreach (var item in spec.Split([',', ' ', ';', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var dash = item.IndexOf('-');
            int a = Port(dash < 0 ? item : item[..dash]), b = dash < 0 ? a : Port(item[(dash + 1)..]);
            if (b < a) (a, b) = (b, a);
            if (b - a >= MaxPorts) throw new FormatException($"At most {MaxPorts} ports per check");
            for (var p = a; p <= b; p++) set.Add(p);
            if (set.Count > MaxPorts) throw new FormatException($"At most {MaxPorts} ports per check");
        }
        return set.Count > 0 ? [.. set] : throw new FormatException("No ports given");

        static int Port(string s) => int.TryParse(s, NumberStyles.None, Inv, out var p) && p is > 0 and <= 65535 ? p : throw new FormatException($"'{s}' is not a port (1-65535)");
    }

    /// <summary>Host and ports from "host:port", "host:80,443,8000-8010", "[::1]:80", "host 80", a URL, or a bare host with
    /// <paramref name="defaultPorts"/>.</summary>
    public static (string Host, List<int> Ports) ParseTarget(string input, string defaultPorts)
    {
        input = input.Trim();
        if (input.Contains("://", StringComparison.Ordinal))
        {
            var u = UrlParts.Parse(input);
            return (u.BareHost, u.Port.Length > 0 || defaultPorts.Length == 0 ? [u.EffectivePort ?? 80] : ParsePorts(defaultPorts));
        }
        string host, spec;
        if (input.StartsWith('[') && input.IndexOf(']') is > 0 and var close) (host, spec) = (input[1..close], input[(close + 1)..].TrimStart(':', ' '));
        else if (input.Count(c => c == ':') > 1) (host, spec) = (input, ""); // bare IPv6
        else
        {
            var sep = input.IndexOfAny([':', ' ']);
            (host, spec) = sep < 0 ? (input, "") : (input[..sep], input[(sep + 1)..].Trim());
        }
        if (host.Length == 0) throw new FormatException("Enter host:port, e.g. example.com:443");
        return (host, ParsePorts(spec.Length > 0 ? spec : defaultPorts.Length > 0 ? defaultPorts : "80,443"));
    }

    public static Task<ToolResult> Ports(string input, string defaultPorts, int seconds, CancellationToken ct)
    {
        (string Host, List<int> Ports) target;
        try { target = ParseTarget(input, defaultPorts); }
        catch (FormatException e) { return Task.FromResult(ToolResult.Fail(e.Message)); }
        // The timeout bounds name resolution and each connect separately, not the whole scan.
        return WithTimeout(seconds, ct, async resolveToken =>
        {
            var sw = Stopwatch.StartNew();
            var addresses = IPAddress.TryParse(target.Host, out var ip) ? [ip]
                : await System.Net.Dns.GetHostAddressesAsync(target.Host, resolveToken).WaitAsync(resolveToken).ConfigureAwait(false);
            if (addresses.Length == 0) return ToolResult.Fail($"{target.Host} has no addresses");
            var results = new (string State, TimeSpan Time)[target.Ports.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, target.Ports.Count), new ParallelOptions { MaxDegreeOfParallelism = PortConcurrency, CancellationToken = ct },
                async (i, token) => results[i] = await Probe(addresses, target.Ports[i], seconds, token).ConfigureAwait(false)).ConfigureAwait(false);
            var output = new StringBuilder();
            var open = 0;
            var fields = new List<Field> { new("Host", target.Host), new("Addresses", string.Join(", ", addresses.Select(a => a.ToString()))) };
            for (var i = 0; i < results.Length; i++)
            {
                var (state, time) = results[i];
                if (state == "open") open++;
                var port = target.Ports[i].ToString(Inv);
                output.Append(port.PadLeft(5)).Append("  ").Append(state.PadRight(20)).Append(Ms(time)).Append('\n');
                fields.Add(new(port, $"{state} ({Ms(time)})"));
            }
            fields.Insert(2, new("Open", $"{open} of {results.Length}"));
            fields.Add(new("Total time", Ms(sw.Elapsed)));
            return new ToolResult(output.ToString().TrimEnd('\n'), fields);
        });
    }

    /// <summary>One TCP connect: "open", "closed (refused)", "timeout (filtered?)" or the socket error.</summary>
    public static async Task<(string State, TimeSpan Time)> Probe(IPAddress[] addresses, int port, int seconds, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 120)));
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        var sw = Stopwatch.StartNew();
        try
        {
            await socket.ConnectAsync(addresses, port, cts.Token).ConfigureAwait(false);
            return ("open", sw.Elapsed);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ("timeout (filtered?)", sw.Elapsed); }
        catch (SocketException e)
        {
            return (e.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => "closed (refused)",
                SocketError.HostUnreachable or SocketError.NetworkUnreachable => "unreachable",
                SocketError.TimedOut => "timeout (filtered?)",
                var other => other.ToString(),
            }, sw.Elapsed);
        }
    }

    // ---- Ping ----

    public static Task<ToolResult> Ping(string input, int count, int seconds, CancellationToken ct) =>
        WithTimeout(seconds * Math.Clamp(count, 1, MaxPings) + count, ct, async token =>
        {
            var host = HostOf(input);
            if (host.Length == 0) return ToolResult.Fail("Enter a host name or IP address");
            count = Math.Clamp(count, 1, MaxPings);
            using var ping = new System.Net.NetworkInformation.Ping();
            var output = new StringBuilder();
            var times = new List<long>();
            for (var i = 0; i < count; i++)
            {
                if (i > 0) await Task.Delay(1000, token).ConfigureAwait(false);
                PingReply reply;
                try { reply = await ping.SendPingAsync(host, TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 60)), null, null, token).ConfigureAwait(false); }
                catch (PingException e) when (e.InnerException is SocketException { SocketErrorCode: SocketError.AccessDenied } or UnauthorizedAccessException)
                {
                    return ToolResult.Fail("ICMP isn't permitted for this process. On Linux it needs CAP_NET_RAW, an unprivileged ping group "
                        + "(net.ipv4.ping_group_range) or the ping utility; containers and sandboxes often block it. Use the port check for a TCP test.");
                }
                catch (PlatformNotSupportedException) { return ToolResult.Fail("Ping isn't supported on this platform; use the port check instead"); }
                if (reply.Status == IPStatus.Success)
                {
                    times.Add(reply.RoundtripTime);
                    output.Append($"Reply from {reply.Address}: time={reply.RoundtripTime} ms{(reply.Options is { } o ? $" TTL={o.Ttl}" : "")}\n");
                }
                else output.Append($"{reply.Status}\n");
            }
            var lost = count - times.Count;
            var fields = new List<Field>
            {
                new("Host", host), new("Sent", count.ToString(Inv)), new("Received", times.Count.ToString(Inv)),
                new("Loss", (100.0 * lost / count).ToString("0.#", Inv) + " %"),
            };
            if (times.Count > 0)
            {
                fields.Add(new("Min", times.Min().ToString(Inv) + " ms"));
                fields.Add(new("Avg", times.Average().ToString("0.#", Inv) + " ms"));
                fields.Add(new("Max", times.Max().ToString(Inv) + " ms"));
            }
            return new ToolResult(output.ToString().TrimEnd('\n'), fields);
        });
}
