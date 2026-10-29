using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PostFree.Core.Network;

/// <summary>Reads the machine's network configuration: adapters, addresses, routes, DNS, Wi-Fi, VLANs, proxy.</summary>
public static partial class NetworkInfo
{
    const int ProcessTimeoutMs = 2000;

    /// <summary>The adapters (default route first, then up, then down) and the machine-wide view. Runs off the calling
    /// thread; values the OS doesn't expose are null or empty.</summary>
    public static Task<NetworkSnapshot> SnapshotAsync(CancellationToken ct = default) => Task.Run(() => BuildAsync(ct), ct);

    static async Task<NetworkSnapshot> BuildAsync(CancellationToken ct)
    {
        var interfaces = Try(NetworkInterface.GetAllNetworkInterfaces, []);

        var macWifiTask = OperatingSystem.IsMacOS() ? MacWifiDevicesAsync(ct) : Task.FromResult<HashSet<string>>([]);
        var vlanTask = VlanIdsAsync(interfaces, ct);
        var proxyTask = Task.Run(ProxySummary, ct);
        var macWifi = await macWifiTask.ConfigureAwait(false);

        var raw = interfaces.Where(ni => !IsWindowsFilterBinding(ni.Name)).Select(ni => Read(ni, macWifi.Contains(ni.Name))).ToList();
        var wifiTask = WifiAsync(raw, ct);
        var routeSource = DefaultRouteSource();

        var vlans = await vlanTask.ConfigureAwait(false);
        var wifi = await wifiTask.ConfigureAwait(false);
        var proxy = await proxyTask.ConfigureAwait(false);

        var defaultId = raw.FirstOrDefault(a => a.IsUp && routeSource is not null && a.Addresses.Any(x => x.Address == routeSource))?.Id
            // NOTE: without a routable source address, the first up adapter with an IPv4 gateway stands in for the default
            // route (OS order, not metric). Upgrade: read the route table (GetBestInterfaceEx, /proc/net/route, route -n get).
            ?? raw.FirstOrDefault(a => a.IsUp && a.Gateways.Any(g => !g.Contains(':')))?.Id;

        var adapters = raw
            .Select(a =>
            {
                var w = wifi.GetValueOrDefault(a.Id) ?? wifi.GetValueOrDefault(a.Name);
                return a with
                {
                    IsDefaultRoute = a.Id == defaultId,
                    VlanId = vlans.TryGetValue(a.Id, out var v) || vlans.TryGetValue(a.Name, out v) ? v : VlanFromName(a.Name),
                    WifiSsid = a.Kind == AdapterKind.Wifi ? w?.Ssid : null,
                    WifiSignalPercent = a.Kind == AdapterKind.Wifi ? w?.Signal : null,
                };
            })
            .OrderBy(a => a.IsDefaultRoute ? 0 : a.IsUp ? 1 : 2)
            .ToList();

        var up = adapters.Where(a => a.IsUp).ToList();
        var global = Try(IPGlobalProperties.GetIPGlobalProperties, null);
        return new NetworkSnapshot(
            HostName: Try(() => global?.HostName, null) is { Length: > 0 } h ? h : Environment.MachineName,
            DomainName: Try(() => global?.DomainName, null) is { Length: > 0 } d ? d : null,
            Adapters: adapters,
            DnsServers: [.. up.SelectMany(a => a.DnsServers).Distinct()],
            DefaultGateway: up.SelectMany(a => a.Gateways).FirstOrDefault(g => !g.Contains(':')) ?? up.SelectMany(a => a.Gateways).FirstOrDefault(),
            ProxySummary: proxy,
            TakenAt: DateTimeOffset.Now);
    }

    static AdapterInfo Read(NetworkInterface ni, bool macWifi)
    {
        var name = ni.Name;
        var description = Try(() => ni.Description, "") ?? "";
        var type = Try(() => ni.NetworkInterfaceType, NetworkInterfaceType.Unknown);
        var knownWifi = macWifi || (OperatingSystem.IsLinux() && Directory.Exists($"/sys/class/net/{name}/wireless"));
        var (kind, vpn) = Classify(type, name, description, knownWifi);
        var props = Try(ni.GetIPProperties, null);
        var v4 = Try(() => props?.GetIPv4Properties(), null);
        var v6 = Try(() => props?.GetIPv6Properties(), null);
        var dhcp = Try(() => OperatingSystem.IsWindows() && (v4?.IsDhcpEnabled ?? false), false);
        // NOTE: Linux and macOS have no DHCP flag; an address counts as DHCP when the OS knows a DHCP server (Linux lease
        // files) and is otherwise reported as not DHCP. Upgrade: ask NetworkManager (ipv4.method) or `ipconfig getpacket`.
        var dhcpServers = Try(() => OperatingSystem.IsMacOS() ? null : props?.DhcpServerAddresses.Select(a => a.ToString()).ToList(), null) ?? [];
        if (dhcpServers.Count > 0) dhcp = true;

        var addresses = new List<IpAddressInfo>();
        foreach (var u in Try(() => props?.UnicastAddresses.ToList(), null) ?? [])
        {
            var ip = u.Address;
            var v6addr = ip.AddressFamily == AddressFamily.InterNetworkV6;
            var prefix = Try(() => u.PrefixLength, -1);
            if (prefix < 0 && !v6addr) prefix = Try(() => MaskBits(u.IPv4Mask), 32);
            var scope = NetworkUtil.Scope(ip);
            var isDhcp = OperatingSystem.IsWindows()
                ? Try(() => OperatingSystem.IsWindows() && u.PrefixOrigin == PrefixOrigin.Dhcp, false)
                : !v6addr && dhcp && scope != "Apipa";
            addresses.Add(new IpAddressInfo(WithoutScope(ip), prefix < 0 ? (v6addr ? 64 : 32) : prefix, v6addr, scope, isDhcp));
        }

        var mac = Try(() => ni.GetPhysicalAddress().GetAddressBytes(), []);
        var bytes = Try<(long Sent, long Received)?>(() => ni.GetIPStatistics() is var st ? (st.BytesSent, st.BytesReceived) : null, null)
            ?? Try<(long Sent, long Received)?>(() => ni.GetIPv4Statistics() is var st ? (st.BytesSent, st.BytesReceived) : null, null);
        var mtu = Try(() => (int?)v4?.Mtu, null) ?? Try(() => (int?)v6?.Mtu, null);

        return new AdapterInfo(
            Id: ni.Id,
            Name: name,
            Description: description,
            Kind: kind,
            IsUp: Try(() => ni.OperationalStatus == OperationalStatus.Up, false),
            SpeedBitsPerSecond: Math.Max(0, Try(() => ni.Speed, 0)),
            Mac: mac.Length == 0 || mac.All(b => b == 0) ? null : string.Join(':', mac.Select(b => b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture))),
            Mtu: mtu is > 0 ? mtu : null,
            Addresses: addresses,
            Gateways: [.. (Try(() => props?.GatewayAddresses.Select(g => g.Address).ToList(), null) ?? [])
                .Where(g => !g.Equals(IPAddress.Any) && !g.Equals(IPAddress.IPv6Any)).Select(WithoutScope)],
            DnsServers: [.. (Try(() => props?.DnsAddresses.ToList(), null) ?? []).Where(IsRealDns).Select(a => a.ToString())],
            DhcpServers: dhcpServers,
            DnsSuffix: Try(() => props?.DnsSuffix, null) is { Length: > 0 } s ? s : null,
            VlanId: null,
            IsDefaultRoute: false,
            IsVpn: vpn is not null,
            VpnProduct: vpn,
            WifiSsid: null,
            WifiSignalPercent: null,
            BytesSent: bytes?.Sent ?? 0,
            BytesReceived: bytes?.Received ?? 0);
    }

    /// <summary>The configured DNS servers of the up adapters, without taking a full snapshot.</summary>
    internal static IReadOnlyList<IPAddress> ConfiguredDnsServers() =>
        [.. Try(NetworkInterface.GetAllNetworkInterfaces, [])
            .Where(ni => Try(() => ni.OperationalStatus == OperationalStatus.Up, false))
            .SelectMany(ni => Try(() => ni.GetIPProperties().DnsAddresses.ToList(), null) ?? [])
            .Where(IsRealDns)
            .Distinct()];

    // Windows lists the deprecated site-local fec0:0:0:ffff::1..3 placeholders when no IPv6 DNS server is set.
    static bool IsRealDns(IPAddress a) => !a.IsIPv6SiteLocal && !a.Equals(IPAddress.Any) && !a.Equals(IPAddress.IPv6Any);

    static string WithoutScope(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4().ToString() : a.ToString().Split('%')[0];

    static int MaskBits(IPAddress mask) => mask.GetAddressBytes().Sum(b => System.Numerics.BitOperations.PopCount(b));

    /// <summary>The local address the OS would use towards the internet (a UDP "connect" sends nothing), or null.</summary>
    static string? DefaultRouteSource()
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(IPAddress.Parse("8.8.8.8"), 53);
            return (s.LocalEndPoint as IPEndPoint)?.Address.ToString();
        }
        catch (SocketException) { return null; }
    }

    // ---- kind and VPN heuristics ----

    static readonly (string Needle, string Product)[] VpnProducts =
    [
        ("nordlynx", "NordLynx"),
        ("mullvad", "Mullvad"),
        ("protonvpn", "ProtonVPN"),
        ("proton vpn", "ProtonVPN"),
        ("tailscale", "Tailscale"),
        ("zerotier", "ZeroTier"),
        ("anyconnect", "Cisco AnyConnect"),
        ("cisco secure client", "Cisco Secure Client"),
        ("cscotun", "Cisco AnyConnect"),
        ("globalprotect", "GlobalProtect"),
        ("pangp", "GlobalProtect"),
        ("forti", "FortiClient"),
        ("pulse secure", "Pulse Secure"),
        ("ivanti", "Ivanti Secure Access"),
        ("juniper networks virtual adapter", "Pulse Secure"),
        ("wireguard", "WireGuard"),
        ("openvpn", "OpenVPN"),
        ("tap-windows", "OpenVPN"),
        ("ovpn", "OpenVPN"),
    ];

    [GeneratedRegex(@"^(utun|tun|tap|wg|ppp|ipsec)\d*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TunnelName();

    [GeneratedRegex(@"teredo|isatap|6to4|ip-https|wan miniport|^(sit|gre|ip6tnl|ip6gre|gif|stf)\d", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PseudoTunnel();

    [GeneratedRegex(@"^.+-[^-]*(Filter|Scheduler|Extension)[^-]*-\d{4}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FilterBinding();

    /// <summary>Windows lists each NDIS filter bound to an adapter ("Ethernet-QoS Packet Scheduler-0000") as an interface
    /// of its own, without addresses; they are noise.</summary>
    internal static bool IsWindowsFilterBinding(string name) => OperatingSystem.IsWindows() && FilterBinding().IsMatch(name);

    /// <summary>The adapter kind and, for a VPN, its product name ("WireGuard", "Tunnel", ...).</summary>
    internal static (AdapterKind Kind, string? VpnProduct) Classify(NetworkInterfaceType type, string name, string description, bool knownWifi = false)
    {
        if (type == NetworkInterfaceType.Loopback || name is "lo" or "lo0") return (AdapterKind.Loopback, null);
        var text = (name + " " + description).ToLowerInvariant();
        foreach (var (needle, product) in VpnProducts)
            if (text.Contains(needle, StringComparison.Ordinal)) return (AdapterKind.Vpn, product);
        if (TunnelName().Match(name) is { Success: true } m)
        {
            var product = m.Groups[1].Value.ToLowerInvariant() switch
            {
                "wg" => "WireGuard",
                "ppp" => "PPP",
                "ipsec" => "IPsec",
                "tap" => "TAP",
                _ => "Tunnel",
            };
            return (AdapterKind.Vpn, product);
        }
        if (PseudoTunnel().IsMatch(name) || PseudoTunnel().IsMatch(description)) return (AdapterKind.Virtual, null);
        if (name.StartsWith("br-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("virbr", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("bridge", StringComparison.OrdinalIgnoreCase) || name.StartsWith("docker", StringComparison.OrdinalIgnoreCase)
            || text.Contains("network bridge", StringComparison.Ordinal))
            return (AdapterKind.Bridge, null);
        if (text.Contains("vethernet", StringComparison.Ordinal) || text.Contains("hyper-v", StringComparison.Ordinal)
            || text.Contains("vmware", StringComparison.Ordinal) || text.Contains("virtualbox", StringComparison.Ordinal)
            || name.StartsWith("veth", StringComparison.OrdinalIgnoreCase) || name.StartsWith("vmnet", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("vboxnet", StringComparison.OrdinalIgnoreCase) || name.StartsWith("awdl", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("llw", StringComparison.OrdinalIgnoreCase))
            return (AdapterKind.Virtual, null);
        if (knownWifi || type == NetworkInterfaceType.Wireless80211
            || (!OperatingSystem.IsWindows() && name.StartsWith("wl", StringComparison.OrdinalIgnoreCase)))
            return (AdapterKind.Wifi, null);
        return type switch
        {
            NetworkInterfaceType.Ppp => (AdapterKind.Vpn, "PPP"),
            NetworkInterfaceType.Tunnel => (AdapterKind.Vpn, "Tunnel"),
            NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 => (AdapterKind.Cellular, null),
            NetworkInterfaceType.Ethernet or NetworkInterfaceType.Ethernet3Megabit or NetworkInterfaceType.FastEthernetT
                or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.GigabitEthernet => (AdapterKind.Ethernet, null),
            _ => (AdapterKind.Other, null),
        };
    }

    // ---- VLAN ids ----

    [GeneratedRegex(@"^[A-Za-z0-9_-]+\.(\d{1,4})$")]
    private static partial Regex DottedVlanName();

    /// <summary>The 802.1Q tag in a Linux-style name such as "eth0.10".</summary>
    internal static int? VlanFromName(string name) =>
        DottedVlanName().Match(name) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var id) && id is >= 1 and <= 4094 ? id : null;

    static async Task<Dictionary<string, int>> VlanIdsAsync(NetworkInterface[] interfaces, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows()) return WindowsVlanIds();
        if (OperatingSystem.IsLinux())
        {
            try { return ParseProcVlan(await File.ReadAllTextAsync("/proc/net/vlan/config", ct).ConfigureAwait(false)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        }
        if (OperatingSystem.IsMacOS() && interfaces.Any(i => i.Name.StartsWith("vlan", StringComparison.Ordinal)))
            return ParseIfconfigVlans(await NetworkUtil.RunProcessAsync("ifconfig", [], ProcessTimeoutMs, ct).ConfigureAwait(false) ?? "");
        return [];
    }

    /// <summary>Linux <c>/proc/net/vlan/config</c>: "eth0.10 | 10 | eth0" rows after two header lines.</summary>
    internal static Dictionary<string, int> ParseProcVlan(string text)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split('|', StringSplitOptions.TrimEntries);
            if (parts.Length >= 2 && parts[0].Length > 0 && int.TryParse(parts[1], out var id) && id is >= 1 and <= 4094) map[parts[0]] = id;
        }
        return map;
    }

    /// <summary>macOS <c>ifconfig</c>: a "vlan: 20 parent interface: en0" line inside each vlanN block.</summary>
    internal static Dictionary<string, int> ParseIfconfigVlans(string text)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        string? current = null;
        foreach (var line in text.Split('\n'))
        {
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]))
            {
                var colon = line.IndexOf(':', StringComparison.Ordinal);
                current = colon > 0 ? line[..colon] : null;
                continue;
            }
            var t = line.Trim();
            if (current is null || !t.StartsWith("vlan:", StringComparison.Ordinal)) continue;
            var rest = t["vlan:".Length..].TrimStart();
            var end = rest.IndexOf(' ', StringComparison.Ordinal);
            if (int.TryParse(end < 0 ? rest : rest[..end], out var id) && id is >= 1 and <= 4094) map[current] = id;
        }
        return map;
    }

    [SupportedOSPlatform("windows")]
    static Dictionary<string, int> WindowsVlanIds()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}");
            if (cls is null) return map;
            foreach (var sub in cls.GetSubKeyNames())
            {
                try
                {
                    using var key = cls.OpenSubKey(sub);
                    if (key?.GetValue("NetCfgInstanceId") is not string id) continue;
                    var raw = key.GetValue("VlanID") ?? key.GetValue("*VlanID");
                    if (int.TryParse(Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture), out var vlan) && vlan is >= 1 and <= 4094)
                        map[id] = vlan;
                }
                catch (Exception e) when (e is SecurityException or UnauthorizedAccessException or IOException) { }
            }
        }
        catch (Exception e) when (e is SecurityException or UnauthorizedAccessException or IOException) { }
        return map;
    }

    // ---- Wi-Fi ----

    internal sealed record WifiStatus(string? Key, string? Ssid, int? Signal);

    static async Task<Dictionary<string, WifiStatus>> WifiAsync(List<AdapterInfo> adapters, CancellationToken ct)
    {
        var wifi = adapters.Where(a => a.Kind == AdapterKind.Wifi && a.IsUp).ToList();
        var map = new Dictionary<string, WifiStatus>(StringComparer.OrdinalIgnoreCase);
        if (wifi.Count == 0) return map;

        if (OperatingSystem.IsWindows())
        {
            foreach (var w in ParseNetsh(await NetworkUtil.RunProcessAsync("netsh", ["wlan", "show", "interfaces"], ProcessTimeoutMs, ct).ConfigureAwait(false) ?? ""))
                if (w.Key is not null) map[w.Key] = w;
        }
        else if (OperatingSystem.IsLinux())
        {
            var nmcli = ParseNmcli(await NetworkUtil.RunProcessAsync("nmcli", ["-t", "-f", "active,ssid,signal,device", "dev", "wifi", "list", "--rescan", "no"], ProcessTimeoutMs, ct).ConfigureAwait(false) ?? "");
            foreach (var w in nmcli) map[w.Key ?? wifi[0].Name] = w;
            if (map.Count == 0)
            {
                await Task.WhenAll(wifi.Select(async a =>
                {
                    var ssid = (await NetworkUtil.RunProcessAsync("iwgetid", [a.Name, "-r"], ProcessTimeoutMs, ct).ConfigureAwait(false))?.Trim();
                    if (!string.IsNullOrEmpty(ssid)) lock (map) map[a.Name] = new WifiStatus(a.Name, ssid, null);
                })).ConfigureAwait(false);
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            await Task.WhenAll(wifi.Select(async a =>
            {
                var ssid = ParseMacSsid(await NetworkUtil.RunProcessAsync("ipconfig", ["getsummary", a.Name], ProcessTimeoutMs, ct).ConfigureAwait(false) ?? "")
                    ?? ParseMacSsid(await NetworkUtil.RunProcessAsync("networksetup", ["-getairportnetwork", a.Name], ProcessTimeoutMs, ct).ConfigureAwait(false) ?? "");
                // NOTE: no signal strength on macOS (the airport tool is gone). Upgrade: CoreWLAN through a native helper.
                if (ssid is not null) lock (map) map[a.Name] = new WifiStatus(a.Name, ssid, null);
            })).ConfigureAwait(false);
        }
        return map;
    }

    /// <summary><c>netsh wlan show interfaces</c>: one "Key : Value" block per interface; matched by GUID (the adapter Id),
    /// with the name as a fallback. Lenient about localised labels: the GUID and the "NN%" signal are found by value.</summary>
    internal static IReadOnlyList<WifiStatus> ParseNetsh(string text)
    {
        var result = new List<WifiStatus>();
        Dictionary<string, string>? block = null;
        Guid? guid = null;
        string? name = null;
        int? signal = null;

        void Flush()
        {
            if (block is null) return;
            var ssid = block.GetValueOrDefault("SSID");
            var key = guid is { } g ? g.ToString("B") : name;
            if (key is not null && (ssid is not null || signal is not null)) result.Add(new WifiStatus(key, string.IsNullOrEmpty(ssid) ? null : ssid, signal));
        }

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var sep = line.IndexOf(" : ", StringComparison.Ordinal);
            if (sep < 0) continue;
            var k = line[..sep].Trim();
            var v = line[(sep + 3)..].Trim();
            if (k.Length == 0) continue;
            if (block is null || block.ContainsKey(k))
            {
                Flush();
                block = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                guid = null; name = v; signal = null;
            }
            block[k] = v;
            if (guid is null && Guid.TryParse(v, out var g)) guid = g;
            if (signal is null && v.EndsWith('%') && int.TryParse(v[..^1].Trim(), out var s) && s is >= 0 and <= 100) signal = s;
        }
        Flush();
        return result;
    }

    /// <summary><c>nmcli -t -f active,ssid,signal,device dev wifi list</c>: "yes:Home:78:wlan0" (":" escaped as "\:").</summary>
    internal static IReadOnlyList<WifiStatus> ParseNmcli(string text)
    {
        var result = new List<WifiStatus>();
        foreach (var line in text.Split('\n'))
        {
            var fields = SplitTerse(line.TrimEnd('\r'));
            if (fields.Count < 3 || !fields[0].Equals("yes", StringComparison.OrdinalIgnoreCase)) continue;
            var signal = int.TryParse(fields[2], out var s) && s is >= 0 and <= 100 ? s : (int?)null;
            result.Add(new WifiStatus(fields.Count > 3 && fields[3].Length > 0 ? fields[3] : null, fields[1].Length > 0 ? fields[1] : null, signal));
        }
        return result;
    }

    static List<string> SplitTerse(string line)
    {
        var fields = new List<string>();
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '\\' && i + 1 < line.Length) sb.Append(line[++i]);
            else if (line[i] == ':') { fields.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(line[i]);
        }
        fields.Add(sb.ToString());
        return fields;
    }

    /// <summary>macOS <c>ipconfig getsummary</c> ("  SSID : Home") or <c>networksetup -getairportnetwork</c>
    /// ("Current Wi-Fi Network: Home"). Null when not associated or redacted by privacy settings.</summary>
    internal static string? ParseMacSsid(string text)
    {
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            string? value = null;
            if (line.StartsWith("SSID", StringComparison.Ordinal) && line.IndexOf(':', StringComparison.Ordinal) is var c and > 0 && line[..c].Trim() == "SSID")
                value = line[(c + 1)..].Trim();
            else if (line.StartsWith("Current Wi-Fi Network:", StringComparison.Ordinal) || line.StartsWith("Current AirPort Network:", StringComparison.Ordinal))
                value = line[(line.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim();
            if (!string.IsNullOrEmpty(value) && value != "<redacted>") return value;
        }
        return null;
    }

    /// <summary>The device names of the Wi-Fi hardware ports (<c>networksetup -listallhardwareports</c>).</summary>
    static async Task<HashSet<string>> MacWifiDevicesAsync(CancellationToken ct) =>
        ParseMacHardwarePorts(await NetworkUtil.RunProcessAsync("networksetup", ["-listallhardwareports"], ProcessTimeoutMs, ct).ConfigureAwait(false) ?? "");

    internal static HashSet<string> ParseMacHardwarePorts(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var wifiPort = false;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("Hardware Port:", StringComparison.Ordinal))
                wifiPort = line.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase) || line.Contains("AirPort", StringComparison.OrdinalIgnoreCase);
            else if (wifiPort && line.StartsWith("Device:", StringComparison.Ordinal))
                set.Add(line["Device:".Length..].Trim());
        }
        return set;
    }

    // ---- proxy ----

    static readonly string[] ProxyVariables = ["HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "NO_PROXY"];

    /// <summary>"http://proxy:8080 (system); HTTPS_PROXY=http://proxy:8080", or null when connections go direct.
    /// Credentials in proxy URLs are dropped.</summary>
    static string? ProxySummary()
    {
        var parts = new List<string>();
        var target = new Uri("https://www.example.com/");
        var proxy = Try(() => HttpClient.DefaultProxy.GetProxy(target), null);
        if (proxy is not null && proxy != target) parts.Add($"{Redact(proxy.ToString())} (system)");
        foreach (var name in ProxyVariables)
        {
            var value = Environment.GetEnvironmentVariable(name) ?? Environment.GetEnvironmentVariable(name.ToLowerInvariant());
            if (!string.IsNullOrWhiteSpace(value)) parts.Add($"{name}={Redact(value)}");
        }
        return parts.Count == 0 || parts.All(p => p.StartsWith("NO_PROXY=", StringComparison.Ordinal)) ? null : string.Join("; ", parts);
    }

    static string Redact(string url)
    {
        var at = url.IndexOf('@', StringComparison.Ordinal);
        var scheme = url.IndexOf("://", StringComparison.Ordinal);
        return at < 0 ? url.TrimEnd('/') : (scheme >= 0 && scheme < at ? url[..(scheme + 3)] : "") + url[(at + 1)..].TrimEnd('/');
    }

    static T Try<T>(Func<T> read, T fallback)
    {
        try { return read(); }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException or NotImplementedException
            or InvalidOperationException or IOException or UnauthorizedAccessException or SocketException or SecurityException
            or ArgumentException or FormatException)
        {
            return fallback;
        }
    }
}
