using System.Globalization;
using System.Net;
using System.Text.Json;

namespace PostFree.Core.Proxmox;

/// <summary>A user of the cluster (<c>/access/users</c>): "name@realm", its details, groups and API tokens.</summary>
public sealed record PveUser(string UserId, bool Enabled, DateTimeOffset? Expire, string? FirstName, string? LastName, string? Email, string? Comment,
    IReadOnlyList<string> Groups, IReadOnlyList<PveToken> Tokens)
{
    public string Realm => UserId.LastIndexOf('@') is var at and >= 0 ? UserId[(at + 1)..] : "";
}

/// <summary>An API token of a user: its id ("ci"), comment, expiry, and whether it has its own permissions (privilege separation).</summary>
public sealed record PveToken(string TokenId, string? Comment, DateTimeOffset? Expire, bool PrivilegeSeparated);

/// <summary>A user group and its members.</summary>
public sealed record PveUserGroup(string GroupId, string? Comment, IReadOnlyList<string> Users);

/// <summary>A role: the privileges it grants; Proxmox's own roles can't change.</summary>
public sealed record PveRole(string RoleId, IReadOnlyList<string> Privileges, bool BuiltIn);

/// <summary>A permission: on <see cref="Path"/>, <see cref="Who"/> (a user, group or token, by <see cref="Kind"/>) has <see cref="Role"/>.</summary>
public sealed record PvePermission(string Path, string Kind, string Who, string Role, bool Propagate);

/// <summary>A second factor of a user: TOTP, WebAuthn, recovery keys, Yubico.</summary>
public sealed record PveTfaEntry(string UserId, string Id, string Type, string? Description, DateTimeOffset? Created, bool Enabled);

/// <summary>A realm type the cluster can add, and its own fields (as the Proxmox UI asks for them).</summary>
public sealed record PveRealmType(string Type, string Name, IReadOnlyList<PveStorageField> Fields);

public static class PveRealmTypes
{
    static readonly PveStorageField Server = new("server1", "Server", "ldap.example.com"), Fallback = new("server2", "Fallback server", "", false),
        Port = new("port", "Port", "389 or 636", false), Mode = new("mode", "Mode", "ldap, ldaps or ldap+starttls", false, Help: "ldaps or ldap+starttls to encrypt"),
        Verify = new("verify", "Verify the certificate (1)", "1", false), BindDn = new("bind_dn", "Bind user", "cn=proxmox,ou=services,dc=example,dc=com", false),
        Password = new("password", "Bind password", "", false, Secret: true);

    public static IReadOnlyList<PveRealmType> All { get; } =
    [
        new("ldap", "LDAP", [Server, Fallback, Port, Mode, Verify, new("base_dn", "Base DN", "ou=people,dc=example,dc=com"), new("user_attr", "User attribute", "uid"), BindDn, Password,
            new("filter", "User filter", "(objectClass=person)", false), new("group_dn", "Group base DN", "ou=groups,dc=example,dc=com", false),
            new("group_filter", "Group filter", "(objectClass=groupOfNames)", false)]),
        new("ad", "Active Directory", [Server, Fallback, Port, Mode, Verify, new("domain", "Domain", "example.com"), new("base_dn", "Base DN (for sync)", "dc=example,dc=com", false), BindDn, Password]),
        new("openid", "OpenID Connect", [new("issuer-url", "Issuer URL", "https://login.example.com/realms/main"), new("client-id", "Client ID", "proxmox"),
            new("client-key", "Client secret", "", false, Secret: true), new("username-claim", "User name claim", "subject, username or email", false),
            new("scopes", "Scopes", "email profile", false), new("autocreate", "Create users on first sign-in (1)", "0", false), new("prompt", "Prompt", "login", false),
            new("acr-values", "ACR values", "", false)]),
    ];

    public static PveRealmType Of(string type) => All.FirstOrDefault(t => t.Type == type) ?? new(type, type, []);
}

/// <summary>A resource pool.</summary>
public sealed record PvePool(string PoolId, string? Comment);

/// <summary>An authentication realm ("pam", "pve", an LDAP or OpenID one).</summary>
public sealed record PveRealm(string Realm, string Type, string? Comment);

public sealed partial class PveClient
{
    static DateTimeOffset? Expiry(string? unix) =>
        long.TryParse(unix, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) && t > 0 ? DateTimeOffset.FromUnixTimeSeconds(t) : null;

    static IReadOnlyList<string> List(JsonElement e, string key) =>
        [.. Strings(e, key).SelectMany(s => s.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Order(StringComparer.Ordinal)];

    // ---- Users and tokens ----

    public async Task<PveUser[]> UsersAsync(CancellationToken ct)
    {
        var data = await GetAsync("access/users?full=1", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveUser(Str(e, "userid") ?? "", Str(e, "enable") is not ("0" or "false"), Expiry(Str(e, "expire")), Str(e, "firstname"), Str(e, "lastname"),
            Str(e, "email"), Str(e, "comment"), List(e, "groups"),
            e.TryGetProperty("tokens", out var tokens) ? [.. Items(tokens).Select(t => new PveToken(Str(t, "tokenid") ?? "", Str(t, "comment"), Expiry(Str(t, "expire")), Str(t, "privsep") is not ("0" or "false")))
                .OrderBy(t => t.TokenId, StringComparer.Ordinal)] : []))
            .Where(u => u.UserId.Length > 0).OrderBy(u => u.UserId, StringComparer.Ordinal)];
    }

    /// <summary>Adds a user (<paramref name="values"/>: userid and its keys; a password only for the pve realm).</summary>
    public async Task CreateUserAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, "access/users", values, ct).ConfigureAwait(false);

    /// <summary>Changes a user's keys (email, names, groups, expire, enable, comment); "" clears one.</summary>
    public async Task UpdateUserAsync(string userId, IReadOnlyDictionary<string, string> values, CancellationToken ct) =>
        await CallAsync(HttpMethod.Put, $"access/users/{E(userId)}", values, ct).ConfigureAwait(false);

    public async Task DeleteUserAsync(string userId, CancellationToken ct) => await CallAsync(HttpMethod.Delete, $"access/users/{E(userId)}", null, ct).ConfigureAwait(false);

    /// <summary>Sets a user's password (pve and pam realms); <paramref name="confirmation"/> is the signed-in user's own password, which recent versions ask for.</summary>
    public async Task SetPasswordAsync(string userId, string password, string? confirmation, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [P("userid", userId), P("password", password)];
        if (confirmation is { Length: > 0 }) form.Add(P("confirmation-password", confirmation));
        await CallAsync(HttpMethod.Put, "access/password", form, ct).ConfigureAwait(false);
    }

    /// <summary>Makes an API token; its full id ("user@pam!ci") and its secret, which Proxmox shows only this once.</summary>
    public async Task<(string FullId, string Secret)> CreateTokenAsync(string userId, string tokenId, string? comment, DateTimeOffset? expire, bool privilegeSeparated, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [P("privsep", privilegeSeparated)];
        if (comment is { Length: > 0 }) form.Add(P("comment", comment));
        if (expire is { } x) form.Add(P("expire", x.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
        var data = await WriteAsync(HttpMethod.Post, $"access/users/{E(userId)}/token/{E(tokenId)}", form, PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return (Str(data, "full-tokenid") ?? $"{userId}!{tokenId}", Str(data, "value") ?? throw new PveApiException(HttpStatusCode.OK, "Proxmox sent no token secret."));
    }

    public async Task DeleteTokenAsync(string userId, string tokenId, CancellationToken ct) =>
        await CallAsync(HttpMethod.Delete, $"access/users/{E(userId)}/token/{E(tokenId)}", null, ct).ConfigureAwait(false);

    public async Task<PveRealm[]> RealmsAsync(CancellationToken ct)
    {
        var data = await GetAsync("access/domains", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveRealm(Str(e, "realm") ?? "", Str(e, "type") ?? "", Str(e, "comment"))).Where(r => r.Realm.Length > 0)];
    }

    // ---- Groups and roles ----

    public async Task<PveUserGroup[]> UserGroupsAsync(CancellationToken ct)
    {
        var data = await GetAsync("access/groups", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveUserGroup(Str(e, "groupid") ?? "", Str(e, "comment"), List(e, "users"))).OrderBy(g => g.GroupId, StringComparer.Ordinal)];
    }

    public async Task CreateUserGroupAsync(string groupId, string? comment, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, "access/groups", comment is { Length: > 0 } ? [P("groupid", groupId), P("comment", comment)] : [P("groupid", groupId)], ct).ConfigureAwait(false);

    public async Task UpdateUserGroupAsync(string groupId, string comment, CancellationToken ct) =>
        await CallAsync(HttpMethod.Put, $"access/groups/{E(groupId)}", [P("comment", comment)], ct).ConfigureAwait(false);

    public async Task DeleteUserGroupAsync(string groupId, CancellationToken ct) => await CallAsync(HttpMethod.Delete, $"access/groups/{E(groupId)}", null, ct).ConfigureAwait(false);

    public async Task<PveRole[]> RolesAsync(CancellationToken ct)
    {
        var data = await GetAsync("access/roles", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveRole(Str(e, "roleid") ?? "", List(e, "privs"), Str(e, "special") is "1" or "true")).OrderBy(r => r.RoleId, StringComparer.Ordinal)];
    }

    public async Task CreateRoleAsync(string roleId, IEnumerable<string> privileges, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, "access/roles", [P("roleid", roleId), P("privs", string.Join(',', privileges))], ct).ConfigureAwait(false);

    public async Task UpdateRoleAsync(string roleId, IEnumerable<string> privileges, CancellationToken ct) =>
        await CallAsync(HttpMethod.Put, $"access/roles/{E(roleId)}", [P("privs", string.Join(',', privileges))], ct).ConfigureAwait(false);

    public async Task DeleteRoleAsync(string roleId, CancellationToken ct) => await CallAsync(HttpMethod.Delete, $"access/roles/{E(roleId)}", null, ct).ConfigureAwait(false);

    // ---- Permissions ----

    public async Task<PvePermission[]> PermissionsAsync(CancellationToken ct)
    {
        var data = await GetAsync("access/acl", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PvePermission(Str(e, "path") ?? "", Str(e, "type") ?? "", Str(e, "ugid") ?? "", Str(e, "roleid") ?? "", Str(e, "propagate") is not ("0" or "false")))
            .OrderBy(p => p.Path, StringComparer.Ordinal).ThenBy(p => p.Who, StringComparer.Ordinal)];
    }

    /// <summary>Grants (or with <paramref name="remove"/> takes back) <paramref name="role"/> on <paramref name="path"/> to a user, group or token (<paramref name="kind"/> "user", "group", "token").</summary>
    public async Task SetPermissionAsync(string path, string kind, string who, string role, bool propagate, bool remove, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [P("path", path), P("roles", role), P(kind switch { "group" => "groups", "token" => "tokens", _ => "users" }, who), P("propagate", propagate)];
        if (remove) form.Add(P("delete", true));
        await CallAsync(HttpMethod.Put, "access/acl", form, ct).ConfigureAwait(false);
    }

    // ---- Pools ----

    public async Task<PvePool[]> PoolsAsync(CancellationToken ct)
    {
        var data = await GetAsync("pools", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PvePool(Str(e, "poolid") ?? "", Str(e, "comment"))).Where(p => p.PoolId.Length > 0).OrderBy(p => p.PoolId, StringComparer.Ordinal)];
    }

    public async Task CreatePoolAsync(string poolId, string? comment, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, "pools", comment is { Length: > 0 } ? [P("poolid", poolId), P("comment", comment)] : [P("poolid", poolId)], ct).ConfigureAwait(false);

    /// <summary>
    /// Changes a pool: its comment, and guests (<paramref name="vmIds"/>) and storages added, or with <paramref name="remove"/> taken
    /// out. <c>PUT /pools</c> from 8.1 (<paramref name="version"/>), <c>PUT /pools/{poolid}</c> before.
    /// </summary>
    public async Task UpdatePoolAsync(string poolId, CancellationToken ct, string? comment = null, IReadOnlyList<int>? vmIds = null, IReadOnlyList<string>? storages = null, bool remove = false,
        Version? version = null)
    {
        var byQuery = PveFeatures.PoolsByQuery(version);
        List<KeyValuePair<string, string>> form = byQuery ? [P("poolid", poolId)] : [];
        if (comment is not null) form.Add(P("comment", comment));
        if (vmIds is { Count: > 0 }) form.Add(P("vms", string.Join(',', vmIds)));
        if (storages is { Count: > 0 }) form.Add(P("storage", string.Join(',', storages)));
        if (remove) form.Add(P("delete", true));
        await CallAsync(HttpMethod.Put, byQuery ? "pools" : $"pools/{E(poolId)}", form, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes an empty pool (<c>DELETE /pools?poolid=</c> from 8.1, <c>/pools/{poolid}</c> before).</summary>
    public async Task DeletePoolAsync(string poolId, CancellationToken ct, Version? version = null) =>
        await CallAsync(HttpMethod.Delete, PveFeatures.PoolsByQuery(version) ? $"pools?poolid={E(poolId)}" : $"pools/{E(poolId)}", null, ct).ConfigureAwait(false);

    // ---- Realms ----

    /// <summary>A realm's settings, every key as text.</summary>
    public async Task<IReadOnlyDictionary<string, string>> RealmConfigAsync(string realm, CancellationToken ct) =>
        Flat(await GetAsync($"access/domains/{E(realm)}", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false));

    /// <summary>Adds a realm (<paramref name="values"/>: realm, type and its keys).</summary>
    public async Task CreateRealmAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, "access/domains", values, ct).ConfigureAwait(false);

    public async Task UpdateRealmAsync(string realm, IReadOnlyDictionary<string, string> values, IReadOnlyList<string> delete, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [.. values];
        if (delete.Count > 0) form.Add(P("delete", string.Join(',', delete)));
        await CallAsync(HttpMethod.Put, $"access/domains/{E(realm)}", form, ct).ConfigureAwait(false);
    }

    public async Task DeleteRealmAsync(string realm, CancellationToken ct) => await CallAsync(HttpMethod.Delete, $"access/domains/{E(realm)}", null, ct).ConfigureAwait(false);

    /// <summary>
    /// Reads an LDAP or AD realm's users and groups into Proxmox (<paramref name="scope"/> "users", "groups", "both"); with
    /// <paramref name="removeVanished"/>, users and groups gone from the directory go here too. The task's UPID.
    /// </summary>
    public Task<string> SyncRealmAsync(string realm, string scope, bool removeVanished, bool enableNew, bool dryRun, CancellationToken ct) =>
        TaskAsync(HttpMethod.Post, $"access/domains/{E(realm)}/sync",
            [P("scope", scope), P("enable-new", enableNew), P("dry-run", dryRun), P("remove-vanished", removeVanished ? "acl;entry;properties" : "none")], ct);

    // ---- Second factors ----

    /// <summary>Every user's second factors, and the users locked out after too many wrong codes.</summary>
    public async Task<(PveTfaEntry[] Entries, IReadOnlySet<string> Locked)> TfaAsync(CancellationToken ct)
    {
        var data = await GetAsync("access/tfa", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        List<PveTfaEntry> entries = [];
        HashSet<string> locked = new(StringComparer.Ordinal);
        foreach (var user in Items(data))
        {
            var id = Str(user, "userid") ?? "";
            if (Str(user, "totp-locked") is "1" or "true" || Expiry(Str(user, "tfa-locked-until")) is { } until && until > DateTimeOffset.UtcNow) locked.Add(id);
            if (user.TryGetProperty("entries", out var list))
                entries.AddRange(Items(list).Select(e => new PveTfaEntry(id, Str(e, "id") ?? "", Str(e, "type") ?? "", Str(e, "description"), Expiry(Str(e, "created")),
                    Str(e, "enable") is not ("0" or "false"))));
        }
        return ([.. entries.OrderBy(e => e.UserId, StringComparer.Ordinal).ThenBy(e => e.Created)], locked);
    }

    /// <summary>Removes a user's second factor; <paramref name="password"/> is the signed-in user's own, which Proxmox may ask for.</summary>
    public async Task DeleteTfaAsync(string userId, string id, string? password, CancellationToken ct) =>
        await CallAsync(HttpMethod.Delete, password is { Length: > 0 } ? $"access/tfa/{E(userId)}/{E(id)}?password={E(password)}" : $"access/tfa/{E(userId)}/{E(id)}", null, ct)
            .ConfigureAwait(false);

    /// <summary>Lifts a lock-out after too many wrong second-factor codes.</summary>
    public async Task UnlockTfaAsync(string userId, CancellationToken ct) => await CallAsync(HttpMethod.Put, $"access/users/{E(userId)}/unlock-tfa", null, ct).ConfigureAwait(false);
}
