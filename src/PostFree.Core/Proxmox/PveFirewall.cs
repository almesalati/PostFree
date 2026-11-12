using System.Globalization;
using System.Text.Json;

namespace PostFree.Core.Proxmox;

/// <summary>Where a firewall's rules live: the datacenter, a node, a guest, or a security group (whose rules sit at its own path).</summary>
public sealed record PveFirewallScope(string Base, PveFirewallLevel Level)
{
    public static PveFirewallScope Cluster { get; } = new("cluster/firewall", PveFirewallLevel.Cluster);
    public static PveFirewallScope Node(string node) => new($"nodes/{Uri.EscapeDataString(node)}/firewall", PveFirewallLevel.Node);
    public static PveFirewallScope Guest(PveGuest guest) => new($"{guest.Path}/firewall", PveFirewallLevel.Guest);
    public static PveFirewallScope Group(string group) => new($"cluster/firewall/groups/{Uri.EscapeDataString(group)}", PveFirewallLevel.Group);

    public string RulesPath => Level == PveFirewallLevel.Group ? Base : $"{Base}/rules";
    public bool HasOptions => Level != PveFirewallLevel.Group;
    /// <summary>Aliases and IP sets: the datacenter's (for every guest) and each guest's own.</summary>
    public bool HasSets => Level is PveFirewallLevel.Cluster or PveFirewallLevel.Guest;
    public bool HasLog => Level is PveFirewallLevel.Node or PveFirewallLevel.Guest;
}

public enum PveFirewallLevel { Cluster, Node, Guest, Group }

/// <summary>A firewall rule at <see cref="Pos"/> (0 is tried first), every key as text.</summary>
public sealed record PveFirewallRule(int Pos, IReadOnlyDictionary<string, string> All)
{
    public string? Get(string key) => All.GetValueOrDefault(key) is { Length: > 0 } v ? v : null;
    /// <summary>"in", "out", or "group" (a security group's rules, named by <see cref="Action"/>).</summary>
    public string Type => Get("type") ?? "in";
    public string Action => Get("action") ?? "";
    public bool Enabled => Get("enable") == "1";
}

/// <summary>A firewall alias: a name for an address or network.</summary>
public sealed record PveFirewallAlias(string Name, string Cidr, string? Comment);

/// <summary>An IP set's entry; <see cref="NoMatch"/> excludes it.</summary>
public sealed record PveIpSetEntry(string Cidr, bool NoMatch, string? Comment);

/// <summary>A named thing with a comment: an IP set, a security group, a macro (with its description).</summary>
public sealed record PveNamed(string Name, string? Comment);

/// <summary>The options a firewall level has (key, label, kind, Proxmox's default), as its forms show them.</summary>
public sealed record PveFirewallOption(string Key, string Label, PveFirewallOptionKind Kind, string Default, string? Help = null);

public enum PveFirewallOptionKind { Check, Policy, LogLevel }

public static class PveFirewallOptions
{
    public static IReadOnlyList<string> Policies { get; } = ["ACCEPT", "DROP", "REJECT"];
    public static IReadOnlyList<string> LogLevels { get; } = ["nolog", "emerg", "alert", "crit", "err", "warning", "notice", "info", "debug"];

    static readonly PveFirewallOption Enable = new("enable", "Firewall on", PveFirewallOptionKind.Check, "0"),
        In = new("policy_in", "Incoming policy", PveFirewallOptionKind.Policy, "DROP", "What happens to traffic no rule matches"),
        Out = new("policy_out", "Outgoing policy", PveFirewallOptionKind.Policy, "ACCEPT"),
        LogIn = new("log_level_in", "Log incoming", PveFirewallOptionKind.LogLevel, "nolog"),
        LogOut = new("log_level_out", "Log outgoing", PveFirewallOptionKind.LogLevel, "nolog"),
        Ndp = new("ndp", "Allow NDP (IPv6 neighbour discovery)", PveFirewallOptionKind.Check, "1");

    /// <summary>A level's options on <paramref name="version"/> (null: the newest): the forward policy from 8.3, the nftables switch from 8.2.</summary>
    public static IReadOnlyList<PveFirewallOption> For(PveFirewallLevel level, Version? version = null) => level switch
    {
        PveFirewallLevel.Cluster =>
        [
            Enable with { Help = "Turn it on only with a rule that lets you in (8006, 22): the datacenter's firewall covers every node" }, In, Out,
            .. PveFeatures.ForwardRules(version)
                ? (PveFirewallOption[])[new("policy_forward", "Forward policy", PveFirewallOptionKind.Policy, "ACCEPT", "For traffic routed through the nodes (nftables firewall only)")] : [],
            new("ebtables", "ebtables (MAC filtering)", PveFirewallOptionKind.Check, "1"),
        ],
        PveFirewallLevel.Node =>
        [
            Enable with { Default = "1", Help = "Applies when the datacenter's firewall is on" },
            .. PveFeatures.Nftables(version)
                ? (PveFirewallOption[])[new("nftables", "nftables firewall", PveFirewallOptionKind.Check, "0", "Proxmox's newer firewall (proxmox-firewall): needed for forward rules")] : [],
            Ndp, new("nosmurfs", "Drop smurf packets", PveFirewallOptionKind.Check, "1"), new("tcpflags", "Drop illegal TCP flag combinations", PveFirewallOptionKind.Check, "0"), LogIn, LogOut,
        ],
        PveFirewallLevel.Guest =>
        [
            Enable with { Help = "Applies to the network devices with Firewall ticked (Hardware), when the datacenter's firewall is on" }, In, Out,
            new("dhcp", "Allow DHCP", PveFirewallOptionKind.Check, "1"), new("macfilter", "MAC filter (only its own MAC out)", PveFirewallOptionKind.Check, "1"),
            new("ipfilter", "IP filter (only its own addresses out, from ipfilter-net0)", PveFirewallOptionKind.Check, "0"), Ndp,
            new("radv", "Allow router advertisements", PveFirewallOptionKind.Check, "0"), LogIn, LogOut,
        ],
        _ => [],
    };

    /// <summary>
    /// The directions a rule can have at a level: in and out; forward (routed traffic, nftables firewall) on the datacenter and nodes
    /// from 8.3; group (apply a security group) except inside a group.
    /// </summary>
    public static IReadOnlyList<string> Directions(PveFirewallLevel level, Version? version) =>
    [
        "in", "out",
        .. level is PveFirewallLevel.Cluster or PveFirewallLevel.Node && PveFeatures.ForwardRules(version) ? (string[])["forward"] : [],
        .. level == PveFirewallLevel.Group ? (string[])[] : ["group"],
    ];

    /// <summary>
    /// Where a rule goes for "move one down / up": Proxmox puts the rule before what is at <c>moveto</c> (counted with the rule
    /// still in place), so one down is two ahead; null at either end.
    /// </summary>
    public static int? MoveTo(int pos, int count, bool down) => down ? pos + 1 < count ? pos + 2 : null : pos > 0 ? pos - 1 : null;
}

public sealed partial class PveClient
{
    // ---- Rules ----

    public async Task<PveFirewallRule[]> FirewallRulesAsync(PveFirewallScope scope, CancellationToken ct)
    {
        var data = await GetAsync(scope.RulesPath, PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(Flat).Select(a => new PveFirewallRule(int.TryParse(a.GetValueOrDefault("pos"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 0, a))
            .OrderBy(r => r.Pos)];
    }

    /// <summary>Adds a rule (at the top, unless <paramref name="values"/> holds a pos).</summary>
    public async Task CreateFirewallRuleAsync(PveFirewallScope scope, IReadOnlyDictionary<string, string> values, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, scope.RulesPath, values, ct).ConfigureAwait(false);

    public async Task UpdateFirewallRuleAsync(PveFirewallScope scope, int pos, IReadOnlyDictionary<string, string> values, IReadOnlyList<string> delete, string? digest, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [.. values];
        if (delete.Count > 0) form.Add(P("delete", string.Join(',', delete)));
        if (digest is { Length: > 0 }) form.Add(P("digest", digest));
        await CallAsync(HttpMethod.Put, $"{scope.RulesPath}/{pos}", form, ct).ConfigureAwait(false);
    }

    /// <summary>Moves a rule (see <see cref="PveFirewallOptions.MoveTo"/>).</summary>
    public async Task MoveFirewallRuleAsync(PveFirewallScope scope, int pos, int moveTo, string? digest, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [P("moveto", moveTo)];
        if (digest is { Length: > 0 }) form.Add(P("digest", digest));
        await CallAsync(HttpMethod.Put, $"{scope.RulesPath}/{pos}", form, ct).ConfigureAwait(false);
    }

    public async Task DeleteFirewallRuleAsync(PveFirewallScope scope, int pos, string? digest, CancellationToken ct) =>
        await CallAsync(HttpMethod.Delete, digest is { Length: > 0 } ? $"{scope.RulesPath}/{pos}?digest={E(digest)}" : $"{scope.RulesPath}/{pos}", null, ct).ConfigureAwait(false);

    // ---- Options and log ----

    public async Task<IReadOnlyDictionary<string, string>> FirewallOptionsAsync(PveFirewallScope scope, CancellationToken ct) =>
        Flat(await GetAsync($"{scope.Base}/options", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false));

    public async Task SetFirewallOptionsAsync(PveFirewallScope scope, IReadOnlyDictionary<string, string> values, IReadOnlyList<string> delete, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [.. values];
        if (delete.Count > 0) form.Add(P("delete", string.Join(',', delete)));
        await CallAsync(HttpMethod.Put, $"{scope.Base}/options", form, ct).ConfigureAwait(false);
    }

    /// <summary>The firewall log's last <paramref name="lines"/> lines (a node's or a guest's).</summary>
    public async Task<IReadOnlyList<string>> FirewallLogAsync(PveFirewallScope scope, int lines, CancellationToken ct)
    {
        // The log reads from a line number: its total first (beside "data"), then the last lines.
        var head = await RawAsync($"{scope.Base}/log?limit=1&start=0", ct).ConfigureAwait(false);
        var total = int.TryParse(Str(head, "total"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : 0;
        var data = await GetAsync($"{scope.Base}/log?limit={lines}&start={Math.Max(0, total - lines)}", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => Str(e, "t") ?? "").Where(l => l != "no content")];
    }

    // ---- Aliases, IP sets, security groups, macros ----

    public async Task<PveFirewallAlias[]> FirewallAliasesAsync(PveFirewallScope scope, CancellationToken ct)
    {
        var data = await GetAsync($"{scope.Base}/aliases", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveFirewallAlias(Str(e, "name") ?? "", Str(e, "cidr") ?? "", Str(e, "comment"))).OrderBy(a => a.Name, StringComparer.Ordinal)];
    }

    /// <summary>Adds an alias, or (with <paramref name="was"/>) changes one (a rename too).</summary>
    public async Task SaveFirewallAliasAsync(PveFirewallScope scope, string? was, string name, string cidr, string? comment, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [P("cidr", cidr), P("comment", comment ?? "")];
        if (was is null) await CallAsync(HttpMethod.Post, $"{scope.Base}/aliases", [P("name", name), .. form], ct).ConfigureAwait(false);
        else await CallAsync(HttpMethod.Put, $"{scope.Base}/aliases/{E(was)}", was == name ? form : [P("rename", name), .. form], ct).ConfigureAwait(false);
    }

    public async Task DeleteFirewallAliasAsync(PveFirewallScope scope, string name, CancellationToken ct) =>
        await CallAsync(HttpMethod.Delete, $"{scope.Base}/aliases/{E(name)}", null, ct).ConfigureAwait(false);

    public async Task<PveNamed[]> IpSetsAsync(PveFirewallScope scope, CancellationToken ct)
    {
        var data = await GetAsync($"{scope.Base}/ipset", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveNamed(Str(e, "name") ?? "", Str(e, "comment"))).OrderBy(s => s.Name, StringComparer.Ordinal)];
    }

    public async Task CreateIpSetAsync(PveFirewallScope scope, string name, string? comment, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, $"{scope.Base}/ipset", comment is { Length: > 0 } ? [P("name", name), P("comment", comment)] : [P("name", name)], ct).ConfigureAwait(false);

    public async Task DeleteIpSetAsync(PveFirewallScope scope, string name, CancellationToken ct) =>
        await CallAsync(HttpMethod.Delete, $"{scope.Base}/ipset/{E(name)}?force=1", null, ct).ConfigureAwait(false);

    public async Task<PveIpSetEntry[]> IpSetEntriesAsync(PveFirewallScope scope, string name, CancellationToken ct)
    {
        var data = await GetAsync($"{scope.Base}/ipset/{E(name)}", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveIpSetEntry(Str(e, "cidr") ?? "", Str(e, "nomatch") is "1" or "true", Str(e, "comment"))).OrderBy(x => x.Cidr, StringComparer.Ordinal)];
    }

    public async Task AddIpSetEntryAsync(PveFirewallScope scope, string name, string cidr, bool noMatch, string? comment, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [P("cidr", cidr)];
        if (noMatch) form.Add(P("nomatch", true));
        if (comment is { Length: > 0 }) form.Add(P("comment", comment));
        await CallAsync(HttpMethod.Post, $"{scope.Base}/ipset/{E(name)}", form, ct).ConfigureAwait(false);
    }

    public async Task RemoveIpSetEntryAsync(PveFirewallScope scope, string name, string cidr, CancellationToken ct) =>
        await CallAsync(HttpMethod.Delete, $"{scope.Base}/ipset/{E(name)}/{E(cidr)}", null, ct).ConfigureAwait(false);

    public async Task<PveNamed[]> SecurityGroupsAsync(CancellationToken ct)
    {
        var data = await GetAsync("cluster/firewall/groups", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveNamed(Str(e, "group") ?? "", Str(e, "comment"))).OrderBy(g => g.Name, StringComparer.Ordinal)];
    }

    public async Task CreateSecurityGroupAsync(string name, string? comment, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, "cluster/firewall/groups", comment is { Length: > 0 } ? [P("group", name), P("comment", comment)] : [P("group", name)], ct).ConfigureAwait(false);

    public async Task DeleteSecurityGroupAsync(string name, CancellationToken ct) =>
        await CallAsync(HttpMethod.Delete, $"cluster/firewall/groups/{E(name)}", null, ct).ConfigureAwait(false);

    /// <summary>The rule macros (SSH, HTTPS, Ceph…) with what they open.</summary>
    public async Task<PveNamed[]> FirewallMacrosAsync(CancellationToken ct)
    {
        var data = await GetAsync("cluster/firewall/macros", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveNamed(Str(e, "macro") ?? "", Str(e, "descr"))).Where(m => m.Name.Length > 0).OrderBy(m => m.Name, StringComparer.Ordinal)];
    }

    /// <summary>The aliases and IP sets a rule of <paramref name="scope"/> can name ("dc/office", "+dc/admins", "guest/…").</summary>
    public async Task<IReadOnlyList<string>> FirewallRefsAsync(PveFirewallScope scope, CancellationToken ct)
    {
        var path = scope.Level == PveFirewallLevel.Guest ? $"{scope.Base}/refs" : "cluster/firewall/refs";
        var data = await GetAsync(path, PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => Str(e, "ref") is { } r ? Str(e, "type") == "ipset" ? "+" + r : r : null).Where(r => r is not null).Select(r => r!).Order(StringComparer.Ordinal)];
    }
}
