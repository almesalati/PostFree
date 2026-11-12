using System.Text;
using System.Text.Json;

namespace PostFree.Core.Proxmox;

/// <summary>An ACME account of the cluster: its name, contact, CA directory and status.</summary>
public sealed record PveAcmeAccount(string Name, string? Contact, string? Directory, string? Status);

/// <summary>A DNS challenge plugin: its id, DNS API ("cf", "route53"…), its settings (KEY=value lines), validation delay.</summary>
public sealed record PveAcmePlugin(string Id, string Type, string? Api, string Data, string? Delay, bool Disabled, string? Digest);

/// <summary>A DNS API a plugin can use, with the settings it reads.</summary>
public sealed record PveAcmeDnsApi(string Id, string Name, IReadOnlyList<string> Fields);

public sealed partial class PveClient
{
    // ---- Accounts ----

    /// <summary>Every ACME account, with its details (one read each: there are few).</summary>
    public async Task<PveAcmeAccount[]> AcmeAccountsAsync(CancellationToken ct)
    {
        var names = Items(await GetAsync("cluster/acme/account", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false))
            .Select(a => Str(a, "name")).Where(n => n is { Length: > 0 }).Select(n => n!).ToList();
        var accounts = await Task.WhenAll(names.Select(async name =>
        {
            var d = await GetAsync($"cluster/acme/account/{E(name)}", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
            var account = d.ValueKind == JsonValueKind.Object && d.TryGetProperty("account", out var a) ? a : default;
            var contact = string.Join(", ", Strings(account, "contact").Select(c => c.StartsWith("mailto:", StringComparison.Ordinal) ? c[7..] : c));
            return new PveAcmeAccount(name, contact.Length > 0 ? contact : null, Str(d, "directory"), Str(account, "status"));
        })).ConfigureAwait(false);
        return [.. accounts.OrderBy(a => a.Name, StringComparer.Ordinal)];
    }

    /// <summary>The CAs Proxmox knows ("Let's Encrypt V2", its staging), by name and directory URL.</summary>
    public async Task<IReadOnlyList<(string Name, string Url)>> AcmeDirectoriesAsync(CancellationToken ct) =>
        [.. Items(await GetAsync("cluster/acme/directories", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false))
            .Select(d => (Str(d, "name") ?? "", Str(d, "url") ?? "")).Where(d => d.Item2.Length > 0)];

    /// <summary>
    /// A CA's terms of service URL, and whether it asks for external account binding: <c>/cluster/acme/meta</c> (7.2 on), else the
    /// older <c>/cluster/acme/tos</c>.
    /// </summary>
    public async Task<(string? TermsOfService, bool NeedsEab)> AcmeMetaAsync(string directory, CancellationToken ct)
    {
        try
        {
            var meta = await GetAsync($"cluster/acme/meta?directory={E(directory)}", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
            return (Str(meta, "termsOfService"), Str(meta, "externalAccountRequired") is "1" or "true");
        }
        catch (PveApiException ex) when ((int)ex.Status is 404 or 501)
        {
            return (await CallAsync(HttpMethod.Get, $"cluster/acme/tos?directory={E(directory)}", null, ct).ConfigureAwait(false), false);
        }
    }

    /// <summary>Registers an account with a CA (accepting its terms); <paramref name="eabKid"/> and <paramref name="eabKey"/> when the CA asks for them. The task's UPID.</summary>
    public Task<string> RegisterAcmeAccountAsync(string name, string email, string directory, string? termsOfService, CancellationToken ct, string? eabKid = null, string? eabKey = null)
    {
        List<KeyValuePair<string, string>> form = [P("name", name), P("contact", email), P("directory", directory)];
        if (termsOfService is { Length: > 0 }) form.Add(P("tos_url", termsOfService));
        if (eabKid is { Length: > 0 }) form.Add(P("eab-kid", eabKid));
        if (eabKey is { Length: > 0 }) form.Add(P("eab-hmac-key", eabKey));
        return TaskAsync(HttpMethod.Post, "cluster/acme/account", form, ct);
    }

    /// <summary>Changes an account's contact email; the task's UPID.</summary>
    public Task<string> UpdateAcmeAccountAsync(string name, string email, CancellationToken ct) =>
        TaskAsync(HttpMethod.Put, $"cluster/acme/account/{E(name)}", [P("contact", email)], ct);

    /// <summary>Deactivates an account with its CA and removes it; the task's UPID.</summary>
    public Task<string> DeactivateAcmeAccountAsync(string name, CancellationToken ct) => TaskAsync(HttpMethod.Delete, $"cluster/acme/account/{E(name)}", null, ct);

    // ---- DNS plugins ----

    /// <summary>A plugin's settings as Proxmox keeps them (base64 of KEY=value lines) as plain lines.</summary>
    internal static string PluginData(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(stored));
            if (text.Contains('=', StringComparison.Ordinal) && !text.Contains('�', StringComparison.Ordinal)) return text.Trim();
        }
        catch (FormatException) { }
        return stored.Trim();
    }

    public async Task<PveAcmePlugin[]> AcmePluginsAsync(CancellationToken ct)
    {
        var data = await GetAsync("cluster/acme/plugins", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveAcmePlugin(Str(e, "plugin") ?? "", Str(e, "type") ?? "", Str(e, "api"), PluginData(Str(e, "data")), Str(e, "validation-delay"),
            Str(e, "disable") == "1", Str(e, "digest"))).Where(p => p.Id.Length > 0 && p.Type == "dns").OrderBy(p => p.Id, StringComparer.Ordinal)];
    }

    /// <summary>The DNS APIs a plugin can use (acme.sh's), with the settings each reads.</summary>
    public async Task<PveAcmeDnsApi[]> AcmeDnsApisAsync(CancellationToken ct)
    {
        var data = await GetAsync("cluster/acme/challenge-schema", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Where(e => Str(e, "type") is null or "dns").Select(e =>
        {
            var schema = e.TryGetProperty("schema", out var s) ? s : default;
            var fields = schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("fields", out var f) && f.ValueKind == JsonValueKind.Object
                ? f.EnumerateObject().Select(p => p.Name).ToArray() : [];
            return new PveAcmeDnsApi(Str(e, "id") ?? "", Str(e, "name") ?? Str(e, "id") ?? "", fields);
        }).Where(a => a.Id.Length > 0).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Adds or (<paramref name="create"/> false) changes a DNS plugin; <paramref name="data"/> is its KEY=value lines.</summary>
    public async Task SaveAcmePluginAsync(string id, string api, string data, string? delay, bool disabled, bool create, CancellationToken ct, string? digest = null)
    {
        List<KeyValuePair<string, string>> form = [P("api", api), P("data", Convert.ToBase64String(Encoding.UTF8.GetBytes(data.Trim() + "\n"))), P("disable", disabled)];
        if (delay is { Length: > 0 }) form.Add(P("validation-delay", delay));
        if (digest is { Length: > 0 }) form.Add(P("digest", digest));
        if (create) await CallAsync(HttpMethod.Post, "cluster/acme/plugins", [P("id", id), P("type", "dns"), .. form], ct).ConfigureAwait(false);
        else await CallAsync(HttpMethod.Put, $"cluster/acme/plugins/{E(id)}", form, ct).ConfigureAwait(false);
    }

    public async Task DeleteAcmePluginAsync(string id, CancellationToken ct) => await CallAsync(HttpMethod.Delete, $"cluster/acme/plugins/{E(id)}", null, ct).ConfigureAwait(false);
}
