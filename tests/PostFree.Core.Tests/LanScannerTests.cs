using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PostFree.Core.Network;

namespace PostFree.Core.Tests;

public sealed class LanScannerTests
{
    static uint Ip(string s) => LanUtil.TryParseIp(s, out var v) ? v : throw new ArgumentException(s);

    static (string, string)[] Arp(string text) => [.. LanUtil.ParseArp(text).Select(e => (LanUtil.Format(e.Ip), e.Mac)).Distinct()];

    // ---- ARP ----

    [Fact]
    public void Arp_windows_output_keeps_unicast_entries()
    {
        const string text = "\r\nInterface: 192.168.1.10 --- 0x7\r\n" +
            "  Internet Address      Physical Address      Type\r\n" +
            "  192.168.1.1           a4-2b-b0-12-34-56     dynamic   \r\n" +
            "  192.168.1.23          3c-22-fb-01-02-03     dynamic   \r\n" +
            "  192.168.1.255         ff-ff-ff-ff-ff-ff     static    \r\n" +
            "  224.0.0.22            01-00-5e-00-00-16     static    \r\n" +
            "  239.255.255.250       01-00-5e-7f-ff-fa     static    \r\n";
        Assert.Equal([("192.168.1.1", "A4:2B:B0:12:34:56"), ("192.168.1.23", "3C:22:FB:01:02:03")], Arp(text));
    }

    [Fact]
    public void Arp_linux_proc_and_ip_neigh_skip_incomplete_entries()
    {
        const string text = """
            IP address       HW type     Flags       HW address            Mask     Device
            192.168.1.1      0x1         0x2         a4:2b:b0:12:34:56     *        eth0
            192.168.1.7      0x1         0x0         00:00:00:00:00:00     *        eth0
            192.168.1.40     0x1         0x2         b8:27:eb:aa:bb:cc     *        wlan0

            192.168.1.40 dev wlan0 lladdr b8:27:eb:aa:bb:cc REACHABLE
            192.168.1.9 dev eth0  FAILED
            192.168.1.12 dev eth0 INCOMPLETE
            192.168.1.60 dev eth0 lladdr 00:11:32:0a:0b:0c STALE
            fe80::1 dev eth0 lladdr a4:2b:b0:12:34:56 router STALE
            """;
        Assert.Equal([("192.168.1.1", "A4:2B:B0:12:34:56"), ("192.168.1.40", "B8:27:EB:AA:BB:CC"), ("192.168.1.60", "00:11:32:0A:0B:0C")], Arp(text));
    }

    [Fact]
    public void Arp_macos_output_pads_short_octets_and_skips_incomplete()
    {
        const string text = """
            ? (192.168.1.1) at a4:2b:b0:12:34:56 on en0 ifscope [ethernet]
            ? (192.168.1.5) at (incomplete) on en0 ifscope [ethernet]
            iphone.lan (192.168.1.23) at 3c:22:fb:1:2:3 on en0 ifscope [ethernet]
            ? (192.168.1.255) at ff:ff:ff:ff:ff:ff on en0 ifscope [ethernet]
            ? (224.0.0.251) at 1:0:5e:0:0:fb on en0 ifscope permanent [ethernet]
            """;
        Assert.Equal([("192.168.1.1", "A4:2B:B0:12:34:56"), ("192.168.1.23", "3C:22:FB:01:02:03")], Arp(text));
    }

    // ---- targets ----

    [Theory]
    [InlineData("192.168.1.0/24", "192.168.1.1", "192.168.1.254")]
    [InlineData("10.0.0.0/22", "10.0.0.1", "10.0.3.254")]
    [InlineData("10.0.0.7/31", "10.0.0.6", "10.0.0.7")]
    [InlineData("127.0.0.1/32", "127.0.0.1", "127.0.0.1")]
    [InlineData("192.168.1.10-192.168.1.50", "192.168.1.10", "192.168.1.50")]
    [InlineData(" 192.168.1.10 - 50 ", "192.168.1.10", "192.168.1.50")]
    [InlineData("172.16.0.9", "172.16.0.9", "172.16.0.9")]
    [InlineData("10.0.0.0/20", "10.0.0.1", "10.0.15.254")] // 4094 hosts: under the limit
    public void Targets_expand_cidr_ranges_and_single_addresses(string spec, string first, string last) =>
        Assert.Equal((Ip(first), Ip(last)), LanUtil.ParseTarget(spec));

    [Theory]
    [InlineData("10.0.0.0/19")]
    [InlineData("10.0.0.0/8")]
    [InlineData("10.0.0.1-10.0.20.1")]
    [InlineData("192.168.1.50-10")]
    [InlineData("1.2.3.4/33")]
    [InlineData("0x1")]
    [InlineData("printer.local")]
    public void Targets_over_4096_hosts_or_malformed_are_refused(string spec) =>
        Assert.Throws<ArgumentException>(() => LanUtil.ParseTarget(spec));

    [Fact]
    public void Default_targets_are_capped_around_this_machine()
    {
        Assert.Equal((Ip("10.0.3.100"), Ip("10.0.7.99")), LanUtil.CapAround(Ip("10.0.5.100"), 16, 1024));
        Assert.Equal((Ip("10.0.0.1"), Ip("10.0.4.0")), LanUtil.CapAround(Ip("10.0.0.5"), 16, 1024)); // clamped at the start
        Assert.Equal((Ip("10.0.251.255"), Ip("10.0.255.254")), LanUtil.CapAround(Ip("10.0.255.250"), 16, 1024)); // and at the end
        Assert.Equal((Ip("192.168.1.1"), Ip("192.168.1.254")), LanUtil.CapAround(Ip("192.168.1.77"), 24, 1024));

        var adapter = new LanUtil.LocalAdapter("eth0", Ip("10.1.2.3"), 16, null, []);
        var targets = LanScanner.Targets(new LanScanOptions(MaxHosts: 100), [adapter]);
        Assert.Equal(100, targets.Length);
        Assert.Contains(Ip("10.1.2.3"), targets);
        Assert.Equal([Ip("192.168.1.1"), Ip("192.168.1.2"), Ip("192.168.1.3")],
            LanScanner.Targets(new LanScanOptions(Subnets: ["192.168.1.0/30", "192.168.1.1-3"]), [adapter])); // merged, sorted
    }

    [Fact]
    public async Task Scan_refuses_a_huge_subnet_and_honours_cancellation()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => LanScanner.ScanAsync(new LanScanOptions(Subnets: ["10.0.0.0/16"]), ct: TestContext.Current.CancellationToken));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LanScanner.ScanAsync(new LanScanOptions(Subnets: ["127.0.0.1"]), ct: cts.Token));
    }

    // ---- OUI ----

    [Fact]
    public void Oui_lookup_takes_any_notation_and_flags_randomized_macs()
    {
        Assert.Equal("Raspberry Pi", OuiVendors.Lookup("B8:27:EB:12:34:56"));
        Assert.Equal("Raspberry Pi", OuiVendors.Lookup("b8-27-eb-12-34-56"));
        Assert.Equal("Raspberry Pi", OuiVendors.Lookup("b827.eb12.3456"));
        Assert.Equal("Raspberry Pi", OuiVendors.Lookup("b827eb123456"));
        Assert.Equal("VMware", OuiVendors.Lookup("0:c:29:aa:bb:cc"));
        Assert.Equal("Synology", OuiVendors.Lookup("00:11:32:0A:0B:0C"));
        Assert.Equal(OuiVendors.Randomized, OuiVendors.Lookup("DA:A1:19:00:00:01")); // 0x02 bit set
        Assert.Equal(OuiVendors.Randomized, OuiVendors.Lookup("3e:22:fb:01:02:03"));
        Assert.Null(OuiVendors.Lookup("00:00:01:00:00:00"));
        Assert.Null(OuiVendors.Lookup(null));
        Assert.Null(OuiVendors.Lookup("not a mac"));
    }

    // ---- classifier ----

    static LanDevice Dev(string? host = null, string? vendor = null, int[]? ports = null, string[]? services = null, bool gateway = false, bool self = false) =>
        new("192.168.1.50", null, vendor, host, DeviceKind.Unknown, ports ?? [], null, gateway, self, "eth0", null, [], DateTimeOffset.UnixEpoch)
        {
            Services = services ?? [],
        };

    [Fact]
    public void Classifier_rules()
    {
        Assert.Equal(DeviceKind.ThisComputer, DeviceClassifier.Classify(Dev("router", self: true)));
        Assert.Equal(DeviceKind.Router, DeviceClassifier.Classify(Dev("Johns-iPhone", gateway: true)));

        Assert.Equal(DeviceKind.Phone, DeviceClassifier.Classify(Dev("Johns-iPhone.lan")));
        Assert.Equal(DeviceKind.Tablet, DeviceClassifier.Classify(Dev("Galaxy-Tab-S7")));
        Assert.Equal(DeviceKind.Computer, DeviceClassifier.Classify(Dev("DESKTOP-AB12CD")));
        Assert.Equal(DeviceKind.Printer, DeviceClassifier.Classify(Dev("BRN3C2AF4123456")));
        Assert.Equal(DeviceKind.Camera, DeviceClassifier.Classify(Dev("front-door-ipcam")));
        Assert.Equal(DeviceKind.Tv, DeviceClassifier.Classify(Dev("Living-Room-TV")));
        Assert.Equal(DeviceKind.Speaker, DeviceClassifier.Classify(Dev("Sonos-Kitchen")));
        Assert.Equal(DeviceKind.Nas, DeviceClassifier.Classify(Dev("DiskStation")));
        Assert.Equal(DeviceKind.Iot, DeviceClassifier.Classify(Dev("esp_8a1b2c")));
        Assert.Equal(DeviceKind.Server, DeviceClassifier.Classify(Dev("raspberrypi")));
        Assert.Equal(DeviceKind.GameConsole, DeviceClassifier.Classify(Dev("Switch", vendor: "Nintendo")));
        Assert.Equal(DeviceKind.NetworkGear, DeviceClassifier.Classify(Dev("core-switch", vendor: "Cisco")));

        Assert.Equal(DeviceKind.Printer, DeviceClassifier.Classify(Dev(ports: [80, 9100])));
        Assert.Equal(DeviceKind.Camera, DeviceClassifier.Classify(Dev(ports: [80, 554])));
        Assert.Equal(DeviceKind.Nas, DeviceClassifier.Classify(Dev(ports: [139, 445, 5000])));
        Assert.Equal(DeviceKind.Computer, DeviceClassifier.Classify(Dev(ports: [3389])));
        Assert.Equal(DeviceKind.Phone, DeviceClassifier.Classify(Dev(ports: [62078])));
        Assert.Equal(DeviceKind.Tv, DeviceClassifier.Classify(Dev(ports: [8008, 8009])));
        Assert.Equal(DeviceKind.Iot, DeviceClassifier.Classify(Dev(ports: [1883])));
        Assert.Equal(DeviceKind.NetworkGear, DeviceClassifier.Classify(Dev(ports: [53, 80])));

        Assert.Equal(DeviceKind.Speaker, DeviceClassifier.Classify(Dev(services: ["_googlecast._tcp", "Google Nest Mini"])));
        Assert.Equal(DeviceKind.Tv, DeviceClassifier.Classify(Dev(services: ["_googlecast._tcp", "Chromecast"])));
        Assert.Equal(DeviceKind.Printer, DeviceClassifier.Classify(Dev(services: ["_ipp._tcp"], vendor: "HP")));
        Assert.Equal(DeviceKind.Computer, DeviceClassifier.Classify(Dev(services: ["_device-info._tcp", "MacBookPro18,1", "_airplay._tcp"])));
        Assert.Equal(DeviceKind.Speaker, DeviceClassifier.Classify(Dev(services: ["urn:schemas-upnp-org:device:ZonePlayer:1"])));

        Assert.Equal(DeviceKind.Iot, DeviceClassifier.Classify(Dev(vendor: "Espressif", ports: [80])));
        Assert.Equal(DeviceKind.Camera, DeviceClassifier.Classify(Dev(vendor: "Hikvision")));
        Assert.Equal(DeviceKind.Unknown, DeviceClassifier.Classify(Dev(vendor: "Apple")));
        Assert.Equal(DeviceKind.Computer, DeviceClassifier.Classify(Dev(vendor: "Apple", ports: [445])));
    }

    // ---- NetBIOS ----

    [Fact]
    public void NetBios_status_query_and_response()
    {
        var wildcard = "20434B" + string.Concat(Enumerable.Repeat("41", 30)) + "00";
        Assert.Equal(Convert.FromHexString("123400000001000000000000" + wildcard + "00210001"), LanNames.EncodeNetBiosQuery(0x1234));

        List<byte> r = [.. Convert.FromHexString("123484000000000100000000" + wildcard + "0021000100000000003D03")];
        void Name(string name, byte suffix, string flags)
        {
            r.AddRange(Encoding.ASCII.GetBytes(name.PadRight(15)));
            r.Add(suffix);
            r.AddRange(Convert.FromHexString(flags));
        }
        Name("WORKGROUP", 0x00, "8400"); // group: skipped
        Name("DESKTOP-AB12", 0x00, "0400");
        Name("DESKTOP-AB12", 0x20, "0400");
        r.AddRange(Convert.FromHexString("001122334455"));
        Assert.Equal(("DESKTOP-AB12", "00:11:22:33:44:55"), LanNames.DecodeNetBiosStatus(r.ToArray()));
        Assert.Equal((null, null), LanNames.DecodeNetBiosStatus(r.ToArray().AsSpan(0, 60))); // truncated
    }

    // ---- mDNS ----

    // A legacy-unicast style answer with compression: PTR _ipp._tcp.local → Office._ipp._tcp.local, SRV → printer.local:631,
    // TXT model=X1, A printer.local → 192.168.1.10.
    const string MdnsResponse =
        "000084000000000100000003" +
        "045F697070045F746370056C6F63616C00" + "000C0001000011940009" + "064F6666696365C00C" +
        "C02700218001000000780010" + "000000000277077072696E746572C016" +
        "C02700108001000011940009" + "086D6F64656C3D5831" +
        "C04200018001000000780004" + "C0A8010A";

    [Fact]
    public void Mdns_query_encoding_and_response_decoding()
    {
        Assert.Equal(Convert.FromHexString("000000000001000000000000" + "055F68747470045F746370056C6F63616C00" + "000C0001"),
            MdnsWire.EncodeQuery(["_http._tcp.local"]));

        var records = MdnsWire.Decode(Convert.FromHexString(MdnsResponse));
        Assert.Equal(4, records.Count);
        Assert.Equal(("_ipp._tcp.local", MdnsWire.Ptr, "Office._ipp._tcp.local"), (records[0].Name, records[0].Type, records[0].Target));
        Assert.Equal(("Office._ipp._tcp.local", MdnsWire.Srv, "printer.local", (ushort)631), (records[1].Name, records[1].Type, records[1].Target, records[1].Port));
        Assert.Equal(["model=X1"], records[2].Text);
        Assert.Equal(("printer.local", Ip("192.168.1.10")), (records[3].Name, records[3].Address));

        Dictionary<uint, NameInfo> map = [];
        LanNames.ApplyMdns(map, Ip("192.168.1.10"), records);
        var info = Assert.Single(map).Value;
        Assert.Equal("printer", info.Host);
        Assert.Equal("Office", info.Friendly);
        Assert.Equal(["_ipp._tcp", "X1"], info.Services);
        Assert.Equal(DeviceKind.Printer, DeviceClassifier.Classify(Dev(info.Host, services: [.. info.Services])));

        Assert.Equal(2, MdnsWire.Decode(Convert.FromHexString(MdnsResponse)[..76]).Count); // a truncated tail is dropped quietly
        Assert.Empty(MdnsWire.Decode(Convert.FromHexString("000084000000000100000000" + "C00C"))); // a name pointing at itself
    }

    // ---- SSDP ----

    [Fact]
    public void Ssdp_reply_and_description_parsing()
    {
        const string reply = "HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=1800\r\nEXT:\r\n" +
            "LOCATION: http://192.168.1.50:1400/xml/device_description.xml\r\n" +
            "SERVER: Linux UPnP/1.0 Sonos/70.3-35220 (ZPS1)\r\n" +
            "ST: urn:schemas-upnp-org:device:ZonePlayer:1\r\nUSN: uuid:RINCON_1::urn:schemas-upnp-org:device:ZonePlayer:1\r\n\r\n";
        Assert.Equal(new LanNames.SsdpReply("http://192.168.1.50:1400/xml/device_description.xml", "Linux UPnP/1.0 Sonos/70.3-35220 (ZPS1)",
            "urn:schemas-upnp-org:device:ZonePlayer:1"), LanNames.ParseSsdp(reply));
        Assert.Equal("upnp:rootdevice", LanNames.ParseSsdp("NOTIFY * HTTP/1.1\r\nnt: upnp:rootdevice\r\n\r\n")?.St);
        Assert.Null(LanNames.ParseSsdp("garbage"));

        const string xml = "<?xml version=\"1.0\"?><root xmlns=\"urn:schemas-upnp-org:device-1-0\"><device>" +
            "<friendlyName> Living Room &amp; Kitchen </friendlyName><manufacturer>Sonos, Inc.</manufacturer><modelName>Sonos One</modelName>" +
            "</device></root>";
        Assert.Equal(("Living Room & Kitchen", "Sonos One", "Sonos, Inc."), LanNames.ParseDescription(xml));
        Assert.Equal((null, null, null), LanNames.ParseDescription("<root/>"));
    }

    // ---- map ----

    static NetworkSnapshot Snapshot() => new("me", null,
    [
        new AdapterInfo("1", "Wi-Fi", "Wireless", AdapterKind.Wifi, true, 0, "11:22:33:44:55:66", 1500,
            [new IpAddressInfo("192.168.1.10", 24, false, "Private", true), new IpAddressInfo("fe80::1", 64, true, "LinkLocal", false)],
            ["192.168.1.1"], ["192.168.1.1"], [], null, null, true, false, null, "Home", 80, 0, 0),
        new AdapterInfo("2", "vEthernet", "Hyper-V", AdapterKind.Virtual, true, 0, null, null,
            [new IpAddressInfo("172.20.0.1", 20, false, "Private", false)], [], [], [], null, null, false, false, null, null, null, 0, 0),
    ], ["192.168.1.1"], "192.168.1.1", null, DateTimeOffset.UnixEpoch);

    static LanDevice Device(string ip, string? mac, string? host, string? vendor, DeviceKind kind, bool gateway = false, bool self = false) =>
        new(ip, mac, vendor, host, kind, [], 1.5, gateway, self, "Wi-Fi", null, ["ping"], DateTimeOffset.UnixEpoch);

    static List<LanDevice> Devices(string phoneIp = "192.168.1.23") =>
    [
        Device("192.168.1.1", "A4:2B:B0:12:34:56", null, "TP-Link", DeviceKind.Router, gateway: true),
        Device("192.168.1.10", "11:22:33:44:55:66", "me.lan", null, DeviceKind.ThisComputer, self: true),
        Device(phoneIp, "3E:22:FB:01:02:03", "Johns-iPhone.lan", OuiVendors.Randomized, DeviceKind.Phone),
        Device("192.168.1.40", null, null, "Brother", DeviceKind.Printer),
    ];

    [Fact]
    public void Map_links_internet_hops_router_segment_and_devices_with_stable_ids()
    {
        TraceHop[] hops = [new(1, "192.168.1.1", null, 1, false), new(2, "10.20.0.1", "isp-gw.example.net", 8, false), new(3, null, null, null, true), new(4, "203.0.113.9", null, 12, false)];
        var map = NetworkMapBuilder.Build(Snapshot(), Devices(), hops);

        Assert.Equal(["internet", "hop:10.20.0.1", "hop:203.0.113.9", "router:192.168.1.1", "seg:192.168.1.0/24",
            "dev:11:22:33:44:55:66", "dev:3E:22:FB:01:02:03", "dev:192.168.1.40"], map.Nodes.Select(n => n.Id));
        Assert.Equal([MapNodeKind.Internet, MapNodeKind.Hop, MapNodeKind.Hop, MapNodeKind.Router, MapNodeKind.Segment,
            MapNodeKind.ThisComputer, MapNodeKind.Device, MapNodeKind.Device], map.Nodes.Select(n => n.Kind));
        Assert.Equal(["Internet", "isp-gw", "203.0.113.9", "TP-Link router", "192.168.1.0/24", "me", "Johns-iPhone", "Brother"], map.Nodes.Select(n => n.Label));
        Assert.Equal([
            new MapEdge("router:192.168.1.1", "hop:10.20.0.1", null), new MapEdge("hop:10.20.0.1", "hop:203.0.113.9", null),
            new MapEdge("hop:203.0.113.9", "internet", null), new MapEdge("router:192.168.1.1", "seg:192.168.1.0/24", "Wi-Fi"),
            new MapEdge("seg:192.168.1.0/24", "dev:11:22:33:44:55:66", null), new MapEdge("seg:192.168.1.0/24", "dev:3E:22:FB:01:02:03", null),
            new MapEdge("seg:192.168.1.0/24", "dev:192.168.1.40", null)], map.Edges);
        Assert.All(map.Nodes.Where(n => n.Kind is MapNodeKind.Device or MapNodeKind.ThisComputer or MapNodeKind.Router), n => Assert.Equal("seg:192.168.1.0/24", n.Group));
        Assert.DoesNotContain(map.Nodes, n => n.Id.Contains("172.20", StringComparison.Ordinal)); // empty segments are left out

        var printer = map.Nodes.Single(n => n.Id == "dev:192.168.1.40");
        Assert.Equal(DeviceKind.Printer, printer.Device);
        Assert.Equal(("192.168.1.40", 1.5), (printer.Address, printer.RttMs));
        Assert.Equal(("203.0.113.9", 12.0), (map.Nodes.Single(n => n.Id == "hop:203.0.113.9").Address, map.Nodes.Single(n => n.Id == "hop:203.0.113.9").RttMs));
        Assert.Equal("IP 192.168.1.40\nVendor Brother\nKind Printer\nRTT 1.5 ms\nAdapter Wi-Fi", printer.Detail);

        // The phone got a new address: same id, so the view keeps its position.
        var rescan = NetworkMapBuilder.Build(Snapshot(), Devices(phoneIp: "192.168.1.77"));
        Assert.Contains(rescan.Nodes, n => n.Id == "dev:3E:22:FB:01:02:03" && n.Detail!.Contains("192.168.1.77", StringComparison.Ordinal));
        Assert.Contains(new MapEdge("router:192.168.1.1", "internet", null), rescan.Edges); // no hops: router straight to the Internet
    }

    [Fact]
    public void Map_uses_vlans_as_segments_when_given()
    {
        VlanInfo[] vlans = [new(null, "Untagged", ["Wi-Fi"], ["192.168.1.0/24"], 3, "subnet"), new(20, "Cameras", ["eth0.20"], ["192.168.20.0/24"], 1, "802.1Q interface")];
        var devices = Devices();
        devices.Add(Device("192.168.20.5", null, "cam1", "Hikvision", DeviceKind.Camera) with { Interface = "eth0.20" });
        var map = NetworkMapBuilder.Build(Snapshot(), devices, vlans: vlans);

        var cam = map.Nodes.Single(n => n.Id == "dev:192.168.20.5");
        Assert.Equal("vlan:20", cam.Group);
        Assert.Equal("VLAN 20 · Cameras", map.Nodes.Single(n => n.Id == "vlan:20").Label);
        Assert.Contains(new MapEdge("vlan:20", "dev:192.168.20.5", null), map.Edges);
        Assert.Contains(new MapEdge("router:192.168.1.1", "seg:192.168.1.0/24", "Wi-Fi"), map.Edges);
    }

    // ---- live ----

    sealed class Collect : IProgress<LanScanProgress>
    {
        public ConcurrentQueue<LanScanProgress> Items { get; } = new();
        public void Report(LanScanProgress value) => Items.Enqueue(value);
    }

    [Fact]
    public async Task Localhost_scan_finds_the_host_and_its_open_port()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var progress = new Collect();

        var devices = await LanScanner.ScanAsync(new LanScanOptions(Subnets: ["127.0.0.1/32"], Ports: [port], ResolveNames: false, UseMdns: false, UseSsdp: false, TimeoutMs: 1000),
            progress, TestContext.Current.CancellationToken);

        var d = Assert.Single(devices);
        Assert.Equal("127.0.0.1", d.IpAddress);
        Assert.Equal([port], d.OpenPorts);
        Assert.Contains(d.Sources, s => s is "ping" or "port");
        Assert.Contains(progress.Items, p => p.Device?.IpAddress == "127.0.0.1");
        Assert.Equal((1, 1), (progress.Items.Last().Scanned, progress.Items.Last().Total));
    }

    [Fact(Explicit = true)]
    public async Task Real_lan_scan()
    {
        var output = TestContext.Current.TestOutputHelper;
        foreach (var (subnet, iface) in LanScanner.LocalSubnets()) output?.WriteLine($"subnet {subnet} on {iface}");
        var started = DateTime.UtcNow;
        var devices = await LanScanner.ScanAsync(new LanScanOptions(), ct: TestContext.Current.CancellationToken);
        output?.WriteLine($"{devices.Count} devices in {(DateTime.UtcNow - started).TotalSeconds:0.0} s");
        foreach (var d in devices)
            output?.WriteLine($"{d.IpAddress,-15} {d.Mac,-17} {d.Kind,-12} {d.HostName} | {d.Vendor} | ports {string.Join(',', d.OpenPorts)} | {string.Join(',', d.Sources)} | {string.Join("; ", d.Services)}");
        Assert.Contains(devices, d => d.IsSelf);
    }

    [Fact]
    public void A_default_scan_skips_gateway_less_virtual_switches_when_a_real_lan_exists()
    {
        static uint Ip(string s) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(System.Net.IPAddress.Parse(s).GetAddressBytes());
        var lan = new LanUtil.LocalAdapter("Wi-Fi", Ip("192.168.1.20"), 24, null, [Ip("192.168.1.1")]);
        var hyperV = new LanUtil.LocalAdapter("vEthernet (WSL)", Ip("172.20.16.1"), 20, null, []);

        var targets = LanScanner.Targets(new LanScanOptions(), [hyperV, lan]);
        Assert.Equal(254, targets.Length); // network and broadcast addresses left out
        Assert.All(targets, ip => Assert.Equal(Ip("192.168.1.0"), ip & 0xFFFFFF00));
        // No adapter with a gateway: everything is scanned.
        Assert.True(LanScanner.Targets(new LanScanOptions(), [hyperV]).Length > 1000);
        // Routed networks (other VLANs from the inventory) come on top of the default ones.
        var also = LanScanner.Targets(new LanScanOptions(AlsoScan: ["192.168.30.0/24", "10.9.9.9"]), [hyperV, lan]);
        Assert.Equal(254 + 254 + 1, also.Length);
        Assert.Contains(Ip("192.168.30.77"), also);
    }

    [Fact]
    public void Map_puts_routed_devices_in_a_segment_per_24_under_the_router()
    {
        LanDevice Routed(string ip) => Device(ip, null, null, null, DeviceKind.Unknown) with { Interface = "" };
        var map = NetworkMapBuilder.Build(Snapshot(), [.. Devices(), Routed("192.168.30.5"), Routed("192.168.30.9"), Routed("10.0.7.1")]);

        Assert.Equal(["10.0.7.0/24 · routed", "192.168.30.0/24 · routed"], // by address
            map.Nodes.Where(n => n.Id.StartsWith("seg:routed:", StringComparison.Ordinal)).Select(n => n.Label));
        Assert.Contains(new MapEdge("router:192.168.1.1", "seg:routed:192.168.30.0/24", null), map.Edges);
        Assert.Equal(2, map.Edges.Count(e => e.From == "seg:routed:192.168.30.0/24"));
    }
}
