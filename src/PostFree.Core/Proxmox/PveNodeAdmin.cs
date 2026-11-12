using System.Globalization;
using System.Text.Json;

namespace PostFree.Core.Proxmox;

/// <summary>A package update waiting on a node (<c>/nodes/{n}/apt/update</c>).</summary>
public sealed record PveUpdate(string Package, string? OldVersion, string? Version, string? Title, string? Origin, string? Priority);

/// <summary>An APT repository line of a node's sources (its file and index there identify it).</summary>
public sealed record PveRepository(string Path, int Index, bool Enabled, string Line, string? Comment);

/// <summary>A Proxmox repository the node can turn on with one call ("no-subscription", "enterprise", "test"…); Configured null when it isn't in the sources.</summary>
public sealed record PveStandardRepository(string Handle, string Name, bool? Configured, string? Info);

/// <summary>A node's APT sources: every repository line, the Proxmox ones it can add, and the digest an edit needs.</summary>
public sealed record PveRepositories(IReadOnlyList<PveRepository> Lines, IReadOnlyList<PveStandardRepository> Standard, string? Digest);

/// <summary>A system service of a node (<c>/nodes/{n}/services</c>).</summary>
public sealed record PveService(string Service, string? Description, string? State, string? ActiveState, string? UnitState);

/// <summary>A certificate the node serves (<c>/nodes/{n}/certificates/info</c>).</summary>
public sealed record PveCertificate(string FileName, string? Subject, string? Issuer, DateTimeOffset? NotAfter, string? Fingerprint, IReadOnlyList<string> Names);

/// <summary>A node's DNS settings.</summary>
public sealed record PveDns(string? Search, string? Dns1, string? Dns2, string? Dns3);

/// <summary>A node network interface's configuration: its name, type, and every key as text.</summary>
public sealed record PveInterface(string Iface, string Type, IReadOnlyDictionary<string, string> All)
{
    public string? Get(string key) => All.GetValueOrDefault(key) is { Length: > 0 } v ? v : null;
}

public sealed partial class PveClient
{
    /// <summary>A GET's whole JSON answer (for keys beside <c>data</c>).</summary>
    async Task<JsonElement> RawAsync(string path, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        return doc.RootElement.Clone();
    }

    static IEnumerable<string> Strings(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v)
            ? v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(x => x.ToString()) : v.ValueKind == JsonValueKind.String ? [v.GetString()!] : []
            : [];

    // ---- Updates and repositories ----

    /// <summary>The updates the node's last package index refresh found.</summary>
    public async Task<PveUpdate[]> UpdatesAsync(string node, CancellationToken ct)
    {
        var data = await GetAsync($"nodes/{E(node)}/apt/update", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveUpdate(Str(e, "Package") ?? "", Str(e, "OldVersion"), Str(e, "Version"), Str(e, "Title"), Str(e, "Origin"), Str(e, "Priority")))
            .OrderBy(u => u.Package, StringComparer.Ordinal)];
    }

    /// <summary>Refreshes the node's package index (apt update); the task's UPID.</summary>
    public Task<string> RefreshUpdatesAsync(string node, CancellationToken ct) => TaskAsync(HttpMethod.Post, $"nodes/{E(node)}/apt/update", null, ct);

    public async Task<PveRepositories> RepositoriesAsync(string node, CancellationToken ct)
    {
        var data = await GetAsync($"nodes/{E(node)}/apt/repositories", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        List<PveRepository> lines = [];
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("files", out var files))
            foreach (var file in Items(files))
            {
                var path = Str(file, "path") ?? "";
                if (!file.TryGetProperty("repositories", out var repos)) continue;
                var index = 0;
                foreach (var r in Items(repos))
                {
                    var line = $"{string.Join(' ', Strings(r, "Types"))} {string.Join(' ', Strings(r, "URIs"))} {string.Join(' ', Strings(r, "Suites"))} {string.Join(' ', Strings(r, "Components"))}".Trim();
                    lines.Add(new(path, index++, Str(r, "Enabled") is not ("0" or "false"), line, Str(r, "Comment")?.Trim() is { Length: > 0 } c ? c : null));
                }
            }
        List<PveStandardRepository> standard = [];
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("standard-repos", out var std))
            standard.AddRange(Items(std).Select(r => new PveStandardRepository(Str(r, "handle") ?? "", Str(r, "name") ?? Str(r, "handle") ?? "",
                Str(r, "status") switch { "1" or "true" => true, "0" or "false" => false, _ => null }, Str(r, "info"))));
        return new(lines, standard, Str(data, "digest"));
    }

    /// <summary>Turns a repository line on or off.</summary>
    public async Task SetRepositoryAsync(string node, PveRepository repo, bool enabled, string? digest, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [P("path", repo.Path), P("index", repo.Index), P("enabled", enabled)];
        if (digest is { Length: > 0 }) form.Add(P("digest", digest));
        await CallAsync(HttpMethod.Post, $"nodes/{E(node)}/apt/repositories", form, ct).ConfigureAwait(false);
    }

    /// <summary>Adds a Proxmox repository by its handle ("no-subscription").</summary>
    public async Task AddStandardRepositoryAsync(string node, string handle, string? digest, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [P("handle", handle)];
        if (digest is { Length: > 0 }) form.Add(P("digest", digest));
        await CallAsync(HttpMethod.Put, $"nodes/{E(node)}/apt/repositories", form, ct).ConfigureAwait(false);
    }

    // ---- Services, log, power ----

    public async Task<PveService[]> ServicesAsync(string node, CancellationToken ct)
    {
        var data = await GetAsync($"nodes/{E(node)}/services", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveService(Str(e, "service") ?? Str(e, "name") ?? "", Str(e, "desc"), Str(e, "state"), Str(e, "active-state"), Str(e, "unit-state")))
            .Where(s => s.Service.Length > 0).OrderBy(s => s.Service, StringComparer.Ordinal)];
    }

    /// <summary>"start", "stop", "restart" or "reload" a service; the task's UPID.</summary>
    public Task<string> ServiceAsync(string node, string service, string action, CancellationToken ct) =>
        TaskAsync(HttpMethod.Post, $"nodes/{E(node)}/services/{E(service)}/{action}", null, ct);

    /// <summary>The last <paramref name="lines"/> lines of the node's system journal, oldest first.</summary>
    public async Task<IReadOnlyList<string>> JournalAsync(string node, int lines, CancellationToken ct)
    {
        var data = await GetAsync($"nodes/{E(node)}/journal?lastentries={lines}", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.ToString())];
    }

    /// <summary>Reboots or shuts down a node (<paramref name="command"/> "reboot" or "shutdown").</summary>
    public async Task NodePowerAsync(string node, string command, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, $"nodes/{E(node)}/status", [P("command", command)], ct).ConfigureAwait(false);

    // ---- DNS and time ----

    public async Task<PveDns> DnsAsync(string node, CancellationToken ct)
    {
        var d = await GetAsync($"nodes/{E(node)}/dns", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return new(Str(d, "search"), Str(d, "dns1"), Str(d, "dns2"), Str(d, "dns3"));
    }

    /// <summary>Sets the search domain and up to three servers (a blank one is removed).</summary>
    public async Task SetDnsAsync(string node, PveDns dns, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [P("search", dns.Search ?? "")];
        List<string> delete = [];
        foreach (var (key, value) in (ValueTuple<string, string?>[])[("dns1", dns.Dns1), ("dns2", dns.Dns2), ("dns3", dns.Dns3)])
            if (value is { Length: > 0 }) form.Add(P(key, value));
            else delete.Add(key);
        if (delete.Count > 0) form.Add(P("delete", string.Join(',', delete)));
        await CallAsync(HttpMethod.Put, $"nodes/{E(node)}/dns", form, ct).ConfigureAwait(false);
    }

    /// <summary>The node's time zone and its local time.</summary>
    public async Task<(string TimeZone, DateTimeOffset? Time)> TimeAsync(string node, CancellationToken ct)
    {
        var d = await GetAsync($"nodes/{E(node)}/time", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return (Str(d, "timezone") ?? "", long.TryParse(Str(d, "time"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? DateTimeOffset.FromUnixTimeSeconds(t) : null);
    }

    public async Task SetTimeZoneAsync(string node, string timeZone, CancellationToken ct) =>
        await CallAsync(HttpMethod.Put, $"nodes/{E(node)}/time", [P("timezone", timeZone)], ct).ConfigureAwait(false);

    // ---- Network configuration ----

    /// <summary>The node's interfaces as configured, and the pending changes (a diff of the interfaces file) waiting for Apply; null when none.</summary>
    public async Task<(PveInterface[] Interfaces, string? Changes)> InterfacesAsync(string node, CancellationToken ct)
    {
        var root = await RawAsync($"nodes/{E(node)}/network", ct).ConfigureAwait(false);
        var data = root.TryGetProperty("data", out var d) ? d : default;
        return ([.. Items(data).Select(Flat).Select(a => new PveInterface(a.GetValueOrDefault("iface", ""), a.GetValueOrDefault("type", ""), a)).OrderBy(i => i.Iface, StringComparer.Ordinal)],
            Str(root, "changes") is { Length: > 0 } c ? c : null);
    }

    /// <summary>Adds an interface (<paramref name="values"/>: type, iface and its keys); pending until <see cref="ApplyNetworkAsync"/>.</summary>
    public async Task CreateInterfaceAsync(string node, IReadOnlyDictionary<string, string> values, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, $"nodes/{E(node)}/network", values, ct).ConfigureAwait(false);

    /// <summary>Changes an interface's keys (<paramref name="values"/> holds its type) and deletes <paramref name="delete"/>; pending until applied.</summary>
    public async Task UpdateInterfaceAsync(string node, string iface, IReadOnlyDictionary<string, string> values, IReadOnlyList<string> delete, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [.. values];
        if (delete.Count > 0) form.Add(P("delete", string.Join(',', delete)));
        await CallAsync(HttpMethod.Put, $"nodes/{E(node)}/network/{E(iface)}", form, ct).ConfigureAwait(false);
    }

    public async Task DeleteInterfaceAsync(string node, string iface, CancellationToken ct) =>
        await CallAsync(HttpMethod.Delete, $"nodes/{E(node)}/network/{E(iface)}", null, ct).ConfigureAwait(false);

    /// <summary>Applies the pending network changes (ifreload); the task's UPID.</summary>
    public Task<string> ApplyNetworkAsync(string node, CancellationToken ct) => TaskAsync(HttpMethod.Put, $"nodes/{E(node)}/network", null, ct);

    /// <summary>Drops the pending network changes.</summary>
    public async Task RevertNetworkAsync(string node, CancellationToken ct) => await CallAsync(HttpMethod.Delete, $"nodes/{E(node)}/network", null, ct).ConfigureAwait(false);

    // ---- Certificates ----

    public async Task<PveCertificate[]> CertificatesAsync(string node, CancellationToken ct)
    {
        var data = await GetAsync($"nodes/{E(node)}/certificates/info", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveCertificate(Str(e, "filename") ?? "", Str(e, "subject"), Str(e, "issuer"),
            long.TryParse(Str(e, "notafter"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? DateTimeOffset.FromUnixTimeSeconds(t) : null,
            Str(e, "fingerprint"), [.. Strings(e, "san")]))];
    }

    /// <summary>Installs a custom certificate (PEM chain) and key for the web interface and API; the proxy restarts with it.</summary>
    public async Task UploadCertificateAsync(string node, string certificates, string? key, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [P("certificates", certificates), P("force", true), P("restart", true)];
        if (key is { Length: > 0 }) form.Add(P("key", key));
        await CallAsync(HttpMethod.Post, $"nodes/{E(node)}/certificates/custom", form, ct).ConfigureAwait(false);
    }

    /// <summary>Removes the custom certificate: the node serves its own (or ACME's) again.</summary>
    public async Task DeleteCustomCertificateAsync(string node, CancellationToken ct) =>
        await CallAsync(HttpMethod.Delete, $"nodes/{E(node)}/certificates/custom?restart=1", null, ct).ConfigureAwait(false);

    /// <summary>The node's own settings (<c>/nodes/{n}/config</c>: ACME account and domains, description…), every key as text.</summary>
    public async Task<IReadOnlyDictionary<string, string>> NodeConfigAsync(string node, CancellationToken ct) =>
        Flat(await GetAsync($"nodes/{E(node)}/config", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false));

    public async Task UpdateNodeConfigAsync(string node, IReadOnlyDictionary<string, string> values, IReadOnlyList<string> delete, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [.. values];
        if (delete.Count > 0) form.Add(P("delete", string.Join(',', delete)));
        await CallAsync(HttpMethod.Put, $"nodes/{E(node)}/config", form, ct).ConfigureAwait(false);
    }

    /// <summary>Orders (or renews, with <paramref name="renew"/>) the node's ACME certificate for its configured domains; the task's UPID.</summary>
    public Task<string> OrderAcmeCertificateAsync(string node, bool renew, CancellationToken ct) =>
        TaskAsync(renew ? HttpMethod.Put : HttpMethod.Post, $"nodes/{E(node)}/certificates/acme/certificate", [P("force", true)], ct);

    /// <summary>The cluster's ACME accounts and DNS plugins, by name (set up in Proxmox's Datacenter > ACME).</summary>
    public async Task<(IReadOnlyList<string> Accounts, IReadOnlyList<string> Plugins)> AcmeSetupAsync(CancellationToken ct)
    {
        var accounts = await GetAsync("cluster/acme/account", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        var plugins = await GetAsync("cluster/acme/plugins?type=dns", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return ([.. Items(accounts).Select(a => Str(a, "name") ?? "").Where(n => n.Length > 0)], [.. Items(plugins).Select(p => Str(p, "plugin") ?? "").Where(n => n.Length > 0)]);
    }
}
