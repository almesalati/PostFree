using System.Diagnostics;
using System.Net.NetworkInformation;

namespace PostFree.Core.Network;

/// <summary>One adapter's counters since it came up (bytes, unicast packets, errors and discards both ways), read at <see cref="At"/>
/// (a <see cref="Stopwatch"/> timestamp). A counter the OS doesn't report is 0.</summary>
public sealed record AdapterCounters(string Id, string Name, AdapterKind Kind, long Speed, long BytesIn, long BytesOut,
    long PacketsIn, long PacketsOut, long Errors, long Discards, long At);

/// <summary>Bytes and packets per second between two <see cref="AdapterCounters"/> readings, and the problem counters' growth.</summary>
public readonly record struct TrafficRate(double BytesInPerSec, double BytesOutPerSec, double PacketsInPerSec, double PacketsOutPerSec, long NewErrors, long NewDiscards)
{
    public static TrafficRate Between(AdapterCounters before, AdapterCounters now)
    {
        var seconds = Math.Max(Stopwatch.GetElapsedTime(before.At, now.At).TotalSeconds, 1e-3);
        // A counter that went down (the adapter reset, a 32-bit counter wrapped) reads as no traffic, not a negative rate.
        static double Per(long a, long b, double s) => b >= a ? (b - a) / s : 0;
        return new(Per(before.BytesIn, now.BytesIn, seconds), Per(before.BytesOut, now.BytesOut, seconds),
            Per(before.PacketsIn, now.PacketsIn, seconds), Per(before.PacketsOut, now.PacketsOut, seconds),
            Math.Max(0, now.Errors - before.Errors), Math.Max(0, now.Discards - before.Discards));
    }
}

/// <summary>A TCP connection or listener of this computer (<see cref="Traffic.Connections"/>).</summary>
public sealed record ConnectionRow(string Protocol, string Local, string Remote, string State, int LocalPort, int RemotePort);

/// <summary>Live traffic counters and the connection table of this computer, from the OS network stack.</summary>
public static class Traffic
{
    /// <summary>The counters of every adapter that is up, loopback excluded. Cheap (no I/O beyond the OS tables); call it on the pool.</summary>
    public static IReadOnlyList<AdapterCounters> Read()
    {
        var at = Stopwatch.GetTimestamp();
        List<AdapterCounters> list = [];
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            IPInterfaceStatistics s;
            try { s = nic.GetIPStatistics(); }
            catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException) { continue; }
            var (kind, _) = NetworkInfo.Classify(nic.NetworkInterfaceType, nic.Name, nic.Description);
            list.Add(new(nic.Id, nic.Name, kind, Safe(() => nic.Speed), Safe(() => s.BytesReceived), Safe(() => s.BytesSent),
                Safe(() => s.UnicastPacketsReceived), Safe(() => s.UnicastPacketsSent),
                Safe(() => s.IncomingPacketsWithErrors) + Safe(() => s.OutgoingPacketsWithErrors),
                Safe(() => s.IncomingPacketsDiscarded) + OutDiscards(s), at));
        }
        return list;
    }

    /// <summary>Some counters aren't reported on every OS (macOS, some Linux drivers): 0 then.</summary>
    static long Safe(Func<long> read)
    {
        try { return Math.Max(0, read()); }
        catch (Exception e) when (e is PlatformNotSupportedException or NetworkInformationException or NotImplementedException) { return 0; }
    }

    static long OutDiscards(IPInterfaceStatistics s)
    {
        if (OperatingSystem.IsMacOS()) return 0; // not reported there
        try { return Math.Max(0, s.OutgoingPacketsDiscarded); }
        catch (Exception e) when (e is PlatformNotSupportedException or NetworkInformationException) { return 0; }
    }

    /// <summary>TCP connections, then TCP and UDP listeners, sorted by state and address.</summary>
    // NOTE: no owning process: .NET has no cross-platform API for it (Windows GetExtendedTcpTable, Linux /proc/net + /proc/*/fd,
    // macOS proc_pidfdinfo). Upgrade path: a per-OS reader behind this method.
    public static IReadOnlyList<ConnectionRow> Connections()
    {
        var ip = IPGlobalProperties.GetIPGlobalProperties();
        List<ConnectionRow> rows = [];
        try
        {
            foreach (var c in ip.GetActiveTcpConnections())
                rows.Add(new("TCP", c.LocalEndPoint.ToString(), c.RemoteEndPoint.ToString(), c.State.ToString(), c.LocalEndPoint.Port, c.RemoteEndPoint.Port));
            foreach (var l in ip.GetActiveTcpListeners()) rows.Add(new("TCP", l.ToString(), "", "Listen", l.Port, 0));
            foreach (var l in ip.GetActiveUdpListeners()) rows.Add(new("UDP", l.ToString(), "", "Listen", l.Port, 0));
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException) { }
        rows.Sort((a, b) => a.State == b.State ? string.CompareOrdinal(a.Local, b.Local) : a.State == "Established" ? -1 : b.State == "Established" ? 1 : string.CompareOrdinal(a.State, b.State));
        return rows;
    }
}
