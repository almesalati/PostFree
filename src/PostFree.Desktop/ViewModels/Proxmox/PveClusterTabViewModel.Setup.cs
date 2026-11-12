using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

public sealed record PveRealmRow(PveRealm Realm)
{
    public string Name => Realm.Realm;
    public string Kind => PveRealmTypes.Of(Realm.Type).Name is var n && n != Realm.Type ? n : Realm.Type switch { "pam" => "Linux PAM", "pve" => "Proxmox VE", _ => Realm.Type };
    public string Comment => Realm.Comment ?? "";
    /// <summary>pam and pve come with Proxmox: they stay.</summary>
    public bool IsBuiltIn => Realm.Type is "pam" or "pve";
    public bool CanSync => Realm.Type is "ldap" or "ad";
}

public sealed record PveAcmeAccountRow(PveAcmeAccount Account)
{
    public string Name => Account.Name;
    public string Detail => string.Join(" · ", new[] { Account.Contact, Account.Status, Account.Directory }.Where(x => !string.IsNullOrEmpty(x)));
}

public sealed record PveAcmePluginRow(PveAcmePlugin Plugin)
{
    public string Name => Plugin.Id;
    public string Detail => string.Join(" · ", new[] { Plugin.Api, Plugin.Delay is { } d ? $"waits {d} s" : null, Plugin.Disabled ? "disabled" : null }.Where(x => x is not null));
}

public sealed record PveMappingRow(PveMapping Mapping)
{
    public string Name => Mapping.Id;
    public string Kind => Mapping.Kind.ToUpperInvariant();
    public string Devices => string.Join(", ", Mapping.Nodes.Select(n => $"{n}: {Mapping.DeviceOn(n)}"));
    public string Description => Mapping.Description ?? "";
}

/// <summary>
/// The Datacenter tab's setup sections: Realms (LDAP, Active Directory, OpenID Connect: add, edit, sync, remove), ACME (accounts
/// with a CA, DNS challenge plugins) and Resource mappings (a name for a USB or PCI device on each node, Proxmox 8), plus each
/// user's second factors in Users.
/// </summary>
public sealed partial class PveClusterTabViewModel
{
    public const int RealmsTab = 10, AcmeTab = 11, MappingsTab = 12;

    [ObservableProperty] public partial IReadOnlyList<PveRealmRow> Realms { get; private set; } = [];
    [ObservableProperty] public partial PveRealmRow? SelectedRealm { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveAcmeAccountRow> AcmeAccounts { get; private set; } = [];
    [ObservableProperty] public partial PveAcmeAccountRow? SelectedAcmeAccount { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveAcmePluginRow> AcmePlugins { get; private set; } = [];
    [ObservableProperty] public partial PveAcmePluginRow? SelectedAcmePlugin { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveMappingRow> Mappings { get; private set; } = [];
    [ObservableProperty] public partial PveMappingRow? SelectedMapping { get; set; }
    [ObservableProperty] public partial string? MappingsNote { get; private set; }

    PveTfaEntry[] _tfa = [];
    IReadOnlySet<string> _tfaLocked = new HashSet<string>();

    async Task RefreshSetupAsync(PveClient client, PveSession s, bool all)
    {
        if (all) foreach (var tab in (int[])[RealmsTab, AcmeTab, MappingsTab]) _accessLoaded.Remove(tab);
        if (SubTab is not (RealmsTab or AcmeTab or MappingsTab) || !_accessLoaded.Add(SubTab)) return;
        switch (SubTab)
        {
            case RealmsTab:
                var keep = SelectedRealm?.Name;
                Realms = [.. (await client.RealmsAsync(CancellationToken.None)).OrderBy(r => r.Type is "pam" or "pve" ? 0 : 1).ThenBy(r => r.Realm, StringComparer.Ordinal).Select(r => new PveRealmRow(r))];
                SelectedRealm = Realms.FirstOrDefault(r => r.Name == keep);
                break;
            case AcmeTab:
                var accounts = client.AcmeAccountsAsync(CancellationToken.None);
                var plugins = client.AcmePluginsAsync(CancellationToken.None);
                AcmeAccounts = [.. (await accounts).Select(a => new PveAcmeAccountRow(a))];
                AcmePlugins = [.. (await plugins).Select(p => new PveAcmePluginRow(p))];
                break;
            case MappingsTab:
                if (!PveFeatures.Mappings(await Proxmox.VersionAsync(s)))
                {
                    (Mappings, MappingsNote) = ([], "Resource mappings come with Proxmox VE 8: on this server, pass devices by their ids (a guest's Hardware > USB or PCI device).");
                    break;
                }
                var usb = client.MappingsAsync("usb", CancellationToken.None);
                var pci = client.MappingsAsync("pci", CancellationToken.None);
                (Mappings, MappingsNote) = ([.. (await usb).Concat(await pci).Select(m => new PveMappingRow(m))], null);
                break;
        }
    }

    /// <summary>Users: their second factors and lock-outs, read with them (an older server without the call: none shown).</summary>
    async Task ReadTfaAsync(PveClient client)
    {
        try { (_tfa, _tfaLocked) = await client.TfaAsync(CancellationToken.None); }
        catch (PveApiException) { (_tfa, _tfaLocked) = ([], new HashSet<string>()); }
    }

    string FactorsOf(string userId)
    {
        var mine = _tfa.Where(t => t.UserId == userId).ToList();
        var text = mine.Count == 0 ? "" : string.Join(", ", mine.GroupBy(t => t.Type).Select(g => g.Count() == 1 ? g.Key : $"{g.Count()} {g.Key}"));
        return _tfaLocked.Contains(userId) ? (text.Length > 0 ? text + " · " : "") + "locked out" : text;
    }

    // ---- Second factors ----

    [RelayCommand]
    async Task SecondFactors(PveUserRow? row)
    {
        if ((row ?? SelectedUser) is not { } u) return;
        if (_tfaLocked.Contains(u.Name) && await Ui.ConfirmAsync("Locked out", $"{u.Name} is locked out after too many wrong codes. Unlock now?", "Unlock"))
            await AccessAsync($"Unlock {u.Name}", (client, ct) => client.UnlockTfaAsync(u.Name, ct));
        var mine = _tfa.Where(t => t.UserId == u.Name).ToList();
        if (mine.Count == 0)
        {
            if (!_tfaLocked.Contains(u.Name))
                _ = Ui.AlertAsync("Second factors", $"{u.Name} has no second factor. Users add their own (TOTP, WebAuthn, recovery keys) in Proxmox's web interface, under their name > TFA.");
            return;
        }
        string Label(PveTfaEntry t) => $"{t.Type}: {t.Description ?? t.Id}{(t.Created is { } c ? $" (added {c.ToLocalTime():d})" : "")}{(t.Enabled ? "" : " · off")}";
        var form = new BrokerFormViewModel($"Second factors of {u.Name}", "Remove", "Removing one lets the user sign in without it (when it was the last, with the password only).")
        {
            BrokerField.Choice("Factor", [.. mine.Select(Label)]),
            BrokerField.Password("Your password", "", "Proxmox may ask for the signed-in user's own password to confirm"),
        };
        if (await Ui.ShowDialogAsync(form) != true) return;
        var entry = mine.First(t => Label(t) == form.Value("Factor"));
        var password = form.Value("Your password");
        form["Your password"].Value = "";
        await AccessAsync($"Remove a second factor of {u.Name}", (client, ct) => client.DeleteTfaAsync(u.Name, entry.Id, password, ct));
    }

    // ---- Realms ----

    [RelayCommand]
    async Task AddRealm()
    {
        var pick = new BrokerFormViewModel("Add realm", "Next") { BrokerField.Choice("Type", [.. PveRealmTypes.All.Select(t => t.Name)]) };
        if (await Ui.ShowDialogAsync(pick) != true) return;
        await RealmFormAsync(PveRealmTypes.All.First(t => t.Name == pick.Value("Type")), null, null);
    }

    [RelayCommand]
    async Task EditRealm(PveRealmRow? row)
    {
        if ((row ?? SelectedRealm) is not { } r) return;
        if (await ReadAsync("Realm", c => c.RealmConfigAsync(r.Name, CancellationToken.None)) is not { } config) return;
        await RealmFormAsync(PveRealmTypes.Of(r.Realm.Type), r.Name, config);
    }

    async Task RealmFormAsync(PveRealmType type, string? realm, IReadOnlyDictionary<string, string>? was)
    {
        string? G(string key) => was?.GetValueOrDefault(key) is { Length: > 0 } v ? v : null;
        var form = new BrokerFormViewModel(realm is null ? $"Add {type.Name} realm" : $"Realm {realm}", realm is null ? "Add" : "Save",
            type.Type == "openid" ? "Users sign in at the identity provider; its redirect URL is this server's address (https://<node>:8006)." : null);
        if (realm is null) form.Add(BrokerField.Text("Realm", "", type.Type == "openid" ? "sso" : "corp", "Users sign in as name@realm"));
        foreach (var f in type.Fields)
            form.Add(f.Secret ? BrokerField.Password(f.Label, "", realm is null ? f.Help : "Blank keeps it") : BrokerField.Text(f.Label, G(f.Key) ?? "", f.Example, f.Help ?? (f.Required ? null : "Optional")));
        form.Add(BrokerField.Check("Default realm", G("default") == "1", "Picked first on the sign-in page"));
        form.Add(BrokerField.Text("Comment", G("comment") ?? ""));
        form.Validate = f => realm is null && !AccessName().IsMatch(f.Value("Realm").Trim()) ? "Realm: letters, digits, - and _."
            : type.Fields.FirstOrDefault(x => x.Required && f.Value(x.Label).Trim().Length == 0) is { } missing ? $"{missing.Label} is needed." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        Dictionary<string, string> want = new() { ["default"] = form.Checked("Default realm") ? "1" : "", ["comment"] = form.Value("Comment").Trim() };
        foreach (var f in type.Fields.Where(x => !x.Secret)) want[f.Key] = form.Value(f.Label).Trim();
        var (set, delete) = PveOptions.Changes(was, want, want.Keys);
        foreach (var f in type.Fields.Where(x => x.Secret))
        {
            if (form.Value(f.Label) is { Length: > 0 } secret) set[f.Key] = secret;
            form[f.Label].Value = "";
        }
        if (realm is null)
        {
            set["realm"] = form.Value("Realm").Trim();
            set["type"] = type.Type;
            await AccessAsync($"Add realm {set["realm"]}", (client, ct) => client.CreateRealmAsync(set, ct));
        }
        else if (set.Count + delete.Count > 0) await AccessAsync($"Realm {realm}", (client, ct) => client.UpdateRealmAsync(realm, set, delete, ct));
    }

    [RelayCommand]
    async Task SyncRealm(PveRealmRow? row)
    {
        if ((row ?? SelectedRealm) is not { CanSync: true } r) return;
        var form = new BrokerFormViewModel($"Sync {r.Name}", "Sync", "Reads the directory's users and groups into Proxmox (as name@realm). Give them permissions afterwards.")
        {
            BrokerField.Choice("What", ["both", "users", "groups"]),
            BrokerField.Check("Enable new users", true),
            BrokerField.Check("Remove what is gone", false, "Users and groups no longer in the directory go, with their permissions"),
            BrokerField.Check("Dry run", false, "Show what would change in the task log, change nothing"),
        };
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (scope, enable, remove, dry) = (form.Value("What"), form.Checked("Enable new users"), form.Checked("Remove what is gone"), form.Checked("Dry run"));
        _accessLoaded.Remove(UsersTab);
        await RunAsync(null, "", $"Sync realm {r.Name}", (client, ct) => client.SyncRealmAsync(r.Name, scope, remove, enable, dry, ct)!);
    }

    [RelayCommand]
    async Task RemoveRealm(PveRealmRow? row)
    {
        if ((row ?? SelectedRealm) is not { IsBuiltIn: false } r) return;
        if (!await Ui.ConfirmAsync("Remove realm", $"Remove the realm {r.Name}? Its users can't sign in any more.", "Remove", danger: true)) return;
        await AccessAsync($"Remove realm {r.Name}", (client, ct) => client.DeleteRealmAsync(r.Name, ct));
    }

    // ---- ACME ----

    const string CustomCa = "Another CA (its directory URL)…";

    [RelayCommand]
    async Task RegisterAcmeAccount()
    {
        if (await ReadAsync("ACME account", c => c.AcmeDirectoriesAsync(CancellationToken.None)) is not { } dirs) return;
        var form = new BrokerFormViewModel("Register an ACME account", "Next", "Nodes order certificates with it (a node's Certificates > ACME domains).")
        {
            BrokerField.Text("Name", AcmeAccounts.Count == 0 ? "default" : "", "default"),
            BrokerField.Text("Email", "", "ops@example.com", "The CA writes here about expiring certificates"),
            BrokerField.Choice("CA", [.. dirs.Select(d => d.Name), CustomCa]),
            BrokerField.Text("Directory URL", "", "https://acme.example.com/directory", "For another CA"),
        };
        form.Validate = f => !AccessName().IsMatch(f.Value("Name").Trim()) ? "Name: letters, digits, - and _."
            : !f.Value("Email").Contains('@', StringComparison.Ordinal) ? "An email address."
            : f.Value("CA") == CustomCa && !Uri.TryCreate(f.Value("Directory URL").Trim(), UriKind.Absolute, out _) ? "The CA's directory URL." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var directory = form.Value("CA") == CustomCa ? form.Value("Directory URL").Trim() : dirs.First(d => d.Name == form.Value("CA")).Url;
        var (name, email) = (form.Value("Name").Trim(), form.Value("Email").Trim());
        if (Session is not { } s) return;
        (string? Tos, bool Eab) meta;
        try { meta = await Proxmox.Client(s).AcmeMetaAsync(directory, CancellationToken.None); }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex))
        {
            _ = Ui.AlertAsync("ACME account", ex.Message);
            return;
        }
        var terms = new BrokerFormViewModel("Terms of service", "Register", meta.Tos is { } tos ? $"The CA's terms: {tos}" : "The CA gives no terms of service.")
        {
            BrokerField.Check("I accept the CA's terms of service", meta.Tos is null),
        };
        if (meta.Eab)
        {
            terms.Add(BrokerField.Text("EAB key ID", "", help: "This CA asks for external account binding: from your account with it"));
            terms.Add(BrokerField.Password("EAB HMAC key", ""));
        }
        terms.Validate = f => !f.Checked("I accept the CA's terms of service") ? "Registering means accepting them."
            : meta.Eab && (f.Value("EAB key ID").Trim().Length == 0 || f.Value("EAB HMAC key").Length == 0) ? "The CA asks for both EAB values." : null;
        if (await Ui.ShowDialogAsync(terms) != true) return;
        var (kid, hmac) = meta.Eab ? (terms.Value("EAB key ID").Trim(), terms.Value("EAB HMAC key")) : (null, null);
        if (meta.Eab) terms["EAB HMAC key"].Value = "";
        _accessLoaded.Remove(AcmeTab);
        await RunAsync(null, "", $"Register ACME account {name}", (client, ct) => client.RegisterAcmeAccountAsync(name, email, directory, meta.Tos, ct, kid, hmac)!);
    }

    [RelayCommand]
    async Task EditAcmeAccount(PveAcmeAccountRow? row)
    {
        if ((row ?? SelectedAcmeAccount) is not { } a) return;
        if (await Ui.InputAsync($"ACME account {a.Name}", "The email the CA writes to.", "ops@example.com", a.Account.Contact ?? "", "Save") is not { } email || !email.Contains('@', StringComparison.Ordinal)) return;
        _accessLoaded.Remove(AcmeTab);
        await RunAsync(null, "", $"ACME account {a.Name}", (client, ct) => client.UpdateAcmeAccountAsync(a.Name, email.Trim(), ct)!);
    }

    [RelayCommand]
    async Task DeactivateAcmeAccount(PveAcmeAccountRow? row)
    {
        if ((row ?? SelectedAcmeAccount) is not { } a) return;
        if (!await Ui.ConfirmAsync("Deactivate ACME account", $"Deactivate {a.Name} with its CA and remove it? Certificates already issued stay valid; nodes using it can't renew until they get another account.", "Deactivate", danger: true)) return;
        _accessLoaded.Remove(AcmeTab);
        await RunAsync(null, "", $"Deactivate ACME account {a.Name}", (client, ct) => client.DeactivateAcmeAccountAsync(a.Name, ct)!);
    }

    [RelayCommand]
    Task AddAcmePlugin() => AcmePluginFormAsync(null);

    [RelayCommand]
    Task EditAcmePlugin(PveAcmePluginRow? row) => (row ?? SelectedAcmePlugin) is { } p ? AcmePluginFormAsync(p.Plugin) : Task.CompletedTask;

    async Task AcmePluginFormAsync(PveAcmePlugin? was)
    {
        if (await ReadAsync("DNS plugin", c => c.AcmeDnsApisAsync(CancellationToken.None)) is not { } apis) return;
        string Help(string label) => apis.FirstOrDefault(a => a.Name == label) is { Fields.Count: > 0 } a ? $"KEY=value lines; {a.Id} reads: {string.Join(", ", a.Fields)}" : "KEY=value lines (the DNS provider's API credentials)";
        var current = apis.FirstOrDefault(a => a.Id == was?.Api)?.Name ?? apis.FirstOrDefault()?.Name ?? "";
        var form = new BrokerFormViewModel(was is null ? "Add DNS plugin" : $"DNS plugin {was.Id}", was is null ? "Add" : "Save",
            "Proves a domain to the CA with a DNS record, through the DNS provider's API: no open port 80 needed, and wildcard names work.");
        if (was is null) form.Add(BrokerField.Text("ID", "", "cloudflare"));
        form.Add(BrokerField.Choice("DNS API", [.. apis.Select(a => a.Name)], current));
        form.Add(BrokerField.Multiline("Settings", was?.Data ?? "", "CF_Token=…", Help(current)));
        form.Add(BrokerField.Text("Validation delay (s)", was?.Delay ?? "", "30", "How long the CA waits for the record to spread"));
        form.Add(BrokerField.Check("Enabled", was?.Disabled != true));
        form.Changed = f => f["Settings"].Help = Help(f.Value("DNS API"));
        form.Validate = f => was is null && !AccessName().IsMatch(f.Value("ID").Trim()) ? "ID: letters, digits, - and _."
            : f.Value("Settings").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(l => !l.Contains('=', StringComparison.Ordinal)) is { } bad
                ? $"\"{bad}\": KEY=value." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var id = was?.Id ?? form.Value("ID").Trim();
        var api = apis.First(a => a.Name == form.Value("DNS API")).Id;
        var (data, delay, disabled) = (form.Value("Settings"), form.Value("Validation delay (s)").Trim(), !form.Checked("Enabled"));
        form["Settings"].Value = "";
        await AccessAsync($"DNS plugin {id}", (client, ct) => client.SaveAcmePluginAsync(id, api, data, delay, disabled, was is null, ct, was?.Digest));
    }

    [RelayCommand]
    async Task RemoveAcmePlugin(PveAcmePluginRow? row)
    {
        if ((row ?? SelectedAcmePlugin) is not { } p) return;
        if (!await Ui.ConfirmAsync("Remove DNS plugin", $"Remove the DNS plugin {p.Name}? Nodes' domains that use it fall back to the HTTP check.", "Remove", danger: true)) return;
        await AccessAsync($"Remove DNS plugin {p.Name}", (client, ct) => client.DeleteAcmePluginAsync(p.Name, ct));
    }

    // ---- Resource mappings ----

    const string NoDevice = "(none on this node)";

    [RelayCommand]
    Task AddMapping(string? kind) => kind is "usb" or "pci" ? MappingFormAsync(kind, null) : Task.CompletedTask;

    [RelayCommand]
    Task EditMapping(PveMappingRow? row) => (row ?? SelectedMapping) is { } m ? MappingFormAsync(m.Mapping.Kind, m.Mapping) : Task.CompletedTask;

    async Task MappingFormAsync(string kind, PveMapping? was)
    {
        if (Session is not { } s) return;
        var nodes = OnlineNodes(s);
        // Each node's devices, read at once.
        var devices = await ReadAsync("Resource mapping", async c => await Task.WhenAll(nodes.Select(async n => kind == "usb"
            ? (await c.UsbDevicesAsync(n, CancellationToken.None)).Select(d => (Label: d.Label, Entry: PveClient.MappingEntry(n, d), Key: d.Id)).ToArray()
            : (await c.PciDevicesAsync(n, CancellationToken.None)).Select(d => (Label: d.Label, Entry: PveClient.MappingEntry(n, d), Key: d.Id)).ToArray())));
        if (devices is null) return;
        var form = new BrokerFormViewModel(was is null ? $"Add {kind.ToUpperInvariant()} mapping" : $"Mapping {was.Id}", was is null ? "Add" : "Save",
            "One name for the same kind of device on each node: a guest using it can move between those nodes. Pick the device on each node that has one.");
        if (was is null) form.Add(BrokerField.Text("Name", "", kind == "usb" ? "token" : "gpu"));
        form.Add(BrokerField.Text("Description", was?.Description ?? ""));
        for (var i = 0; i < nodes.Length; i++)
        {
            var on = was?.DeviceOn(nodes[i]);
            var current = devices[i].FirstOrDefault(d => d.Key.Equals(on, StringComparison.OrdinalIgnoreCase)).Label;
            form.Add(BrokerField.Choice(nodes[i], [NoDevice, .. devices[i].Select(d => d.Label)], current ?? NoDevice));
        }
        form.Validate = f => was is null && !AccessName().IsMatch(f.Value("Name").Trim()) ? "Name: letters, digits, - and _."
            : nodes.All(n => f.Value(n) == NoDevice) ? "Pick the device on one node at least." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        List<string> map = [];
        for (var i = 0; i < nodes.Length; i++)
            if (form.Value(nodes[i]) is var label && label != NoDevice) map.Add(devices[i].First(d => d.Label == label).Entry);
        // Nodes that are offline now keep their entries.
        if (was is not null) map.AddRange(was.Map.Where(m => PveOptions.Get(m, "node") is { } n && !nodes.Contains(n)));
        var id = was?.Id ?? form.Value("Name").Trim();
        var description = form.Value("Description").Trim();
        await AccessAsync($"Mapping {id}", (client, ct) => client.SaveMappingAsync(kind, id, description, map, was is null, ct));
    }

    [RelayCommand]
    async Task RemoveMapping(PveMappingRow? row)
    {
        if ((row ?? SelectedMapping) is not { } m) return;
        if (!await Ui.ConfirmAsync("Remove mapping", $"Remove the mapping {m.Name}? Guests using it can't start until they get their device another way.", "Remove", danger: true)) return;
        await AccessAsync($"Remove mapping {m.Name}", (client, ct) => client.DeleteMappingAsync(m.Mapping.Kind, m.Name, ct));
    }
}
