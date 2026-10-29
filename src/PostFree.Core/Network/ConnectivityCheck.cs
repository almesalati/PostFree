using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace PostFree.Core.Network;

/// <summary>A full connectivity test: every check runs in parallel where it can and is reported as it finishes.</summary>
public static class ConnectivityCheck
{
    public static async Task<ConnectivityReport> RunAsync(ConnectivityOptions? options = null, IProgress<CheckResult>? progress = null, CancellationToken ct = default)
    {
        var o = options ?? new ConnectivityOptions();
        var timeout = Math.Max(200, o.TimeoutMs);
        var snapshot = await NetworkInfo.SnapshotAsync(ct).ConfigureAwait(false);

        async Task<CheckResult> Report(Task<CheckResult> task)
        {
            var result = await task.ConfigureAwait(false);
            progress?.Report(result);
            return result;
        }

        var link = NetworkProbes.Link(snapshot);
        var adapter = (link.Status == CheckStatus.Pass ? NetworkProbes.Address(snapshot) : link) with { Id = "adapter", Title = "Network adapter" };
        progress?.Report(adapter);

        var gateway = Report(NetworkProbes.GatewayAsync(snapshot, timeout, ct));
        var dnsServers = snapshot.DnsServers
            .Select(s => IPAddress.TryParse(s, out var ip) ? ip : null).OfType<IPAddress>()
            .Select(ip => Report(NetworkProbes.DnsServerAsync(ip, o.TestHost, timeout, ct))).ToList();
        var resolve = NetworkProbes.ResolveAsync(o.TestHost, timeout, ct);
        var resolveReported = Report(Pick(resolve, r => r.Result));

        Task<CheckResult>? tcp = null, http = null, publicIp = null;
        Task<(CheckResult Result, bool Captive)>? httpFull = null;
        Task<(CheckResult Result, string? V4, string? V6)>? ipFull = null;
        if (o.AllowExternal)
        {
            tcp = Report(NetworkProbes.TcpAsync(timeout, ct));
            httpFull = NetworkProbes.HttpAsync(timeout, ct);
            http = Report(Pick(httpFull, r => r.Result));
            ipFull = NetworkProbes.PublicIpAsync(timeout, ct);
            publicIp = Report(Pick(ipFull, r => r.Result));
        }
        var ipv6 = Report(NetworkProbes.Ipv6Async(snapshot, o.AllowExternal, timeout, ct));
        var vpnActive = NetworkProbes.ActiveVpns(snapshot).Count > 0;

        // Latency then MTU, one after the other so the MTU pings don't skew the timings: to TestHost, or to the router
        // when external checks are off.
        var pingTarget = PingTargetAsync(o, snapshot, resolve);
        var latencyFull = PingTestsAsync(pingTarget, o, vpnActive, timeout, ct);
        var latency = Report(Pick(latencyFull, r => r.Latency.Result));
        var mtu = Report(Pick(latencyFull, r => r.Mtu));

        var proxy = NetworkProbes.Proxy(snapshot, webFailed: false);
        progress?.Report(proxy);
        var vpn = NetworkProbes.Vpn(snapshot);
        progress?.Report(vpn);

        List<Task<CheckResult>> ordered = [gateway, .. dnsServers, resolveReported];
        if (tcp is not null) ordered.AddRange([tcp, http!, publicIp!]);
        ordered.AddRange([ipv6, latency, mtu]);
        var results = await Task.WhenAll(ordered).ConfigureAwait(false);

        List<CheckResult> checks = [adapter, .. results, proxy, vpn];
        var stats = (await latencyFull.ConfigureAwait(false)).Latency.Stats;
        var captive = httpFull is not null && (await httpFull.ConfigureAwait(false)).Captive;
        var (_, v4, v6) = ipFull is null ? default : await ipFull.ConfigureAwait(false);
        return new ConnectivityReport(checks, v4, v6, stats.LatencyMs, stats.JitterMs, stats.LatencyMs is null && stats.LossPercent == 0 ? null : stats.LossPercent,
            captive, Summarize(snapshot, checks, stats, captive));
    }

    static async Task<CheckResult> Pick<T>(Task<T> task, Func<T, CheckResult> pick) => pick(await task.ConfigureAwait(false));

    static async Task<(IPAddress? Address, string Name)> PingTargetAsync(ConnectivityOptions o, NetworkSnapshot s, Task<(CheckResult Result, IPAddress[] Addresses)> resolve)
    {
        if (!o.AllowExternal)
            return (IPAddress.TryParse(s.DefaultGateway, out var gw) ? gw : null, $"the router {s.DefaultGateway}");
        if (IPAddress.TryParse(o.TestHost, out var literal)) return (literal, o.TestHost);
        var (_, addresses) = await resolve.ConfigureAwait(false);
        return (addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault(), o.TestHost);
    }

    static async Task<((CheckResult Result, NetworkProbes.LatencyStats Stats) Latency, CheckResult Mtu)> PingTestsAsync(
        Task<(IPAddress? Address, string Name)> target, ConnectivityOptions o, bool vpnActive, int timeout, CancellationToken ct)
    {
        var (address, name) = await target.ConfigureAwait(false);
        var latency = await NetworkProbes.LatencyAsync(address, name, o.PingCount, timeout, ct).ConfigureAwait(false);
        var mtu = await NetworkProbes.MtuAsync(address, name, vpnActive, timeout, ct).ConfigureAwait(false);
        return (latency, mtu);
    }

    /// <summary>One sentence: "Online through Wi-Fi "Home" (VPN: WireGuard) · 18 ms, 0% loss".</summary>
    internal static string Summarize(NetworkSnapshot s, IReadOnlyList<CheckResult> checks, NetworkProbes.LatencyStats stats, bool captive)
    {
        CheckStatus? Status(string id) => checks.FirstOrDefault(c => c.Id == id)?.Status;
        var physical = NetworkProbes.Physical(s);
        var via = physical is null ? "" : $" through {NetworkProbes.Label(physical)}";
        var vpns = NetworkProbes.ActiveVpns(s);
        var vpn = vpns.Count == 0 ? "" : $" (VPN: {string.Join(", ", vpns.Select(v => v.VpnProduct ?? v.Name))})";

        var adapter = checks.FirstOrDefault(c => c.Id == "adapter");
        if (adapter is { Status: CheckStatus.Fail }) return "Offline: " + LowerFirst(adapter.Detail);
        if (captive) return $"Behind a captive portal{via}: sign in through a browser to get online";
        if (Status("tcp") == CheckStatus.Fail && Status("http") is CheckStatus.Fail or null)
            return $"No internet{via}: only the local network is reachable";
        if (Status("dns-resolve") == CheckStatus.Fail) return $"Connected{via}{vpn}, but name lookups (DNS) fail";
        if (Status("http") == CheckStatus.Fail) return $"Connected{via}{vpn}, but web requests fail";

        var online = Status("tcp") == CheckStatus.Pass || Status("http") == CheckStatus.Pass ? "Online" : "Connected";
        var timing = stats.LatencyMs is { } ms
            ? $" · {NetworkProbes.Ms(ms)}, {stats.LossPercent.ToString("0.#", CultureInfo.InvariantCulture)}% loss"
            : "";
        return $"{online}{via}{vpn}{timing}";
    }

    static string LowerFirst(string s) => s.Length > 0 && char.IsUpper(s[0]) && (s.Length == 1 || !char.IsUpper(s[1])) ? char.ToLowerInvariant(s[0]) + s[1..] : s;
}
