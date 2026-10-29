using System.Net;
using System.Net.Sockets;

namespace PostFree.Core.Network;

/// <summary>A record of a <see cref="DnsLookup"/>: "MX", "example.com", 3600, "10 mail.example.com".</summary>
public sealed record DnsRecordInfo(string Type, string Name, uint Ttl, string Data);

/// <summary>The answer of one server: records, time, transport ("UDP", "TCP" when the reply was too big) and the error, if any.</summary>
public sealed record DnsLookupResult(string Server, IReadOnlyList<DnsRecordInfo> Records, double Milliseconds, string Transport, string? Error);

/// <summary>DNS record lookups (A, AAAA, CNAME, MX, NS, TXT, SOA, SRV, CAA, PTR, or all of them) against a chosen server.</summary>
public static class DnsLookup
{
    /// <summary>The types offered, "All" first (every type but PTR and SRV, which need a special name).</summary>
    public static IReadOnlyList<string> Types { get; } = ["All", "A", "AAAA", "CNAME", "MX", "NS", "TXT", "SOA", "SRV", "CAA", "PTR"];

    static readonly string[] AllTypes = ["A", "AAAA", "CNAME", "MX", "NS", "TXT", "SOA", "CAA"];

    /// <summary>
    /// Looks <paramref name="name"/> up on <paramref name="server"/> (an address; empty: the first configured DNS server, else
    /// 1.1.1.1). An address with type PTR (or All) becomes its reverse name. Truncated UDP replies are repeated over TCP.
    /// </summary>
    public static async Task<DnsLookupResult> LookupAsync(string name, string type, string? server = null, int timeoutMs = 3000, CancellationToken ct = default)
    {
        name = HostTools.ParseTarget(name).Host.TrimEnd('.');
        if (name.Length == 0) throw new ArgumentException("Enter a name to look up, such as example.com.");
        IPAddress dns;
        if (string.IsNullOrWhiteSpace(server))
            dns = NetworkInfo.ConfiguredDnsServers().FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? NetworkInfo.ConfiguredDnsServers().FirstOrDefault() ?? IPAddress.Parse("1.1.1.1");
        else if (!IPAddress.TryParse(server.Trim(), out dns!))
            dns = await HostTools.ResolveAsync(server, ct).ConfigureAwait(false);

        var reverse = IPAddress.TryParse(name, out var ip);
        string[] types = reverse ? ["PTR"] : type.Equals("All", StringComparison.OrdinalIgnoreCase) ? AllTypes : [type.ToUpperInvariant()];
        if (reverse) name = ReverseName(ip!);
        else if (types[0] == "PTR") throw new ArgumentException("PTR looks up an address: enter an IP address such as 8.8.8.8.");
        if (!DnsWire.Types.ContainsKey(types[0])) throw new ArgumentException($"Unknown record type {type}.");

        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var answers = await Task.WhenAll(types.Select(t => QueryAsync(dns, name, DnsWire.Types[t], timeoutMs, ct))).ConfigureAwait(false);
        var records = answers.SelectMany(a => a.Records).Distinct().ToList();
        var errors = answers.Select(a => a.Error).Where(e => e is not null).Distinct().ToList();
        // "All": a type the name has no record of answers NOERROR with nothing; only an error every query shares is reported.
        var error = records.Count > 0 ? null : errors.Count > 0 ? string.Join("; ", errors) : $"{name} has no {string.Join(", ", types)} records.";
        return new DnsLookupResult(dns.ToString(), records, NetworkUtil.Ms(start), answers.Any(a => a.Tcp) ? "TCP" : "UDP", error);
    }

    static async Task<(List<DnsRecordInfo> Records, string? Error, bool Tcp)> QueryAsync(IPAddress server, string name, ushort type, int timeoutMs, CancellationToken ct)
    {
        var (reply, _, error) = await DnsWire.QueryAsync(server, name, type, timeoutMs, ct).ConfigureAwait(false);
        var tcp = reply is { Truncated: true };
        if (tcp) (reply, _, error) = await DnsWire.QueryTcpAsync(server, name, type, timeoutMs, ct).ConfigureAwait(false);
        return (reply is null ? [] : [.. reply.Answers.Select(r => new DnsRecordInfo(DnsWire.TypeName(r.Type), r.Name, r.Ttl, r.Data))], error, tcp);
    }

    /// <summary>"8.8.4.4" → "4.4.8.8.in-addr.arpa"; IPv6 → nibbles under ip6.arpa.</summary>
    public static string ReverseName(IPAddress ip)
    {
        var bytes = ip.GetAddressBytes();
        if (bytes.Length == 4) return $"{bytes[3]}.{bytes[2]}.{bytes[1]}.{bytes[0]}.in-addr.arpa";
        var hex = Convert.ToHexStringLower(bytes);
        return string.Join('.', Enumerable.Reverse(hex)) + ".ip6.arpa";
    }
}
