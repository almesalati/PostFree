namespace PostFree.Core.Network;

// The network diagnostics contract: data shared by the engine (NetworkInfo, ConnectivityCheck, Troubleshooter, Traceroute,
// DnsProbe, VlanDetector), the LAN scanner (LanScanner, NetworkMapBuilder) and the Network tabs. Records only; no behaviour.

public enum AdapterKind { Ethernet, Wifi, Cellular, Loopback, Vpn, Virtual, Bridge, Other }

/// <summary>An address of an adapter. <see cref="Scope"/>: "Global", "Private", "LinkLocal", "Apipa" (169.254/16, i.e. no DHCP
/// answer), "Loopback", "Cgnat" (100.64/10) or "Ula" (fc00::/7).</summary>
public sealed record IpAddressInfo(string Address, int PrefixLength, bool IsIPv6, string Scope, bool IsDhcp);

/// <summary>One network adapter and its configuration as the OS reports it.</summary>
public sealed record AdapterInfo(
    string Id,
    string Name,
    string Description,
    AdapterKind Kind,
    bool IsUp,
    long SpeedBitsPerSecond,
    string? Mac,
    int? Mtu,
    IReadOnlyList<IpAddressInfo> Addresses,
    IReadOnlyList<string> Gateways,
    IReadOnlyList<string> DnsServers,
    IReadOnlyList<string> DhcpServers,
    string? DnsSuffix,
    int? VlanId,
    bool IsDefaultRoute,
    bool IsVpn,
    string? VpnProduct,
    string? WifiSsid,
    int? WifiSignalPercent,
    long BytesSent,
    long BytesReceived);

/// <summary>The machine's network configuration at one moment.</summary>
public sealed record NetworkSnapshot(
    string HostName,
    string? DomainName,
    IReadOnlyList<AdapterInfo> Adapters,
    IReadOnlyList<string> DnsServers,
    string? DefaultGateway,
    string? ProxySummary,
    DateTimeOffset TakenAt);

public enum CheckStatus { Pass, Warn, Fail, Skipped, Running }

/// <summary>One check of the connectivity test or the troubleshooter; <see cref="Advice"/> says what to do when it isn't Pass.
/// Ids: ConnectivityCheck reports <c>adapter</c>, <c>gateway</c>, <c>dns-server:&lt;ip&gt;</c> (one per configured server),
/// <c>dns-resolve</c>, <c>tcp</c>, <c>http</c> or <c>captive</c>, <c>public-ip</c> (the last three only with AllowExternal),
/// <c>ipv6</c>, <c>latency</c>, <c>mtu</c>, <c>proxy</c>, <c>vpn</c>; the Troubleshooter <c>link</c>, <c>address</c> or
/// <c>address-duplicate</c>, <c>gateway</c>, <c>dns</c>, <c>dns-public</c> (when <c>dns</c> failed), <c>dns-resolve</c>, <c>tcp</c>,
/// <c>http</c> or <c>captive</c>, <c>proxy</c>, <c>vpn</c>, <c>ipv6</c>, <c>mtu</c>, <c>latency</c>.</summary>
public sealed record CheckResult(string Id, string Title, CheckStatus Status, string Detail, string? Advice, TimeSpan Elapsed);

/// <summary>Options of <c>ConnectivityCheck</c>. <see cref="AllowExternal"/> lets it ask outside services (public IP, captive
/// portal probe, public DNS resolvers); off, only the local network, the gateway and the configured DNS servers are tried.</summary>
public sealed record ConnectivityOptions(bool AllowExternal = true, int TimeoutMs = 3000, int PingCount = 10, string TestHost = "one.one.one.one");

public sealed record ConnectivityReport(
    IReadOnlyList<CheckResult> Checks,
    string? PublicIPv4,
    string? PublicIPv6,
    double? LatencyMs,
    double? JitterMs,
    double? LossPercent,
    bool CaptivePortal,
    string Summary);

/// <summary>The troubleshooter's verdict: the checks it ran in order, the most likely cause in plain words, and fixes to try.</summary>
public sealed record TroubleshootReport(IReadOnlyList<CheckResult> Steps, string Diagnosis, IReadOnlyList<string> Fixes, bool Healthy);

public sealed record TraceHop(int Ttl, string? Address, string? HostName, double? RttMs, bool TimedOut);

/// <summary>A DNS server's answer time for a name (<c>DnsProbe</c>): configured servers and well-known public resolvers.</summary>
public sealed record DnsServerResult(string Server, string Label, bool IsConfigured, double? Milliseconds, IReadOnlyList<string> Answers, string? Error);

public enum DeviceKind { ThisComputer, Router, Computer, Phone, Tablet, Printer, Camera, Tv, Speaker, Nas, Iot, Server, NetworkGear, GameConsole, Unknown }

/// <summary>A device found on the LAN. <see cref="Sources"/> says how it was seen: "ping", "arp", "mdns", "netbios", "ssdp", "port".</summary>
public sealed record LanDevice(
    string IpAddress,
    string? Mac,
    string? Vendor,
    string? HostName,
    DeviceKind Kind,
    IReadOnlyList<int> OpenPorts,
    double? RttMs,
    bool IsGateway,
    bool IsSelf,
    string Interface,
    int? VlanId,
    IReadOnlyList<string> Sources,
    DateTimeOffset LastSeen)
{
    /// <summary>Services announced over mDNS/SSDP (e.g. "_ipp._tcp", "urn:schemas-upnp-org:device:MediaRenderer:1"), model names.</summary>
    public IReadOnlyList<string> Services { get; init; } = [];
}

/// <summary>What <c>LanScanner</c> scans. Null <see cref="Subnets"/>: the IPv4 subnets of the up, non-VPN, non-loopback adapters
/// that have a gateway (all of them when none has one), each capped to <see cref="MaxHosts"/> addresses around this machine.</summary>
public sealed record LanScanOptions(
    IReadOnlyList<string>? Subnets = null,
    int MaxHosts = 1024,
    IReadOnlyList<int>? Ports = null,
    bool ResolveNames = true,
    bool UseMdns = true,
    bool UseSsdp = true,
    int Concurrency = 128,
    int TimeoutMs = 800,
    IReadOnlyList<string>? AlsoScan = null);

/// <summary>Scan progress: addresses probed so far, the total, and a device found or updated (null for a plain tick).</summary>
public sealed record LanScanProgress(int Scanned, int Total, LanDevice? Device);

public enum MapNodeKind { Internet, Hop, Router, Segment, Device, ThisComputer }

/// <summary>A node of the network map. <see cref="Group"/> is the segment (subnet or VLAN) it belongs to, for layout and colour;
/// <see cref="Address"/> and <see cref="RttMs"/> (devices, routers and hops) are drawn under the label and as its status.</summary>
public sealed record MapNode(string Id, string Label, MapNodeKind Kind, DeviceKind Device, string? Detail, string? Group, string? Address = null, double? RttMs = null);

public sealed record MapEdge(string From, string To, string? Label);

public sealed record NetworkMap(IReadOnlyList<MapNode> Nodes, IReadOnlyList<MapEdge> Edges);

/// <summary>A VLAN or untagged segment. <see cref="VlanId"/> null: untagged (native) traffic. <see cref="Source"/> says how it
/// was found: "802.1Q interface", "adapter setting", or "subnet" (a segment inferred from addressing only). Virtual, bridge and
/// VPN segments are "subnet" too; their <see cref="Name"/> says which ("Bridge · 172.17.0.0/16", "Virtual · …", "VPN · …").</summary>
public sealed record VlanInfo(int? VlanId, string Name, IReadOnlyList<string> Interfaces, IReadOnlyList<string> Subnets, int DeviceCount, string Source);
