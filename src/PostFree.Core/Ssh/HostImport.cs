using PostFree.Core.Infra;

namespace PostFree.Core.Ssh;

/// <summary>One concrete <c>Host</c> of an OpenSSH client config, with what applies to it from every matching block.</summary>
public sealed record SshConfigHost(string Alias, string? HostName, int? Port, string? User, string? IdentityFile, IReadOnlyList<string> ProxyJump);

/// <summary>New hosts from <c>~/.ssh/config</c> or the infrastructure inventory. Nothing is written here: callers save the result.</summary>
public static class HostImport
{
    public static string SshConfigPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");

    /// <summary>
    /// Parses an ssh_config: every concrete alias of a <c>Host</c> line (no wildcards or negation), with HostName, User, Port,
    /// IdentityFile and ProxyJump taken as ssh does: the first value found, block by block in file order, over every block whose
    /// patterns match the alias (so <c>Host *</c> at the end supplies defaults).
    /// </summary>
    // NOTE: Include and Match blocks are skipped (a Match block's settings don't apply to anything); only the five keywords above are read.
    public static IReadOnlyList<SshConfigHost> ParseSshConfig(string text)
    {
        List<(string[] Patterns, List<(string Key, string Value)> Settings)> blocks = [];
        List<(string Key, string Value)> global = [];
        List<(string Key, string Value)>? current = global; // before any Host line: every host's; null inside a Match block
        foreach (var raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var (key, value) = Split(line);
            if (key.Length == 0) continue;
            if (key == "host")
            {
                blocks.Add((Words(value), current = []));
                continue;
            }
            if (key == "match") { current = null; continue; }
            current?.Add((key, value));
        }
        if (global.Count > 0) blocks.Insert(0, (["*"], global));

        List<string> aliases = [];
        foreach (var (patterns, _) in blocks)
            foreach (var p in patterns)
                if (p.IndexOfAny(['*', '?', '!']) < 0 && !aliases.Contains(p, StringComparer.OrdinalIgnoreCase)) aliases.Add(p);

        List<SshConfigHost> hosts = [];
        foreach (var alias in aliases)
        {
            Dictionary<string, string> values = [];
            foreach (var (patterns, settings) in blocks)
            {
                if (!Matches(patterns, alias)) continue;
                foreach (var (k, v) in settings) values.TryAdd(k, v);
            }
            var port = values.TryGetValue("port", out var ps) && int.TryParse(ps, out var p) && p is > 0 and < 65536 ? p : (int?)null;
            var jump = values.GetValueOrDefault("proxyjump") is { } j && !j.Equals("none", StringComparison.OrdinalIgnoreCase)
                ? j.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
            hosts.Add(new SshConfigHost(alias, values.GetValueOrDefault("hostname")?.Replace("%h", alias, StringComparison.Ordinal), port,
                values.GetValueOrDefault("user"), values.GetValueOrDefault("identityfile")?.Replace(@"\\", @"\", StringComparison.Ordinal), jump)); // ssh reads "\\" as "\" ("C:\Users\me")
        }
        return hosts;
    }

    /// <summary>"Key value", "Key=value" or "Key = value"; the key lower-cased, the value unquoted.</summary>
    static (string Key, string Value) Split(string line)
    {
        var at = line.IndexOfAny([' ', '\t', '=']);
        if (at < 0) return (line.ToLowerInvariant(), "");
        var key = line[..at].ToLowerInvariant();
        var rest = line[at..].TrimStart(' ', '\t');
        if (rest.StartsWith('=')) rest = rest[1..].TrimStart(' ', '\t');
        return (key, Unquote(rest.TrimEnd()));
    }

    static string Unquote(string s) => s.Length >= 2 && s[0] == '"' && s[^1] == '"' ? s[1..^1] : s;

    static string[] Words(string value) =>
        [.. value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Select(Unquote)];

    /// <summary>A Host line's patterns match when one positive pattern matches and no negated one does.</summary>
    static bool Matches(string[] patterns, string alias)
    {
        var any = false;
        foreach (var p in patterns)
        {
            if (p.StartsWith('!')) { if (Glob(p.AsSpan(1), alias)) return false; }
            else any |= Glob(p, alias);
        }
        return any;
    }

    /// <summary>ssh_config globs: <c>*</c> any run, <c>?</c> one character, case-insensitive.</summary>
    internal static bool Glob(ReadOnlySpan<char> pattern, ReadOnlySpan<char> text)
    {
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(text[t]))) { p++; t++; }
            else if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = t; }
            else if (star >= 0) { p = star + 1; t = ++mark; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    /// <summary>
    /// Hosts for the config's aliases not in <paramref name="existing"/> yet (by name). ProxyJump names an alias or an existing host
    /// by name, or is <c>[user@]host[:port]</c>, which becomes a host of its own (once).
    /// </summary>
    public static List<HostModel> FromSshConfig(IReadOnlyList<SshConfigHost> entries, IReadOnlyCollection<HostModel> existing)
    {
        List<HostModel> added = [];
        HostModel? Named(string name) =>
            existing.FirstOrDefault(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? added.FirstOrDefault(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase));
        foreach (var e in entries)
        {
            if (Named(e.Alias) is not null) continue;
            added.Add(new HostModel
            {
                Name = e.Alias,
                Address = e.HostName ?? e.Alias,
                Port = e.Port is 22 ? null : e.Port,
                User = e.User,
                Auth = e.IdentityFile is null ? SshAuthKind.DefaultKeys : SshAuthKind.PrivateKey,
                KeyPath = e.IdentityFile,
            });
        }
        foreach (var e in entries)
        {
            if (added.Find(h => h.Name == e.Alias) is not { } host) continue;
            foreach (var hop in e.ProxyJump)
            {
                var jump = Named(hop);
                if (jump is null && ParseJump(hop) is { } spec)
                    added.Add(jump = new HostModel { Name = hop, Address = spec.Host, Port = spec.Port, User = spec.User, Auth = SshAuthKind.DefaultKeys });
                if (jump is not null && jump != host) host.JumpHosts.Add(jump.Id);
            }
        }
        return added;
    }

    /// <summary>"user@host:port", "host:port", "[v6::1]:port" or a bare host.</summary>
    internal static (string? User, string Host, int? Port)? ParseJump(string spec)
    {
        string? user = null;
        if (spec.LastIndexOf('@') is var at and > 0) (user, spec) = (spec[..at], spec[(at + 1)..]);
        int? port = null;
        if (spec.StartsWith('[') && spec.IndexOf(']') is var close and > 0)
        {
            if (spec.Length > close + 2 && spec[close + 1] == ':' && int.TryParse(spec[(close + 2)..], out var p6)) port = p6;
            spec = spec[1..close];
        }
        else if (spec.Count(c => c == ':') == 1 && spec.IndexOf(':') is var colon && int.TryParse(spec[(colon + 1)..], out var p))
            (spec, port) = (spec[..colon], p);
        return spec.Length == 0 ? null : (user, spec, port is 22 ? null : port);
    }

    /// <summary>
    /// Hosts for the inventory's systems and servers that have an address and no host linked to them yet: the first IP of a system
    /// (OS host, hypervisor, VM, container) or of a server-like device's NICs. Tags become labels, notes the description.
    /// </summary>
    public static List<HostModel> FromInfra(InfraInventory inventory, IReadOnlyCollection<HostModel> existing)
    {
        var linked = existing.Where(h => h.InfraItemId is not null).Select(h => h.InfraItemId!.Value).ToHashSet();
        List<HostModel> added = [];
        foreach (var item in inventory.Items)
        {
            if (linked.Contains(item.Id)) continue;
            var (address, os) = item switch
            {
                SystemItem s => (s.Ips.FirstOrDefault(ip => !string.IsNullOrWhiteSpace(ip)), OsOf(s.Os)),
                HardwareItem { Kind: HardwareKind.Server or HardwareKind.Nas or HardwareKind.Desktop or HardwareKind.Laptop } h =>
                    (h.Nics.Select(n => n.Ip).FirstOrDefault(ip => !string.IsNullOrWhiteSpace(ip)), (HostOs?)null),
                HardwareItem { Kind: HardwareKind.Switch or HardwareKind.Router or HardwareKind.Firewall or HardwareKind.AccessPoint } h =>
                    (h.Nics.Select(n => n.Ip).FirstOrDefault(ip => !string.IsNullOrWhiteSpace(ip)), HostOs.Network),
                _ => (null, null),
            };
            if (address is null) continue;
            var host = new HostModel
            {
                Name = item.Name, Address = address.Split('/')[0].Trim(), Os = os, InfraItemId = item.Id,
                Labels = [.. item.Tags], Description = string.IsNullOrWhiteSpace(item.Notes) ? null : item.Notes.Trim(),
                Auth = SshAuthKind.DefaultKeys,
            };
            if (os == HostOs.Windows) host.Protocols = new HostProtocols { Ssh = false, Rdp = new RdpSettings() };
            added.Add(host);
        }
        return added;
    }

    static HostOs? OsOf(string? os) => os?.ToLowerInvariant() switch
    {
        null or "" => null,
        var s when s.Contains("windows", StringComparison.Ordinal) => HostOs.Windows,
        var s when s.Contains("mac", StringComparison.Ordinal) || s.Contains("darwin", StringComparison.Ordinal) => HostOs.MacOs,
        var s when s.Contains("bsd", StringComparison.Ordinal) => HostOs.Bsd,
        var s when s.Contains("ios", StringComparison.Ordinal) || s.Contains("junos", StringComparison.Ordinal) || s.Contains("routeros", StringComparison.Ordinal) => HostOs.Network,
        _ => HostOs.Linux,
    };
}
