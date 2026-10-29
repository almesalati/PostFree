using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace PostFree.Core.Tools;

/// <summary>An IPv4 or IPv6 network in CIDR form; addresses are handled as 128-bit integers (IPv4 in the low 32 bits).</summary>
public sealed partial record Cidr(IPAddress Address, int Prefix)
{
    public bool V4 => Address.AddressFamily == AddressFamily.InterNetwork;
    public int Bits => V4 ? 32 : 128;
    UInt128 Full => V4 ? uint.MaxValue : UInt128.MaxValue;
    public UInt128 Mask => Prefix == 0 ? 0 : (UInt128.MaxValue << (Bits - Prefix)) & Full;
    public UInt128 NetworkValue => ToInt(Address) & Mask;
    public UInt128 LastValue => NetworkValue | (~Mask & Full);
    public IPAddress Network => FromInt(NetworkValue, V4);
    /// <summary>Broadcast for IPv4, the last address for IPv6.</summary>
    public IPAddress Last => FromInt(LastValue, V4);
    public bool HostBitsSet => NetworkValue != ToInt(Address);
    public BigInteger TotalAddresses => BigInteger.One << (Bits - Prefix);

    /// <summary>Usable hosts: IPv4 drops network and broadcast except on /31 (point-to-point, RFC 3021) and /32.</summary>
    public BigInteger UsableHosts => V4 && Prefix < 31 ? TotalAddresses - 2 : TotalAddresses;
    public IPAddress FirstHost => FromInt(V4 && Prefix < 31 ? NetworkValue + 1 : NetworkValue, V4);
    public IPAddress LastHost => FromInt(V4 && Prefix < 31 ? LastValue - 1 : LastValue, V4);

    public override string ToString() => $"{Network}/{Prefix}";

    [GeneratedRegex(@"^\s*(?:\d{1,3}(?:\.\d{1,3}){3}|[0-9A-Fa-f:.]*:[0-9A-Fa-f:.]*)\s*/\s*\d{1,3}\s*$")]
    private static partial Regex Shape();

    /// <summary>Cheap shape check: an IPv4 or IPv6 address followed by /prefix.</summary>
    public static bool LooksLikeCidr(string text) => text.Length < 64 && Shape().IsMatch(text);

    /// <summary>"10.0.0.0/8", "10.0.0.0/255.0.0.0", "10.0.0.0 255.0.0.0", "2001:db8::/32", or a bare address (/32, /128).</summary>
    public static Cidr Parse(string text)
    {
        var parts = text.Trim().Split(['/', ' ', '\t'], 2, StringSplitOptions.TrimEntries);
        if (!IPAddress.TryParse(parts[0], out var ip) || parts[0].Length == 0) throw new FormatException($"'{parts[0]}' is not an IP address");
        if (ip.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)) throw new FormatException("Not an IPv4 or IPv6 address");
        var bits = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (bits == 128) ip.ScopeId = 0;
        if (parts.Length == 1) return new(ip, bits);
        if (int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var prefix))
            return prefix <= bits ? new(ip, prefix) : throw new FormatException($"Prefix /{prefix} is longer than {bits} bits");
        if (bits == 32 && IPAddress.TryParse(parts[1], out var mask) && mask.AddressFamily == AddressFamily.InterNetwork)
        {
            var m = (uint)ToInt(mask);
            var p = BitOperations.PopCount(m);
            if (p < 32 && m << p != 0) throw new FormatException($"{parts[1]} is not a contiguous netmask");
            return new(ip, p);
        }
        throw new FormatException($"'{parts[1]}' is not a prefix length or netmask");
    }

    public bool Contains(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6 && V4) ip = ip.MapToIPv4();
        return ip.AddressFamily == Address.AddressFamily && (ToInt(ip) & Mask) == NetworkValue;
    }

    /// <summary>The subnets of length <paramref name="prefix"/>, in order (lazily: a /8 split into /32s is not materialized).</summary>
    public IEnumerable<Cidr> Split(int prefix)
    {
        if (prefix < Prefix || prefix > Bits) throw new FormatException($"Split prefix must be between /{Prefix} and /{Bits}");
        var step = prefix == 0 ? 0 : UInt128.One << (Bits - prefix);
        var count = BigInteger.One << (prefix - Prefix);
        var v = NetworkValue;
        for (BigInteger i = 0; i < count; i++, v += step) yield return new(FromInt(v, V4), prefix);
    }

    public static UInt128 ToInt(IPAddress ip)
    {
        Span<byte> b = stackalloc byte[16];
        ip.TryWriteBytes(b, out var n);
        return n == 4 ? BinaryPrimitives.ReadUInt32BigEndian(b) : BinaryPrimitives.ReadUInt128BigEndian(b);
    }

    public static IPAddress FromInt(UInt128 v, bool v4)
    {
        Span<byte> b = stackalloc byte[16];
        if (v4)
        {
            BinaryPrimitives.WriteUInt32BigEndian(b, (uint)v);
            return new IPAddress(b[..4]);
        }
        BinaryPrimitives.WriteUInt128BigEndian(b, v);
        return new IPAddress(b);
    }

    // Most specific first: the first containing range names the address.
    static readonly (Cidr Range, string Label)[] Ranges =
    [
        .. new[]
        {
            ("0.0.0.0/8", "\"This network\" (unspecified)"), ("10.0.0.0/8", "Private (RFC 1918)"), ("100.64.0.0/10", "Shared / CGNAT (RFC 6598)"),
            ("127.0.0.0/8", "Loopback"), ("169.254.0.0/16", "Link-local (APIPA)"), ("172.16.0.0/12", "Private (RFC 1918)"),
            ("192.0.0.0/24", "IETF protocol assignments"), ("192.0.2.0/24", "Documentation (TEST-NET-1)"), ("192.88.99.0/24", "6to4 relay anycast (deprecated)"),
            ("192.168.0.0/16", "Private (RFC 1918)"), ("198.18.0.0/15", "Benchmarking (RFC 2544)"), ("198.51.100.0/24", "Documentation (TEST-NET-2)"),
            ("203.0.113.0/24", "Documentation (TEST-NET-3)"), ("224.0.0.0/4", "Multicast"), ("255.255.255.255/32", "Limited broadcast"),
            ("240.0.0.0/4", "Reserved (future use)"),
            ("::/128", "Unspecified"), ("::1/128", "Loopback"), ("::ffff:0:0/96", "IPv4-mapped"), ("64:ff9b::/96", "NAT64 (RFC 6052)"),
            ("100::/64", "Discard-only (RFC 6666)"), ("2001:db8::/32", "Documentation"), ("2001::/32", "Teredo"), ("2002::/16", "6to4"),
            ("fc00::/7", "Unique local (private, RFC 4193)"), ("fe80::/10", "Link-local"), ("ff00::/8", "Multicast"), ("2000::/3", "Global unicast (public)"),
        }.Select(r => (Parse(r.Item1), r.Item2)),
    ];

    /// <summary>"Private (RFC 1918)", "Loopback", "Shared / CGNAT", "Multicast", "Public"...</summary>
    public static string Classify(IPAddress ip)
    {
        foreach (var (range, label) in Ranges)
            if (range.V4 == (ip.AddressFamily == AddressFamily.InterNetwork) && range.Contains(ip)) return label;
        return ip.AddressFamily == AddressFamily.InterNetwork ? "Public" : "Reserved / unassigned";
    }

    /// <summary>Integer, hex and binary forms (plus the expanded or IPv4-mapped form).</summary>
    public static List<KeyValuePair<string, string>> Conversions(IPAddress ip)
    {
        var v4 = ip.AddressFamily == AddressFamily.InterNetwork;
        var v = ToInt(ip);
        Span<byte> b = stackalloc byte[16];
        ip.TryWriteBytes(b, out var n);
        var bytes = b[..n];
        var bin = new StringBuilder();
        for (var i = 0; i < bytes.Length; i++)
        {
            if (i > 0 && (v4 || i % 2 == 0)) bin.Append(v4 ? '.' : ':');
            bin.Append(Convert.ToString(bytes[i], 2).PadLeft(8, '0'));
        }
        var hex = Convert.ToHexStringLower(bytes);
        var list = new List<KeyValuePair<string, string>>
        {
            new("Integer", v.ToString(CultureInfo.InvariantCulture)),
            new("Hex", "0x" + hex),
            new("Binary", bin.ToString()),
        };
        if (v4) list.Add(new("IPv4-mapped IPv6", "::ffff:" + ip));
        else list.Add(new("Expanded", string.Join(':', Enumerable.Range(0, 8).Select(i => hex.Substring(i * 4, 4)))));
        return list;
    }
}
