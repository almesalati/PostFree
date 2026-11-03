using System.Net.NetworkInformation;

namespace PostFree.Core.Network;

/// <summary>Up: answers ping (or its port); Degraded: some checks fail (port closed, slow, certificate soon expiring); Down: nothing answers.</summary>
public enum HostState { Up, Degraded, Down }

/// <summary>One round of <see cref="HostMonitor.CheckAsync"/> for a target: ping, the TCP port (when one is given), the TLS certificate (port 443 or an https URL).</summary>
public sealed record HostCheck(string Target, string? Address, HostState State, double? PingMs, string PingStatus,
    int? Port, PortState? PortState, double? ConnectMs, int? CertDaysLeft, string? CertProblem, string? Error, DateTimeOffset At)
{
    /// <summary>The time that counts for the latency chart: the ping, else the TCP connect (hosts that drop ICMP).</summary>
    public double? Latency => PingMs ?? ConnectMs;
}

/// <summary>Checks many remote hosts at once: reachability, a service port and certificate expiry, for the Host monitor tab.</summary>
public static class HostMonitor
{
    /// <summary>Under this many days a certificate counts as degraded.</summary>
    public const int CertWarnDays = 14;

    /// <summary>Targets of a list: one per line or separated by commas, spaces or semicolons; blank and duplicate entries dropped.</summary>
    public static IReadOnlyList<string> ParseTargets(string text) =>
        [.. text.Split([',', ';', '\n', '\r', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Pings <paramref name="target"/> ("host", "host:port" or a URL) once and, with a port (a URL's default port included), connects
    /// to it; port 443 also reads the certificate. Never throws for an unreachable host: <see cref="HostCheck.Error"/> says why.
    /// </summary>
    public static async Task<HostCheck> CheckAsync(string target, int timeoutMs = 2000, CancellationToken ct = default)
    {
        var (host, port) = HostTools.ParseTarget(target);
        if (port is null && Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") port = uri.Port;
        string? address = null;
        try
        {
            address = (await HostTools.ResolveAsync(host, ct).ConfigureAwait(false)).ToString();
            var ping = PingOnceAsync(address, timeoutMs, ct);
            var probe = port is { } p ? HostTools.ScanAsync(address, [p], timeoutMs, 1, ct: ct) : null;
            var tls = port == 443 ? CertAsync(host, timeoutMs * 2, ct) : null;
            var (pingMs, pingStatus) = await ping.ConfigureAwait(false);
            var portProbe = probe is null ? null : (await probe.ConfigureAwait(false))[0];
            var (days, problem) = tls is null ? (null, null) : await tls.ConfigureAwait(false);
            var state = Classify(pingMs is not null, portProbe?.State, days, problem);
            return new(target, address, state, pingMs, pingStatus, port, portProbe?.State, portProbe?.Ms, days, problem, null, DateTimeOffset.Now);
        }
        catch (Exception e) when (e is ArgumentException or TimeoutException or System.Net.Sockets.SocketException or PingException)
        {
            return new(target, address, HostState.Down, null, "", port, null, null, null, null, e.Message, DateTimeOffset.Now);
        }
    }

    /// <summary>Down when nothing answered; degraded when the port is shut while the host pings, or the certificate is bad or ending soon.</summary>
    public static HostState Classify(bool pinged, PortState? port, int? certDays, string? certProblem)
    {
        if (!pinged && port != PortState.Open) return HostState.Down;
        if (port is PortState.Closed or PortState.NoAnswer) return HostState.Degraded;
        return certProblem is not null || certDays < CertWarnDays ? HostState.Degraded : HostState.Up;
    }

    static async Task<(double? Ms, string Status)> PingOnceAsync(string address, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            var r = await ping.SendPingAsync(System.Net.IPAddress.Parse(address), TimeSpan.FromMilliseconds(timeoutMs), new byte[32], null, ct).ConfigureAwait(false);
            return r.Status == IPStatus.Success ? (Math.Max(r.RoundtripTime, 0.1), "Reply") : (null, r.Status.ToString());
        }
        catch (PingException e) { return (null, e.InnerException?.Message ?? e.Message); }
    }

    static async Task<(int? Days, string? Problem)> CertAsync(string host, int timeoutMs, CancellationToken ct)
    {
        try
        {
            var r = await HostTools.TlsAsync(host, 443, timeoutMs, ct).ConfigureAwait(false);
            return ((int)Math.Floor((r.NotAfter - DateTimeOffset.Now).TotalDays), r.Problem);
        }
        catch (Exception e) when (e is TimeoutException or IOException or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException or ArgumentException)
        {
            return (null, e.Message);
        }
    }
}
