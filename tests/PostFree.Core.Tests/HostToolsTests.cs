using System.Net;
using System.Net.Sockets;
using System.Text;
using PostFree.Core.Network;

namespace PostFree.Core.Tests;

public class HostToolsTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Ports_parse_lists_ranges_and_the_common_set()
    {
        Assert.Equal([22, 80, 8000, 8001, 8002], HostTools.ParsePorts("80, 22 8000-8002,80"));
        Assert.Contains(443, HostTools.ParsePorts("common"));
        Assert.Equal(HostTools.ParsePorts(""), HostTools.ParsePorts("Common"));
        Assert.Throws<ArgumentException>(() => HostTools.ParsePorts("0"));
        Assert.Throws<ArgumentException>(() => HostTools.ParsePorts("90-80"));
        Assert.Throws<ArgumentException>(() => HostTools.ParsePorts("http"));
    }

    [Fact]
    public void Targets_parse_hosts_ports_and_urls()
    {
        Assert.Equal(("example.com", (int?)null), HostTools.ParseTarget(" example.com "));
        Assert.Equal(("example.com", (int?)8443), HostTools.ParseTarget("example.com:8443"));
        Assert.Equal(("example.com", (int?)443), HostTools.ParseTarget("https://example.com/path?q=1"));
        Assert.Equal(("::1", (int?)22), HostTools.ParseTarget("[::1]:22"));
        Assert.Equal(("fe80::1", (int?)null), HostTools.ParseTarget("fe80::1"));
    }

    [Fact]
    public void Ping_summary_counts_loss_and_jitter()
    {
        PingSample S(int seq, double? ms) => new(seq, "10.0.0.1", ms is null ? "Request timed out" : "Reply", ms, 64, 32);
        var s = PingSummary.Of([S(1, 10), S(2, null), S(3, 14), S(4, 12)]);
        Assert.Equal((4, 3, 10.0, 12.0, 14.0, 3.0, 25.0), (s.Sent, s.Received, s.MinMs, s.AvgMs, s.MaxMs, s.JitterMs, s.LossPercent));
        Assert.Equal(new PingSummary(0, 0, null, null, null, null), PingSummary.Of([]));
    }

    [Fact]
    public void Telnet_options_are_stripped_and_refused()
    {
        byte[] input = [(byte)'h', 255, 253, 1, 255, 251, 3, 255, 255, 255, 250, 24, 1, 255, 240, (byte)'i'];
        var output = new byte[input.Length];
        var (length, reply) = TcpConsole.StripTelnet(input, output);
        Assert.Equal([(byte)'h', 255, (byte)'i'], output[..length]);
        Assert.Equal([255, 252, 1, 255, 254, 3], reply); // WONT echo, DONT suppress-go-ahead
    }

    [Fact]
    public async Task Scan_tells_open_from_closed_ports()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var open = ((IPEndPoint)listener.LocalEndpoint).Port;
        var closed = FreePort();

        var results = await HostTools.ScanAsync("127.0.0.1", [open, closed], timeoutMs: 3000, ct: Ct);

        Assert.Equal(PortState.Open, results[0].State);
        Assert.Equal(PortState.Closed, results[1].State);
    }

    [Fact]
    public async Task Console_shows_the_banner_and_sends_lines()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(Ct);
            var stream = client.GetStream();
            await stream.WriteAsync("220 ready\r\n"u8.ToArray(), Ct);
            var buffer = new byte[64];
            var n = await stream.ReadAsync(buffer, Ct);
            await stream.WriteAsync(Encoding.UTF8.GetBytes("echo " + Encoding.UTF8.GetString(buffer, 0, n)), Ct);
        }, Ct);
        var text = new StringBuilder();

        await using var console = await TcpConsole.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, new SyncProgress(text), ct: Ct);
        await Until(() => text.ToString().Contains("220 ready", StringComparison.Ordinal));
        await console.SendAsync("HELO x\r\n", Ct);
        await server;

        Assert.Equal("The server closed the connection.", await console.Completion);
        Assert.Equal("220 ready\r\necho HELO x\r\n", text.ToString());
    }

    [Fact]
    public async Task Connect_to_a_closed_port_says_refused()
    {
        var e = await Assert.ThrowsAsync<IOException>(() => TcpConsole.ConnectAsync("127.0.0.1", FreePort(), new SyncProgress(new()), timeoutMs: 5000, ct: Ct));
        Assert.Contains("refused", e.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => HostTools.ResolveAsync("no-such-host.invalid", Ct));
    }

    sealed class SyncProgress(StringBuilder text) : IProgress<string>
    {
        public void Report(string value) { lock (text) text.Append(value); }
    }

    static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(25, Ct);
        Assert.True(condition());
    }
}
