using System.Net;
using System.Net.NetworkInformation;
using PostFree.Core.Network;

namespace PostFree.Core.Tests;

public sealed class NetworkEngineTests
{
    // ---- addresses and subnets ----

    [Theory]
    [InlineData("192.168.1.10", "Private")]
    [InlineData("10.0.0.1", "Private")]
    [InlineData("172.20.1.1", "Private")]
    [InlineData("172.32.0.1", "Global")]
    [InlineData("169.254.3.4", "Apipa")]
    [InlineData("100.100.1.1", "Cgnat")]
    [InlineData("100.128.0.1", "Global")]
    [InlineData("127.0.0.1", "Loopback")]
    [InlineData("8.8.8.8", "Global")]
    [InlineData("::1", "Loopback")]
    [InlineData("fe80::1", "LinkLocal")]
    [InlineData("fd12:3456::1", "Ula")]
    [InlineData("2606:4700:4700::1111", "Global")]
    [InlineData("::ffff:192.168.0.1", "Private")]
    public void Scope_classification(string address, string scope) => Assert.Equal(scope, NetworkUtil.Scope(IPAddress.Parse(address)));

    [Fact]
    public void Subnet_math()
    {
        Assert.Equal("192.168.1.0", NetworkUtil.NetworkAddress(IPAddress.Parse("192.168.1.37"), 24).ToString());
        Assert.Equal("10.0.0.0/22", NetworkUtil.Cidr(IPAddress.Parse("10.0.3.200"), 22));
        Assert.Equal("2001:db8::/32", NetworkUtil.Cidr(IPAddress.Parse("2001:db8:1:2::5"), 32));
        Assert.True(NetworkUtil.PrefixContains(IPAddress.Parse("192.168.1.0"), 24, IPAddress.Parse("192.168.1.254")));
        Assert.False(NetworkUtil.PrefixContains(IPAddress.Parse("192.168.1.0"), 24, IPAddress.Parse("192.168.2.1")));
        Assert.False(NetworkUtil.PrefixContains(IPAddress.Parse("192.168.1.0"), 24, IPAddress.Parse("fe80::1")));

        Assert.Equal(["10.0.0.1", "10.0.0.2"], NetworkUtil.EnumerateHosts(IPAddress.Parse("10.0.0.0"), 30).Select(a => a.ToString()));
        Assert.Equal(254, NetworkUtil.EnumerateHosts(IPAddress.Parse("192.168.5.77"), 24).Count());
        Assert.Equal("192.168.5.254", NetworkUtil.EnumerateHosts(IPAddress.Parse("192.168.5.0"), 24).Last().ToString());
        Assert.Equal(["10.1.1.1"], NetworkUtil.EnumerateHosts(IPAddress.Parse("10.1.1.1"), 32).Select(a => a.ToString()));
        Assert.Equal(5, NetworkUtil.EnumerateHosts(IPAddress.Parse("10.0.0.0"), 8, max: 5).Count());
    }

    // ---- kind and VPN heuristics ----

    [Theory]
    [InlineData(NetworkInterfaceType.Wireless80211, "Wi-Fi", "Intel(R) Wi-Fi 6E AX211", AdapterKind.Wifi, null)]
    [InlineData(NetworkInterfaceType.Ethernet, "Ethernet", "Realtek PCIe GbE Family Controller", AdapterKind.Ethernet, null)]
    [InlineData(NetworkInterfaceType.Ethernet, "vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", AdapterKind.Virtual, null)]
    [InlineData(NetworkInterfaceType.Ethernet, "VMware Network Adapter VMnet8", "VMware Virtual Ethernet Adapter", AdapterKind.Virtual, null)]
    [InlineData(NetworkInterfaceType.Ethernet, "docker0", "", AdapterKind.Bridge, null)]
    [InlineData(NetworkInterfaceType.Ethernet, "br-3f2a", "", AdapterKind.Bridge, null)]
    [InlineData(NetworkInterfaceType.Ethernet, "virbr0", "", AdapterKind.Bridge, null)]
    [InlineData(NetworkInterfaceType.Ethernet, "veth12ab", "", AdapterKind.Virtual, null)]
    [InlineData(NetworkInterfaceType.Loopback, "lo", "", AdapterKind.Loopback, null)]
    [InlineData(NetworkInterfaceType.Unknown, "wg0", "", AdapterKind.Vpn, "WireGuard")]
    [InlineData(NetworkInterfaceType.Unknown, "Home", "WireGuard Tunnel", AdapterKind.Vpn, "WireGuard")]
    [InlineData(NetworkInterfaceType.Ethernet, "Local Area Connection 2", "TAP-Windows Adapter V9", AdapterKind.Vpn, "OpenVPN")]
    [InlineData(NetworkInterfaceType.Unknown, "tailscale0", "", AdapterKind.Vpn, "Tailscale")]
    [InlineData(NetworkInterfaceType.Ethernet, "ZeroTier One [8056c2e21c]", "ZeroTier Virtual Port", AdapterKind.Vpn, "ZeroTier")]
    [InlineData(NetworkInterfaceType.Ethernet, "Ethernet 3", "Cisco AnyConnect Secure Mobility Client Virtual Miniport Adapter", AdapterKind.Vpn, "Cisco AnyConnect")]
    [InlineData(NetworkInterfaceType.Ethernet, "Ethernet 4", "PANGP Virtual Ethernet Adapter Secure", AdapterKind.Vpn, "GlobalProtect")]
    [InlineData(NetworkInterfaceType.Ethernet, "Ethernet 5", "Fortinet SSL VPN Virtual Ethernet Adapter", AdapterKind.Vpn, "FortiClient")]
    [InlineData(NetworkInterfaceType.Unknown, "NordLynx", "NordLynx Tunnel", AdapterKind.Vpn, "NordLynx")]
    [InlineData(NetworkInterfaceType.Unknown, "utun3", "", AdapterKind.Vpn, "Tunnel")]
    [InlineData(NetworkInterfaceType.Ppp, "ppp0", "", AdapterKind.Vpn, "PPP")]
    [InlineData(NetworkInterfaceType.Tunnel, "Teredo Tunneling Pseudo-Interface", "Teredo Tunneling Pseudo-Interface", AdapterKind.Virtual, null)]
    [InlineData(NetworkInterfaceType.Tunnel, "Microsoft IP-HTTPS Platform Interface", "", AdapterKind.Virtual, null)]
    [InlineData(NetworkInterfaceType.Ppp, "Local Area Connection* 5", "WAN Miniport (PPPOE)", AdapterKind.Virtual, null)]
    [InlineData(NetworkInterfaceType.Wwanpp, "Cellular", "Qualcomm LTE", AdapterKind.Cellular, null)]
    public void Kind_and_vpn_heuristics(NetworkInterfaceType type, string name, string description, AdapterKind kind, string? vpn)
    {
        var (k, product) = NetworkInfo.Classify(type, name, description);
        Assert.Equal(kind, k);
        Assert.Equal(vpn, product);
    }

    [Fact]
    public void Windows_filter_bindings_are_not_adapters()
    {
        var windows = OperatingSystem.IsWindows();
        Assert.Equal(windows, NetworkInfo.IsWindowsFilterBinding("Ethernet-QoS Packet Scheduler-0000"));
        Assert.Equal(windows, NetworkInfo.IsWindowsFilterBinding("Wi-Fi-Fortinet NDIS 6.0 LightWeight Filter-0000"));
        Assert.Equal(windows, NetworkInfo.IsWindowsFilterBinding("vSwitch (Default Switch)-Hyper-V Virtual Switch Extension Filter-0000"));
        Assert.False(NetworkInfo.IsWindowsFilterBinding("Ethernet 2"));
        Assert.False(NetworkInfo.IsWindowsFilterBinding("vEthernet (Default Switch)"));
    }

    // ---- OS output parsers ----

    [Fact]
    public void Netsh_wlan_output_gives_ssid_and_signal_per_guid()
    {
        const string text = """

            There is 2 interfaces on the system:

                Name                   : Wi-Fi
                Description            : Intel(R) Wi-Fi 6E AX211 160MHz
                GUID                   : 1c6bb448-d834-439f-86ce-9b983041f335
                Physical address       : ac:19:8e:d1:4d:5e
                Interface type         : Primary
                State                  : connected
                SSID                   : Home Net
                BSSID                  : 9c:53:22:10:aa:01
                Network type           : Infrastructure
                Radio type             : 802.11ax
                Signal                 : 87%
                Profile                : Home Net

                Name                   : Wi-Fi 2
                Description            : USB Wi-Fi
                GUID                   : 2d7cc559-e945-4aa0-97df-0ca94152a446
                State                  : disconnected

            """;
        var w = Assert.Single(NetworkInfo.ParseNetsh(text.Replace("\n", "\r\n")));
        Assert.Equal("{1c6bb448-d834-439f-86ce-9b983041f335}", w.Key);
        Assert.Equal("Home Net", w.Ssid);
        Assert.Equal(87, w.Signal);
    }

    [Fact]
    public void Nmcli_terse_output_unescapes_colons_and_keeps_active_only()
    {
        const string text = "no:Neighbour:40:wlan0\nyes:Cafe\\: Guest:72:wlan0\nyes:Lab:55\n";
        var list = NetworkInfo.ParseNmcli(text);
        Assert.Equal(2, list.Count);
        Assert.Equal(("wlan0", "Cafe: Guest", 72), (list[0].Key, list[0].Ssid, list[0].Signal));
        Assert.Equal((null, "Lab", 55), (list[1].Key, list[1].Ssid, list[1].Signal));
    }

    [Fact]
    public void Mac_outputs_give_ssid_and_wifi_devices()
    {
        Assert.Equal("Home", NetworkInfo.ParseMacSsid("<dictionary> {\n  BSSID : 9c:53:22:10:aa:01\n  SSID : Home\n  Security : WPA2_PSK\n}"));
        Assert.Equal("Office 5G", NetworkInfo.ParseMacSsid("Current Wi-Fi Network: Office 5G\n"));
        Assert.Null(NetworkInfo.ParseMacSsid("You are not associated with an AirPort network.\n"));
        Assert.Null(NetworkInfo.ParseMacSsid("  SSID : <redacted>\n"));
        const string ports = "\nHardware Port: Ethernet\nDevice: en1\nEthernet Address: aa\n\nHardware Port: Wi-Fi\nDevice: en0\nEthernet Address: bb\n";
        Assert.Equal(["en0"], NetworkInfo.ParseMacHardwarePorts(ports));
    }

    [Fact]
    public void Vlan_ids_from_proc_ifconfig_and_names()
    {
        const string proc = "VLAN Dev name\t | VLAN ID\nName-Type: VLAN_NAME_TYPE_RAW_PLUS_VID_NO_PAD\neth0.10        | 10  | eth0\nlan20          | 20  | enp3s0\n";
        Assert.Equal(new Dictionary<string, int> { ["eth0.10"] = 10, ["lan20"] = 20 }, NetworkInfo.ParseProcVlan(proc));

        const string ifconfig = "en0: flags=8863<UP> mtu 1500\n\tether aa:bb\nvlan0: flags=8843<UP> mtu 1500\n\tether aa:bb\n\tvlan: 30 parent interface: en0\n\tstatus: active\n";
        Assert.Equal(new Dictionary<string, int> { ["vlan0"] = 30 }, NetworkInfo.ParseIfconfigVlans(ifconfig));

        Assert.Equal(10, NetworkInfo.VlanFromName("eth0.10"));
        Assert.Null(NetworkInfo.VlanFromName("eth0"));
        Assert.Null(NetworkInfo.VlanFromName("Wi-Fi 2"));
    }

    // ---- VLAN grouping ----

    static AdapterInfo Adapter(string name, AdapterKind kind, string address, int prefix, int? vlan = null, bool up = true, bool defaultRoute = false,
        string? gateway = null, string? ssid = null, bool vpn = false) =>
        new(name, name, "", kind, up, 1_000_000_000, null, 1500,
            [new IpAddressInfo(address, prefix, address.Contains(':'), NetworkUtil.Scope(IPAddress.Parse(address)), false)],
            gateway is null ? [] : [gateway], [], [], null, vlan, defaultRoute, vpn || kind == AdapterKind.Vpn, vpn || kind == AdapterKind.Vpn ? "WireGuard" : null,
            ssid, null, 0, 0);

    static NetworkSnapshot Snapshot(params AdapterInfo[] adapters) =>
        new("pc", null, adapters, [], adapters.SelectMany(a => a.Gateways).FirstOrDefault(), null, DateTimeOffset.UnixEpoch);

    static LanDevice Device(string ip, int? vlan = null) => new(ip, null, null, null, DeviceKind.Unknown, [], null, false, false, "", vlan, ["ping"], DateTimeOffset.UnixEpoch);

    [Fact]
    public void Vlan_grouping_by_tag_subnet_and_virtual_adapter()
    {
        var snapshot = Snapshot(
            Adapter("Ethernet", AdapterKind.Ethernet, "192.168.1.10", 24, defaultRoute: true, gateway: "192.168.1.1"),
            Adapter("Wi-Fi", AdapterKind.Wifi, "192.168.1.11", 24),
            Adapter("eth0.20", AdapterKind.Ethernet, "192.168.20.5", 24, vlan: 20),
            Adapter("docker0", AdapterKind.Bridge, "172.17.0.1", 16),
            Adapter("Down", AdapterKind.Ethernet, "10.9.9.9", 24, up: false),
            Adapter("lo", AdapterKind.Loopback, "127.0.0.1", 8));
        var devices = new[] { Device("192.168.1.1"), Device("192.168.1.50"), Device("192.168.1.50"), Device("192.168.20.9"), Device("10.0.0.7", vlan: 20), Device("8.8.8.8") };

        var vlans = VlanDetector.Detect(snapshot, devices, []);

        Assert.Equal(3, vlans.Count);
        Assert.Equal(new VlanInfo(20, "VLAN 20 · 192.168.20.0/24", ["eth0.20"], ["192.168.20.0/24"], 2, "802.1Q interface"), vlans[0], VlanComparer);
        Assert.Equal(new VlanInfo(null, "Untagged · 192.168.1.0/24", ["Ethernet", "Wi-Fi"], ["192.168.1.0/24"], 2, "subnet"), vlans[1], VlanComparer);
        Assert.Equal(new VlanInfo(null, "Bridge · 172.17.0.0/16", ["docker0"], ["172.17.0.0/16"], 0, "subnet"), vlans[2], VlanComparer);
    }

    [Fact]
    public void Vlan_tagged_upstream_comes_from_the_recorded_subnet()
    {
        // Wi-Fi on an SSID the access point maps to VLAN 20: the adapter itself has no tag.
        var snapshot = Snapshot(
            Adapter("Ethernet", AdapterKind.Ethernet, "192.168.0.5", 24, defaultRoute: true, gateway: "192.168.0.1"),
            Adapter("Wi-Fi", AdapterKind.Wifi, "192.168.20.6", 24));

        var vlans = VlanDetector.Detect(snapshot, [Device("192.168.20.1")], [("192.168.20.0/24", 20), ("not a subnet", 30), ("10.0.0.0/8", 0)]);

        Assert.Equal(2, vlans.Count);
        Assert.Equal(new VlanInfo(20, "VLAN 20 · 192.168.20.0/24", ["Wi-Fi"], ["192.168.20.0/24"], 1, VlanDetector.InventorySource), vlans[0], VlanComparer);
        Assert.Null(vlans[1].VlanId);
    }

    static readonly EqualityComparer<VlanInfo> VlanComparer = EqualityComparer<VlanInfo>.Create(
        (a, b) => a!.VlanId == b!.VlanId && a.Name == b.Name && a.Interfaces.SequenceEqual(b.Interfaces) && a.Subnets.SequenceEqual(b.Subnets)
            && a.DeviceCount == b.DeviceCount && a.Source == b.Source,
        v => v.Name.GetHashCode(StringComparison.Ordinal));

    // ---- troubleshooter decisions ----

    static CheckResult C(string id, CheckStatus status, string detail = "detail.") => new(id, id, status, detail, null, TimeSpan.Zero);

    static readonly CheckResult[] Healthy =
        [C("link", CheckStatus.Pass), C("address", CheckStatus.Pass), C("gateway", CheckStatus.Pass), C("dns", CheckStatus.Pass),
         C("dns-resolve", CheckStatus.Pass), C("tcp", CheckStatus.Pass), C("http", CheckStatus.Pass), C("proxy", CheckStatus.Pass),
         C("vpn", CheckStatus.Pass), C("ipv6", CheckStatus.Skipped), C("mtu", CheckStatus.Pass), C("latency", CheckStatus.Pass)];

    [Fact]
    public void Troubleshooter_healthy_only_when_finished()
    {
        Assert.Null(Troubleshooter.Diagnose(Healthy, "windows", null, finished: false));
        var v = Troubleshooter.Diagnose(Healthy, "windows", null, finished: true)!;
        Assert.True(v.Healthy);
        Assert.Empty(v.Fixes);
    }

    [Fact]
    public void Troubleshooter_dns_down_but_public_resolver_works_means_change_dns()
    {
        CheckResult[] steps = [C("link", CheckStatus.Pass), C("address", CheckStatus.Pass), C("gateway", CheckStatus.Warn),
            C("dns", CheckStatus.Fail), C("dns-public", CheckStatus.Pass)];
        var v = Troubleshooter.Diagnose(steps, "windows", "WireGuard", finished: false)!;
        Assert.False(v.Healthy);
        Assert.Contains("1.1.1.1 works", v.Diagnosis, StringComparison.Ordinal);
        Assert.Contains(v.Fixes, f => f.Contains("ipconfig /flushdns", StringComparison.Ordinal));
        Assert.Contains(v.Fixes, f => f.Contains("Disconnect WireGuard", StringComparison.Ordinal));

        var mac = Troubleshooter.Diagnose(steps, "macos", null, finished: false)!;
        Assert.Contains(mac.Fixes, f => f.Contains("sudo killall -HUP mDNSResponder", StringComparison.Ordinal));
        Assert.Contains(Troubleshooter.Diagnose(steps, "linux", null, false)!.Fixes, f => f.Contains("resolvectl flush-caches", StringComparison.Ordinal));
    }

    [Fact]
    public void Troubleshooter_keeps_digging_until_the_layer_explains_it()
    {
        List<CheckResult> steps = [C("link", CheckStatus.Pass), C("address", CheckStatus.Pass), C("gateway", CheckStatus.Pass),
            C("dns", CheckStatus.Fail), C("dns-public", CheckStatus.Fail), C("dns-resolve", CheckStatus.Fail)];
        Assert.Null(Troubleshooter.Diagnose(steps, "linux", null, finished: false));

        var down = Troubleshooter.Diagnose([.. steps, C("tcp", CheckStatus.Fail)], "linux", null, false)!;
        Assert.Contains("internet connection itself is down", down.Diagnosis, StringComparison.Ordinal);

        var blocked = Troubleshooter.Diagnose([.. steps, C("tcp", CheckStatus.Pass)], "linux", null, false)!;
        Assert.Contains("every DNS server fails", blocked.Diagnosis, StringComparison.Ordinal);

        // Web failing waits for the proxy layer.
        List<CheckResult> web = [.. Healthy[..6], C("http", CheckStatus.Fail)];
        Assert.Null(Troubleshooter.Diagnose(web, "windows", null, false));
        Assert.Contains("proxy", Troubleshooter.Diagnose([.. web, C("proxy", CheckStatus.Fail)], "windows", null, false)!.Diagnosis, StringComparison.Ordinal);
    }

    [Fact]
    public void Troubleshooter_stops_at_the_first_broken_layer()
    {
        var apipa = Troubleshooter.Diagnose([C("link", CheckStatus.Pass), C("address", CheckStatus.Fail, "Wi-Fi has a self-assigned address.")], "macos", null, false)!;
        Assert.Contains("DHCP", apipa.Diagnosis, StringComparison.Ordinal);
        Assert.Contains(apipa.Fixes, f => f.Contains("sudo ipconfig set en0 DHCP", StringComparison.Ordinal));

        var link = Troubleshooter.Diagnose([C("link", CheckStatus.Fail)], "windows", null, false)!;
        Assert.Contains(link.Fixes, f => f.Contains("cable", StringComparison.Ordinal));

        var captive = Troubleshooter.Diagnose([.. Healthy[..6], C("captive", CheckStatus.Fail)], "linux", null, false)!;
        Assert.Contains("captive portal", captive.Diagnosis, StringComparison.Ordinal);
        Assert.Contains(captive.Fixes, f => f.Contains("neverssl.com", StringComparison.Ordinal));

        CheckResult[] ipv6 = [.. Healthy.Where(c => c.Id != "ipv6"), C("ipv6", CheckStatus.Warn)];
        Assert.Null(Troubleshooter.Diagnose(ipv6, "windows", null, finished: false));
        Assert.Contains("IPv6 is broken", Troubleshooter.Diagnose(ipv6, "windows", null, finished: true)!.Diagnosis, StringComparison.Ordinal);
    }

    [Fact]
    public void Connectivity_summary_sentence()
    {
        var snapshot = Snapshot(
            Adapter("Wi-Fi", AdapterKind.Wifi, "192.168.1.11", 24, gateway: "192.168.1.1", ssid: "Home"),
            Adapter("wg0", AdapterKind.Vpn, "10.6.0.2", 32, defaultRoute: true));
        CheckResult[] checks = [C("adapter", CheckStatus.Pass), C("tcp", CheckStatus.Pass), C("http", CheckStatus.Pass)];
        Assert.Equal("Online through Wi-Fi \"Home\" (VPN: WireGuard) · 18 ms, 0% loss",
            ConnectivityCheck.Summarize(snapshot, checks, new NetworkProbes.LatencyStats(18.2, 1, 0), captive: false));
        Assert.StartsWith("Offline: ", ConnectivityCheck.Summarize(snapshot, [C("adapter", CheckStatus.Fail, "No network adapter is connected.")], new(null, null, 0), false), StringComparison.Ordinal);
    }

    // ---- DNS wire format ----

    [Fact]
    public void Dns_query_encoding()
    {
        byte[] expected = [0x12, 0x34, 0x01, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0,
            7, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e', 3, (byte)'c', (byte)'o', (byte)'m', 0,
            0x00, 0x1C, 0x00, 0x01];
        Assert.Equal(expected, DnsWire.EncodeQuery(0x1234, "example.com.", DnsWire.Aaaa));
        Assert.Throws<ArgumentException>(() => DnsWire.EncodeQuery(1, "a..b", DnsWire.A));
    }

    // A reply for www.example.com A: a CNAME whose owner points at the question and whose target ("cdn" + pointer to
    // "example.com") is itself pointed at by the A record's owner.
    static readonly byte[] Reply =
    [
        0x12, 0x34, 0x81, 0x80, 0x00, 0x01, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00,
        3, (byte)'w', (byte)'w', (byte)'w', 7, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e', 3, (byte)'c', (byte)'o', (byte)'m', 0,
        0x00, 0x01, 0x00, 0x01,
        0xC0, 0x0C, 0x00, 0x05, 0x00, 0x01, 0x00, 0x00, 0x0E, 0x10, 0x00, 0x06, 3, (byte)'c', (byte)'d', (byte)'n', 0xC0, 0x10,
        0xC0, 0x2D, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x3C, 0x00, 0x04, 93, 184, 216, 34,
    ];

    [Fact]
    public void Dns_reply_decoding_follows_compression_pointers()
    {
        var r = DnsWire.Decode(Reply);
        Assert.Equal(0x1234, r.Id);
        Assert.Equal(0, r.Rcode);
        Assert.False(r.Truncated);
        Assert.Equal(
            [new DnsWire.Record("www.example.com", DnsWire.Cname, 3600, "cdn.example.com"), new DnsWire.Record("cdn.example.com", DnsWire.A, 60, "93.184.216.34")],
            r.Answers);

        var nx = (byte[])Reply.Clone();
        nx[3] = 0x83;
        Assert.Equal(3, DnsWire.Decode(nx).Rcode);

        byte[] loop = [.. Reply[..12], 0xC0, 0x0C];
        Assert.Throws<FormatException>(() => DnsWire.Decode(loop));
        Assert.Throws<FormatException>(() => DnsWire.Decode(Reply[..40]));
    }

    // ---- live ----

    [Fact]
    public async Task Snapshot_on_this_machine_does_not_throw()
    {
        var s = await NetworkInfo.SnapshotAsync(TestContext.Current.CancellationToken);
        Assert.False(string.IsNullOrEmpty(s.HostName));
        Assert.All(s.Adapters, a => Assert.All(a.Addresses, x => Assert.InRange(x.PrefixLength, 0, 128)));
        var vlans = await VlanDetector.DetectAsync(s, null, ct: TestContext.Current.CancellationToken);
        Assert.NotNull(vlans);
    }

    [Fact(Explicit = true)]
    public async Task Connectivity_check_against_the_internet()
    {
        var seen = new List<CheckResult>();
        var report = await ConnectivityCheck.RunAsync(null, new SyncProgress<CheckResult>(seen.Add), TestContext.Current.CancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine(report.Summary);
        foreach (var c in report.Checks) TestContext.Current.TestOutputHelper?.WriteLine($"{c.Status} {c.Id}: {c.Detail} ({c.Elapsed.TotalMilliseconds:0} ms)");
        Assert.Equal(report.Checks.Count, seen.Count);
        Assert.NotNull(report.PublicIPv4);
    }

    [Fact(Explicit = true)]
    public async Task Troubleshooter_dns_probe_and_traceroute_against_the_internet()
    {
        var ct = TestContext.Current.CancellationToken;
        var t = await Troubleshooter.RunAsync(null, ct);
        TestContext.Current.TestOutputHelper?.WriteLine($"{t.Diagnosis} [{string.Join(" | ", t.Fixes)}]");

        var dns = await DnsProbe.BenchmarkAsync("example.com", includePublic: true, ct);
        foreach (var d in dns) TestContext.Current.TestOutputHelper?.WriteLine($"{d.Label} {d.Server}: {d.Milliseconds} ms {string.Join(",", d.Answers)} {d.Error}");
        Assert.Contains(dns, d => d.Label == "Cloudflare" && d.Answers.Count > 0);

        var hops = await Traceroute.RunAsync("1.1.1.1", 20, 1000, null, ct);
        foreach (var h in hops) TestContext.Current.TestOutputHelper?.WriteLine($"{h.Ttl} {h.Address} {h.HostName} {h.RttMs}");
        Assert.Equal("1.1.1.1", hops[^1].Address);
    }

    sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) { lock (this) report(value); }
    }
}
