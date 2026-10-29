using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PostFree.Core.Network;

/// <summary>One whois server's answer.</summary>
public sealed record WhoisReply(string Server, string Text);

/// <summary>A whois lookup: the servers asked in order (IANA, then each referral) and the key facts found in their answers.</summary>
public sealed record WhoisResult(string Query, IReadOnlyList<WhoisReply> Replies, IReadOnlyList<(string Label, string Value)> Summary);

/// <summary>Whois (RFC 3912, TCP 43) for domains and IP addresses: starts at whois.iana.org and follows referrals.</summary>
public static class Whois
{
    const int Port = 43, TimeoutMs = 10_000, MaxReplyBytes = 1 << 20, MaxReferrals = 3;

    /// <summary>Summary fields: label, then the keys that carry it in the registries' different formats (first match wins,
    /// the most specific server first; "*" collects every value).</summary>
    static readonly (string Label, string[] Keys)[] Fields =
    [
        ("Domain", ["Domain Name", "domain"]),
        ("Registrar", ["Registrar", "registrar", "Sponsoring Registrar"]),
        ("Created", ["Creation Date", "created", "Registered on", "Registration Time", "RegDate"]),
        ("Updated", ["Updated Date", "changed", "last-modified", "Last updated", "Updated"]),
        ("Expires", ["Registry Expiry Date", "Registrar Registration Expiration Date", "Expiry date", "paid-till", "expires", "Expiration Time"]),
        ("*Status", ["Domain Status", "status"]),
        ("*Name servers", ["Name Server", "nserver", "Nameservers"]),
        ("DNSSEC", ["DNSSEC", "dnssec"]),
        ("Network", ["CIDR", "inetnum", "inet6num", "NetRange", "route"]),
        ("Network name", ["NetName", "netname"]),
        ("Organisation", ["OrgName", "org-name", "Organization", "descr", "owner"]),
        ("Country", ["Country", "country"]),
        ("Origin AS", ["OriginAS", "origin"]),
        ("Abuse contact", ["OrgAbuseEmail", "abuse-mailbox", "Registrar Abuse Contact Email"]),
    ];

    public static async Task<WhoisResult> LookupAsync(string input, CancellationToken ct = default)
    {
        var query = QueryFor(input);
        if (query.Length == 0) throw new ArgumentException("Enter a domain or an IP address.");
        var replies = new List<WhoisReply>();
        var server = "whois.iana.org";
        for (var i = 0; i <= MaxReferrals && server is not null; i++)
        {
            string text;
            try { text = await QueryAsync(server, query, ct).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or SocketException or TimeoutException && replies.Count > 0)
            {
                replies.Add(new WhoisReply(server, $"(No answer: {e.Message})"));
                break;
            }
            server = Record(server, text);
            // NOTE: IANA names no whois server for some TLDs (uk) although the registry runs one; whois.nic.<tld> is the usual name.
            // Upgrade: RDAP (the IANA bootstrap file), which most registries now prefer.
            if (server is null && replies.Count == 1 && IsTldRecord(text, query)) server = "whois.nic." + query[(query.LastIndexOf('.') + 1)..];
        }
        return new WhoisResult(query, replies, Summarize(replies, query));

        string? Record(string from, string text)
        {
            replies.Add(new WhoisReply(from, text));
            var next = Referral(text);
            return next is null || replies.Any(r => r.Server.Equals(next, StringComparison.OrdinalIgnoreCase)) ? null : next;
        }
    }

    /// <summary>What to ask: an address as it is; a host name cut to its registered domain ("www.bbc.co.uk" → "bbc.co.uk").</summary>
    // NOTE: the registered domain is the last two labels, or three under a two-letter country code with a short second level
    // (co.uk, com.au); a few names cut wrongly (www.t.co). Upgrade: the Public Suffix List.
    internal static string QueryFor(string input)
    {
        var host = HostTools.ParseTarget(input).Host.TrimEnd('.').ToLowerInvariant();
        if (IPAddress.TryParse(host, out _)) return host;
        var labels = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length <= 2) return string.Join('.', labels);
        var take = labels[^1].Length == 2 && labels[^2].Length <= 3 ? 3 : 2;
        return string.Join('.', labels[^take..]);
    }

    /// <summary>The next server named in a reply: IANA's "refer:", a registry's "Registrar WHOIS Server:", ARIN's "ReferralServer:".</summary>
    internal static string? Referral(string text)
    {
        foreach (var (key, value) in Pairs(text))
        {
            if (!key.Equals("refer", StringComparison.OrdinalIgnoreCase) && !key.Equals("Registrar WHOIS Server", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("ReferralServer", StringComparison.OrdinalIgnoreCase) && !key.Equals("whois", StringComparison.OrdinalIgnoreCase))
                continue;
            if (value.StartsWith("rwhois:", StringComparison.OrdinalIgnoreCase)) continue;
            var host = value.StartsWith("whois://", StringComparison.OrdinalIgnoreCase) ? value[8..] : value;
            host = host.Split([':', '/'], 2)[0].Trim();
            if (host.Contains('.', StringComparison.Ordinal) && !host.Contains(' ', StringComparison.Ordinal)) return host;
        }
        return null;
    }

    /// <summary>IANA's answer is the record of the query's top-level domain ("domain: UK"), not of the name itself.</summary>
    static bool IsTldRecord(string text, string query) =>
        !IPAddress.TryParse(query, out _) && Pairs(text).FirstOrDefault(p => p.Key.Equals("domain", StringComparison.OrdinalIgnoreCase)).Value is { } domain
        && domain.Equals(query[(query.LastIndexOf('.') + 1)..], StringComparison.OrdinalIgnoreCase);

    static IEnumerable<(string Key, string Value)> Pairs(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '%' or '#' or '>') continue;
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || colon == line.Length - 1) continue;
            var value = line[(colon + 1)..].Trim();
            if (value.Length > 0) yield return (line[..colon].Trim(), value);
        }
    }

    internal static IReadOnlyList<(string Label, string Value)> Summarize(IReadOnlyList<WhoisReply> replies, string query)
    {
        var result = new List<(string, string)>();
        foreach (var (label, keys) in Fields)
        {
            var all = label.StartsWith('*');
            // The most specific server first; IANA's own answer last, and not at all when it is the TLD's record.
            foreach (var reply in replies.Where((r, i) => i > 0 || !IsTldRecord(r.Text, query)).Reverse())
            {
                var values = Pairs(reply.Text).Where(p => keys.Contains(p.Key, StringComparer.OrdinalIgnoreCase)).Select(p => p.Value)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (values.Count == 0) continue;
                result.Add((all ? label[1..] : label, all ? string.Join(", ", values.Select(v => v.Split(' ')[0])) : values[0]));
                break;
            }
        }
        return result;
    }

    static async Task<string> QueryAsync(string server, string query, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeoutMs);
        try
        {
            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(server, Port, cts.Token).ConfigureAwait(false);
            await socket.SendAsync(Encoding.UTF8.GetBytes(query + "\r\n"), SocketFlags.None, cts.Token).ConfigureAwait(false);
            using var received = new MemoryStream();
            var buffer = new byte[8192];
            int n;
            while (received.Length < MaxReplyBytes && (n = await socket.ReceiveAsync(buffer, SocketFlags.None, cts.Token).ConfigureAwait(false)) > 0)
                received.Write(buffer, 0, n);
            return Encoding.UTF8.GetString(received.GetBuffer(), 0, (int)received.Length).Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{server} didn't answer within {TimeoutMs / 1000} s.");
        }
        catch (SocketException e)
        {
            throw new IOException($"Couldn't reach {server}: {e.Message}", e);
        }
    }
}
