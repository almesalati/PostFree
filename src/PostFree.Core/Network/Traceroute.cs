using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PostFree.Core.Network;

/// <summary>ICMP traceroute: pings with increasing TTL, three probes per hop (best RTT), reverse DNS per hop in parallel.</summary>
public static class Traceroute
{
    const int Probes = 3;
    const int ReverseDnsTimeoutMs = 1500;

    /// <summary>The hops to <paramref name="host"/> in order, each also reported through <paramref name="progress"/> (in
    /// order, once its name is looked up). Empty when the host can't be resolved.</summary>
    public static async Task<IReadOnlyList<TraceHop>> RunAsync(string host, int maxHops = 30, int timeoutMs = 1000, IProgress<TraceHop>? progress = null, CancellationToken ct = default)
    {
        var target = await ResolveAsync(host, timeoutMs, ct).ConfigureAwait(false);
        if (target is null) return [];
        maxHops = Math.Clamp(maxHops, 1, 255);
        timeoutMs = Math.Clamp(timeoutMs, 100, 10_000);

        // NOTE: hops are probed one after the other (the three probes of a hop run together), so a path with many silent
        // hops takes about maxHops x timeout. Upgrade: probe a window of TTLs at once and reorder the replies.
        var hops = new List<Task<TraceHop>>();
        var reported = Task.CompletedTask;
        for (var ttl = 1; ttl <= maxHops; ttl++)
        {
            var replies = await Task.WhenAll(Enumerable.Range(0, Probes).Select(_ => ProbeAsync(target, ttl, timeoutMs, ct))).ConfigureAwait(false);
            var answered = replies.Where(r => r.Address is not null).OrderBy(r => r.Ms).ToList();
            var best = answered.FirstOrDefault();
            var hop = new TraceHop(ttl, best.Address?.ToString(), null, best.Address is null ? null : Math.Round(best.Ms, 1), best.Address is null);
            var named = best.Address is null ? Task.FromResult(hop) : NameAsync(hop, best.Address, ct);
            hops.Add(named);
            reported = ReportInOrder(reported, named, progress);
            // NOTE: on Linux/macOS without raw-socket rights the OS may not surface "TTL expired" replies, so middle hops
            // read as timeouts while the destination still answers.
            if (answered.Any(r => r.Status is IPStatus.Success or IPStatus.DestinationUnreachable or IPStatus.DestinationHostUnreachable
                    or IPStatus.DestinationPortUnreachable or IPStatus.DestinationProtocolUnreachable)
                || target.Equals(best.Address))
                break;
        }
        await reported.ConfigureAwait(false);
        return await Task.WhenAll(hops).ConfigureAwait(false);
    }

    static async Task ReportInOrder(Task previous, Task<TraceHop> hop, IProgress<TraceHop>? progress)
    {
        await previous.ConfigureAwait(false);
        progress?.Report(await hop.ConfigureAwait(false));
    }

    internal static async Task<IPAddress?> ResolveAsync(string host, int timeoutMs, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal)) return literal;
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, ct).WaitAsync(TimeSpan.FromMilliseconds(Math.Max(timeoutMs, 2000)), ct).ConfigureAwait(false);
            return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
        }
        catch (Exception e) when (e is TimeoutException or SocketException or ArgumentException) { return null; }
    }

    internal static async Task<(IPAddress? Address, IPStatus Status, double Ms)> ProbeAsync(IPAddress target, int ttl, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            var start = Stopwatch.GetTimestamp();
            var reply = await ping.SendPingAsync(target, TimeSpan.FromMilliseconds(timeoutMs), new byte[32], new PingOptions(ttl, dontFragment: false), ct).ConfigureAwait(false);
            // RoundtripTime is 0 for TTL-expired replies on Windows, so the elapsed time is measured here.
            var ms = NetworkUtil.Ms(start);
            return reply.Status is IPStatus.TimedOut || reply.Address is null || reply.Address.Equals(IPAddress.Any)
                ? (null, reply.Status, ms)
                : (reply.Address, reply.Status, ms);
        }
        catch (PingException) { return (null, IPStatus.Unknown, 0); }
    }

    static async Task<TraceHop> NameAsync(TraceHop hop, IPAddress address, CancellationToken ct) =>
        await ReverseAsync(address, ct).ConfigureAwait(false) is { } name ? hop with { HostName = name } : hop;

    /// <summary>The host name of <paramref name="address"/>, or null (no PTR record, or no answer within 1.5 s).</summary>
    internal static async Task<string?> ReverseAsync(IPAddress address, CancellationToken ct)
    {
        try
        {
            // Reverse lookups ignore the token on some platforms, so the wait itself is bounded.
            var entry = await Dns.GetHostEntryAsync(address).WaitAsync(TimeSpan.FromMilliseconds(ReverseDnsTimeoutMs), ct).ConfigureAwait(false);
            return string.IsNullOrEmpty(entry.HostName) || entry.HostName == address.ToString() ? null : entry.HostName;
        }
        catch (Exception e) when (e is TimeoutException or SocketException or ArgumentException) { return null; }
    }
}
