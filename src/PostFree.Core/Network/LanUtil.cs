using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace PostFree.Core.Network;

/// <summary>IPv4 arithmetic, scan target expansion, adapter discovery and ARP cache reading for <see cref="LanScanner"/>.</summary>
static class LanUtil
{
    /// <summary>The most addresses one explicit subnet or range may cover.</summary>
    public const int MaxExplicitHosts = 4096;

    /// <summary>An up IPv4 address of a local, non-loopback, non-tunnel adapter.</summary>
    public sealed record LocalAdapter(string Name, uint Ip, int Prefix, string? Mac, IReadOnlyList<uint> Gateways)
    {
        public uint Network => Ip & Mask(Prefix);
        public bool Contains(uint ip) => (ip & Mask(Prefix)) == Network;
        public string Cidr => $"{Format(Network)}/{Prefix}";
    }

    public static uint Mask(int prefix) => prefix <= 0 ? 0 : uint.MaxValue << (32 - Math.Min(prefix, 32));

    public static uint ToUInt(IPAddress ip)
    {
        Span<byte> b = stackalloc byte[16];
        return ip.TryWriteBytes(b, out var n) && n == 4 ? BinaryPrimitives.ReadUInt32BigEndian(b) : 0;
    }

    public static IPAddress ToIp(uint v) => new(BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(v) : v);

    public static string Format(uint v) => string.Create(CultureInfo.InvariantCulture, $"{v >> 24}.{(v >> 16) & 255}.{(v >> 8) & 255}.{v & 255}");

    /// <summary>Strict dotted-quad parse: four decimal octets, nothing else (IPAddress.TryParse also takes "1" or "0x1").</summary>
    public static bool TryParseIp(ReadOnlySpan<char> s, out uint v)
    {
        v = 0;
        var parts = 0;
        foreach (var range in s.Split('.'))
        {
            var part = s[range];
            if (++parts > 4 || part.Length is 0 or > 3 || !byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var b)) return false;
            v = v << 8 | b;
        }
        return parts == 4;
    }

    /// <summary>Parses a MAC in "aa:bb:cc:dd:ee:ff", "aa-bb-..", "1:0:5e:0:0:fb" (macOS drops leading zeros), "aabb.ccdd.eeff" or
    /// bare 12-hex-digit form.</summary>
    public static bool TryParseMac(ReadOnlySpan<char> s, Span<byte> mac)
    {
        if (s.IndexOfAny(":-") >= 0)
        {
            var i = 0;
            foreach (var range in s.SplitAny(":-"))
            {
                var part = s[range];
                if (i == 6 || part.Length is 0 or > 2 || !byte.TryParse(part, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out mac[i++])) return false;
            }
            return i == 6;
        }
        Span<char> hex = stackalloc char[12];
        var n = 0;
        foreach (var c in s)
        {
            if (c == '.') continue;
            if (n == 12 || !char.IsAsciiHexDigit(c)) return false;
            hex[n++] = c;
        }
        if (n != 12) return false;
        for (var i = 0; i < 6; i++) mac[i] = byte.Parse(hex.Slice(i * 2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        return true;
    }

    public static string FormatMac(ReadOnlySpan<byte> b)
    {
        const string digits = "0123456789ABCDEF";
        Span<char> c = stackalloc char[17];
        for (var i = 0; i < 6; i++)
        {
            c[i * 3] = digits[b[i] >> 4];
            c[i * 3 + 1] = digits[b[i] & 15];
            if (i < 5) c[i * 3 + 2] = ':';
        }
        return new string(c);
    }

    /// <summary>The hosts of the network <paramref name="ip"/>/<paramref name="prefix"/>: without the network and broadcast
    /// addresses, except for /31 and /32 where every address is a host.</summary>
    public static (uint First, uint Last) HostRange(uint ip, int prefix)
    {
        var net = ip & Mask(prefix);
        var broadcast = net | ~Mask(prefix);
        return prefix >= 31 ? (net, broadcast) : (net + 1, broadcast - 1);
    }

    /// <summary>Parses "10.0.0.0/22", "192.168.1.10-192.168.1.50", "192.168.1.10-50" or one address into an inclusive range;
    /// over <see cref="MaxExplicitHosts"/> addresses is refused.</summary>
    public static (uint First, uint Last) ParseTarget(string spec)
    {
        var s = spec.AsSpan().Trim();
        uint first, last;
        var slash = s.IndexOf('/');
        var dash = s.IndexOf('-');
        if (slash > 0)
        {
            if (!TryParseIp(s[..slash].Trim(), out var ip) || !int.TryParse(s[(slash + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var prefix) || prefix > 32)
                throw new ArgumentException($"'{spec}' is not an IPv4 subnet like 192.168.1.0/24.", nameof(spec));
            (first, last) = HostRange(ip, prefix);
        }
        else if (dash > 0)
        {
            var rest = s[(dash + 1)..].Trim();
            if (!TryParseIp(s[..dash].Trim(), out first)) throw new ArgumentException($"'{spec}' is not an IPv4 range like 192.168.1.10-192.168.1.50.", nameof(spec));
            if (!TryParseIp(rest, out last))
            {
                if (!byte.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out var octet)) throw new ArgumentException($"'{spec}' is not an IPv4 range like 192.168.1.10-192.168.1.50.", nameof(spec));
                last = (first & 0xFFFFFF00) | octet;
            }
            if (last < first) throw new ArgumentException($"'{spec}' ends before it starts.", nameof(spec));
        }
        else if (TryParseIp(s, out first)) last = first;
        else throw new ArgumentException($"'{spec}' is not an IPv4 address, subnet or range.", nameof(spec));

        var count = (ulong)last - first + 1;
        if (count > MaxExplicitHosts)
            throw new ArgumentException($"'{spec}' covers {count} addresses; at most {MaxExplicitHosts} can be scanned at once.", nameof(spec));
        return (first, last);
    }

    /// <summary>The hosts of a local network, at most <paramref name="max"/> of them, centred on this machine's address.</summary>
    public static (uint First, uint Last) CapAround(uint self, int prefix, int max)
    {
        var (first, last) = HostRange(self, prefix);
        max = Math.Max(1, max);
        if ((ulong)last - first + 1 <= (ulong)max) return (first, last);
        var start = Math.Clamp((long)self - max / 2, first, (long)last - max + 1);
        return ((uint)start, (uint)(start + max - 1));
    }

    /// <summary>The IPv4 addresses of every up adapter that isn't loopback or a tunnel/PPP link (VPNs), with its MAC and gateways.</summary>
    // NOTE: APIPA (169.254/16) addresses are skipped: a DHCP-less link rarely has anything to find and a /16 sweep is slow.
    // Scan one explicitly ("169.254.0.0/20") when needed.
    public static List<LocalAdapter> LocalAdapters()
    {
        List<LocalAdapter> list = [];
        NetworkInterface[] nics;
        try { nics = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { return list; }
        foreach (var nic in nics)
        {
            if (nic.OperationalStatus != OperationalStatus.Up
                || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp) continue;
            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); }
            catch (NetworkInformationException) { continue; }
            var physical = nic.GetPhysicalAddress().GetAddressBytes();
            var macText = physical.Length == 6 && physical.AsSpan().ContainsAnyExcept((byte)0) ? FormatMac(physical) : null;
            List<uint> gateways = [];
            try
            {
                foreach (var g in props.GatewayAddresses)
                    if (g.Address.AddressFamily == AddressFamily.InterNetwork && ToUInt(g.Address) is var v and not 0) gateways.Add(v);
            }
            catch (PlatformNotSupportedException) { }
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address)) continue;
                var ip = ToUInt(ua.Address);
                var prefix = ua.PrefixLength;
                if (prefix is < 1 or > 30 || (ip & 0xFFFF0000) == 0xA9FE0000) continue;
                list.Add(new LocalAdapter(nic.Name, ip, prefix, macText, [.. gateways.Where(g => (g & Mask(prefix)) == (ip & Mask(prefix)))]));
            }
        }
        return list;
    }

    /// <summary>IPv4 → MAC pairs from any ARP/neighbour table dump: Windows <c>arp -a</c>, Linux <c>/proc/net/arp</c> and
    /// <c>ip neigh</c>, macOS <c>arp -an</c>. Each line's first dotted quad and first MAC are taken; incomplete, zero,
    /// broadcast and multicast entries are skipped.</summary>
    public static List<(uint Ip, string Mac)> ParseArp(string text)
    {
        List<(uint, string)> result = [];
        Span<byte> mac = stackalloc byte[6];
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            uint? ip = null;
            var hasMac = false;
            foreach (var range in line.SplitAny(" \t()[]"))
            {
                var token = line[range];
                if (token.IsEmpty) continue;
                if (ip is null && TryParseIp(token, out var v)) ip = v;
                else if (ip is not null && TryParseMac(token, mac)) { hasMac = true; break; }
            }
            if (ip is not uint addr || !hasMac) continue;
            if ((mac[0] & 1) != 0 || !mac.ContainsAnyExcept((byte)0) || addr >= 0xE0000000) continue; // multicast/broadcast, incomplete
            result.Add((addr, FormatMac(mac)));
        }
        return result;
    }

    /// <summary>The OS ARP cache, read without a shell under a 3 s limit; empty when it can't be read.</summary>
    public static async Task<List<(uint Ip, string Mac)>> ReadArpCacheAsync(CancellationToken ct)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return ParseArp(await RunAsync("arp", "-a", ct).ConfigureAwait(false));
            if (OperatingSystem.IsLinux())
            {
                var proc = File.Exists("/proc/net/arp") ? await File.ReadAllTextAsync("/proc/net/arp", ct).ConfigureAwait(false) : "";
                return ParseArp(proc + "\n" + await RunAsync("ip", "neigh", ct).ConfigureAwait(false));
            }
            return ParseArp(await RunAsync("arp", "-an", ct).ConfigureAwait(false));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    static async Task<string> RunAsync(string file, string args, CancellationToken ct)
    {
        using var p = new Process
        {
            StartInfo = new ProcessStartInfo(file, args) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true },
        };
        try { if (!p.Start()) return ""; }
        catch (Win32Exception) { return ""; } // not installed
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(3000);
        try
        {
            var output = await p.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return output;
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            ct.ThrowIfCancellationRequested();
            return "";
        }
    }
}
