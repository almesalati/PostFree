using System.Net;
using System.Net.Sockets;
using System.Text;
using PostFree.Core.Network;

namespace PostFree.Core.Tests;

/// <summary>DNS record lookups, whois, UDP probes and MTR.</summary>
public class LookupToolsTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static byte[] Name(string n) => [.. n.Split('.').SelectMany(l => new[] { (byte)l.Length }.Concat(Encoding.ASCII.GetBytes(l))), 0];

    static byte[] Be32(uint v) => [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];

    /// <summary>A reply for example.com with the given answers (owner names compressed to the question).</summary>
    static byte[] Reply(params (ushort Type, byte[] Data)[] answers)
    {
        List<byte> b = [0x12, 0x34, 0x81, 0x80, 0, 1, 0, (byte)answers.Length, 0, 0, 0, 0, .. Name("example.com"), 0, 1, 0, 1];
        foreach (var (type, data) in answers)
            b.AddRange([0xC0, 12, (byte)(type >> 8), (byte)type, 0, 1, 0, 0, 0x0E, 0x10, (byte)(data.Length >> 8), (byte)data.Length, .. data]);
        return [.. b];
    }

    [Fact]
    public void Dns_records_decode_mx_txt_soa_srv_and_caa()
    {
        var reply = DnsWire.Decode(Reply(
            (DnsWire.Mx, [0, 10, .. Name("mail.example.com")]),
            (DnsWire.Txt, [5, .. "hello"u8, 3, .. "a=b"u8]),
            (DnsWire.Soa, [.. Name("ns1.example.com"), .. Name("admin.example.com"), .. Be32(2024010101), .. Be32(7200), .. Be32(3600), .. Be32(1209600), .. Be32(300)]),
            (DnsWire.Srv, [0, 10, 0, 5, 0x01, 0xBB, .. Name("sip.example.com")]),
            (DnsWire.Caa, [0, 5, .. "issue"u8, .. "letsencrypt.org"u8])));

        Assert.Equal([
            "10 mail.example.com",
            "\"hello\" \"a=b\"",
            "ns1.example.com admin.example.com 2024010101 7200 3600 1209600 300",
            "10 5 443 sip.example.com",
            "0 issue \"letsencrypt.org\""], reply.Answers.Select(a => a.Data));
        Assert.All(reply.Answers, a => Assert.Equal(("example.com", 3600u), (a.Name, a.Ttl)));
        Assert.Equal(["MX", "TXT", "SOA", "SRV", "CAA"], reply.Answers.Select(a => DnsWire.TypeName(a.Type)));
        Assert.Throws<FormatException>(() => DnsWire.Decode(Reply((DnsWire.Txt, [9, .. "short"u8]))));
    }

    [Fact]
    public async Task Dns_lookup_names_and_input_checks()
    {
        Assert.Equal("4.4.8.8.in-addr.arpa", DnsLookup.ReverseName(IPAddress.Parse("8.8.4.4")));
        Assert.Equal("1.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.0.ip6.arpa", DnsLookup.ReverseName(IPAddress.IPv6Loopback));
        await Assert.ThrowsAsync<ArgumentException>(() => DnsLookup.LookupAsync("example.com", "PTR", "127.0.0.1", ct: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => DnsLookup.LookupAsync("example.com", "BOGUS", "127.0.0.1", ct: Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => DnsLookup.LookupAsync(" ", "A", "127.0.0.1", ct: Ct));
    }

    [Fact]
    public void Whois_asks_for_the_registered_domain_and_follows_referrals()
    {
        Assert.Equal("bbc.co.uk", Whois.QueryFor("https://www.bbc.co.uk/news"));
        Assert.Equal("example.com", Whois.QueryFor("WWW.Example.COM."));
        Assert.Equal("8.8.8.8", Whois.QueryFor("8.8.8.8"));

        Assert.Equal("whois.verisign-grs.com", Whois.Referral("% IANA WHOIS server\nrefer:        whois.verisign-grs.com\n\ndomain:       COM"));
        Assert.Equal("whois.markmonitor.com", Whois.Referral("   Domain Name: EXAMPLE.COM\n   Registrar WHOIS Server: whois.markmonitor.com\n"));
        Assert.Equal("whois.ripe.net", Whois.Referral("NetRange: 1.2.3.0 - 1.2.3.255\nReferralServer:  whois://whois.ripe.net\n"));
        Assert.Null(Whois.Referral("ReferralServer:  rwhois://rwhois.example.net:4321\n"));
        Assert.Null(Whois.Referral("refer:\nwhois:\n"));

        var summary = Whois.Summarize([
            new("whois.iana.org", "domain: COM\nstatus: ACTIVE"),
            new("whois.verisign-grs.com", "Domain Name: EXAMPLE.COM\nRegistrar: Registry View\nName Server: A.IANA-SERVERS.NET\nName Server: B.IANA-SERVERS.NET"),
            new("whois.registrar.example", "Domain Name: example.com\nRegistrar: Registrar View\nDomain Status: clientTransferProhibited https://icann.org/epp\nCreation Date: 1995-08-14"),
        ], "example.com");
        // IANA's TLD record ("domain: COM", its "status: ACTIVE") says nothing about the name: left out.
        Assert.Equal([("Domain", "example.com"), ("Registrar", "Registrar View"), ("Created", "1995-08-14"), ("Status", "clientTransferProhibited"),
            ("Name servers", "A.IANA-SERVERS.NET, B.IANA-SERVERS.NET")], summary);
        // A name IANA holds itself (example.com) is answered by IANA alone, and summarised.
        Assert.Equal([("Domain", "EXAMPLE.COM"), ("Name servers", "A.IANA-SERVERS.NET")],
            Whois.Summarize([new("whois.iana.org", "domain: EXAMPLE.COM\nnserver: A.IANA-SERVERS.NET")], "example.com"));
    }

    [Fact]
    public async Task Udp_scan_tells_answering_from_closed_ports()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        var echo = Task.Run(async () =>
        {
            var r = await server.ReceiveAsync(Ct);
            await server.SendAsync(r.Buffer.Length == 0 ? [1] : r.Buffer, r.RemoteEndPoint, Ct);
        }, Ct);
        int closed;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0))) closed = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;

        var results = await HostTools.ScanUdpAsync("127.0.0.1", [port, closed], timeoutMs: 2000, ct: Ct);
        await echo;

        Assert.Equal(PortState.Open, results[0].State);
        // Closed is the ICMP "port unreachable"; the OS may drop or rate-limit those, and then it reads as no answer.
        Assert.Contains(results[1].State, new[] { PortState.Closed, PortState.NoAnswer });
        Assert.Equal([53, 67, 69, 123, 137, 161, 500, 514, 1194, 1900, 3478, 4500, 5353, 51820], HostTools.ParsePorts("common", udp: true));
        Assert.Equal("NTP", HostTools.ServiceName(123, udp: true));
        Assert.Equal(48, HostTools.UdpPayload(123).Length);
        Assert.Equal(0x26 + 2, HostTools.UdpPayload(161).Length); // SNMP length field matches the message
    }

    [Fact]
    public async Task Mtr_keeps_stats_per_hop()
    {
        var reports = 0;
        var hops = await Mtr.RunAsync("127.0.0.1", rounds: 3, intervalMs: 100, progress: new SyncProgress(() => reports++), ct: Ct);

        var hop = Assert.Single(hops); // the destination answers at TTL 1, so the path is one hop
        Assert.Equal(("127.0.0.1", 3, 3, 0.0), (hop.Address, hop.Sent, hop.Received, hop.LossPercent));
        Assert.True(hop.BestMs <= hop.AvgMs && hop.AvgMs <= hop.WorstMs);
        Assert.Equal(3, reports);
    }

    sealed class SyncProgress(Action report) : IProgress<IReadOnlyList<MtrHop>>
    {
        public void Report(IReadOnlyList<MtrHop> value) => report();
    }
}
