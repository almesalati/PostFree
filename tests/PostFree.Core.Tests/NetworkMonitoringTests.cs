using System.Diagnostics;
using PostFree.Core.Network;

namespace PostFree.Core.Tests;

/// <summary>Host monitor targets and states, traffic rates between counter readings, the OS tables reading without throwing.</summary>
public sealed class NetworkMonitoringTests
{
    [Fact]
    public void Targets_split_on_lines_commas_and_spaces_once_each()
    {
        Assert.Equal(["1.1.1.1", "api.test:443", "https://x.test/a"], HostMonitor.ParseTargets("1.1.1.1, api.test:443\n\nhttps://x.test/a ; 1.1.1.1\r\nAPI.test:443"));
        Assert.Empty(HostMonitor.ParseTargets(" \n , "));
    }

    [Theory]
    [InlineData(true, null, null, null, HostState.Up)]
    [InlineData(false, null, null, null, HostState.Down)]
    [InlineData(false, PortState.Open, null, null, HostState.Up)]       // drops ICMP but serves
    [InlineData(true, PortState.Closed, null, null, HostState.Degraded)]
    [InlineData(false, PortState.NoAnswer, null, null, HostState.Down)]
    [InlineData(true, PortState.Open, 5, null, HostState.Degraded)]     // certificate ends soon
    [InlineData(true, PortState.Open, 90, "untrusted root", HostState.Degraded)]
    [InlineData(true, PortState.Open, 90, null, HostState.Up)]
    public void Host_state_from_its_checks(bool pinged, PortState? port, int? certDays, string? problem, HostState expected) =>
        Assert.Equal(expected, HostMonitor.Classify(pinged, port, certDays, problem));

    [Fact]
    public void Traffic_rate_is_per_second_and_a_counter_reset_reads_as_none()
    {
        var t0 = Stopwatch.GetTimestamp();
        var t1 = t0 + Stopwatch.Frequency * 2; // two seconds later
        var a = new AdapterCounters("eth0", "eth0", AdapterKind.Ethernet, 0, 1000, 500, 10, 5, 1, 0, t0);
        var b = a with { BytesIn = 3000, BytesOut = 400, PacketsIn = 30, Errors = 4, Discards = 2, At = t1 };

        var r = TrafficRate.Between(a, b);
        Assert.Equal(1000, r.BytesInPerSec, 3);
        Assert.Equal(0, r.BytesOutPerSec);  // went down: reset or wrap
        Assert.Equal(10, r.PacketsInPerSec, 3);
        Assert.Equal((3L, 2L), (r.NewErrors, r.NewDiscards));
    }

    [Fact]
    public void Os_traffic_counters_and_connections_read_without_throwing()
    {
        var counters = Traffic.Read();
        Assert.All(counters, c => Assert.True(c.BytesIn >= 0 && c.BytesOut >= 0));
        Assert.NotNull(Traffic.Connections());
    }
}
