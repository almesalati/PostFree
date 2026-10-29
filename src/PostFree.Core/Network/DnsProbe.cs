using System.Net;

namespace PostFree.Core.Network;

/// <summary>Times one name lookup against each configured DNS server and, optionally, well-known public resolvers.</summary>
public static class DnsProbe
{
    const int TimeoutMs = 2000;

    static readonly (string Address, string Label)[] PublicResolvers =
    [
        ("1.1.1.1", "Cloudflare"),
        ("8.8.8.8", "Google"),
        ("9.9.9.9", "Quad9"),
        ("208.67.222.222", "OpenDNS"),
        ("94.140.14.14", "AdGuard"),
    ];

    /// <summary>Configured servers first, then public ones, each sorted by answer time (failures last). All queries run
    /// in parallel with a 2 s timeout each.</summary>
    public static async Task<IReadOnlyList<DnsServerResult>> BenchmarkAsync(string name, bool includePublic, CancellationToken ct = default)
    {
        var configured = await Task.Run(NetworkInfo.ConfiguredDnsServers, ct).ConfigureAwait(false);
        var targets = new List<(IPAddress Server, string Label, bool IsConfigured)>();
        foreach (var server in configured)
        {
            var known = PublicResolvers.FirstOrDefault(p => p.Address == server.ToString()).Label;
            targets.Add((server, known ?? "Configured", true));
        }
        if (includePublic)
            foreach (var (address, label) in PublicResolvers)
                if (!targets.Any(t => t.Server.ToString() == address)) targets.Add((IPAddress.Parse(address), label, false));

        var results = await Task.WhenAll(targets.Select(async t =>
        {
            var (reply, ms, error) = await DnsWire.QueryAsync(t.Server, name, DnsWire.A, TimeoutMs, ct).ConfigureAwait(false);
            IReadOnlyList<string> answers = reply is null ? [] : [.. reply.Answers.Where(a => a.Type is DnsWire.A or DnsWire.Aaaa).Select(a => a.Data)];
            if (reply is { Rcode: 0, Truncated: true } && answers.Count == 0) error = "Reply truncated (TCP fallback not supported)";
            return new DnsServerResult(t.Server.ToString(), t.Label, t.IsConfigured, reply is null ? null : Math.Round(ms, 1), answers, error);
        })).ConfigureAwait(false);

        return [.. results.OrderBy(r => r.IsConfigured ? 0 : 1).ThenBy(r => r.Error is null ? 0 : 1).ThenBy(r => r.Milliseconds ?? double.MaxValue)];
    }
}
