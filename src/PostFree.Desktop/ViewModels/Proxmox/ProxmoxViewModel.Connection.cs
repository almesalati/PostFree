using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Proxmox;
using PostFree.Core.Ssh;

namespace PostFree.Desktop.ViewModels;

/// <summary>New / Edit connection: the form (with Test connection, the certificate prompt and the second factor), node SSH hosts, the hosts folder.</summary>
public sealed partial class ProxmoxViewModel
{
    /// <summary>Shown in the secret box of a connection that has one: left as is, the secret doesn't change.</summary>
    const string Placeholder = "••••••••";
    const string PasswordAuth = "Password (and second factor)", TokenAuth = "API token";
    const string NoHost = "(none)", NewFolder = "(a new folder named after the connection)";
    internal const string VeProduct = "Proxmox VE (cluster or node)", BackupProduct = "Proxmox Backup Server";
    const string VeUrl = "https://pve.lan:8006", BackupUrl = "https://pbs.lan:8007";

    [RelayCommand]
    public async Task New()
    {
        if (await EditAsync(null) is { } saved) _ = PollAsync(_sessions[saved.Id]);
    }

    /// <summary>A connection in the chosen group (or the group of the chosen connection).</summary>
    [RelayCommand]
    async Task NewIn(PveRow? at)
    {
        if (await EditAsync(null, GroupOf(at)) is { } saved) _ = PollAsync(_sessions[saved.Id]);
    }

    [RelayCommand]
    async Task Edit(PveRow? row)
    {
        if (row?.Session is not { } s) return;
        if (await EditAsync(s.Connection) is not null) await Connect(_rows.GetValueOrDefault($"c:{s.Connection.Id}"));
    }

    /// <summary>The fields' labels, for tests.</summary>
    internal const string ProductField = "Server", NameField = "Name", UrlField = "API URL", UserField = "User", AuthField = "Sign in with", TokenField = "Token id",
        SecretField = "Password or token secret", FingerprintField = "Trusted certificate (SHA-256)", FolderField = "Hosts folder for synced guests";

    internal static string NodeField(string node) => $"SSH host of node {node}";

    /// <summary>The form; returns the saved copy, or null when cancelled. A new one goes into <paramref name="group"/>.</summary>
    public async Task<PveConnection?> EditAsync(PveConnection? existing, PveGroup? group = null)
    {
        var c = existing is null ? new PveConnection { Name = "proxmox", Url = "https://pve.lan:8006" } : Clone(existing);
        var hadSecret = existing is not null && Secret(existing) is { Length: > 0 };
        var hosts = Owner.Hosts;
        await hosts.WhenIdle;
        // Host and folder pickers: a label per item (with the folder when two share a name).
        var hostChoices = hosts.Tree.AllHosts().OrderBy(h => h.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(h => (Label: $"{h.Name} ({h.Summary})", Host: h)).ToList();
        var folderChoices = hosts.Tree.AllGroups().Select(g => (Label: g.DisplayPath, Group: g)).OrderBy(x => x.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
        var nodes = existing is not null && _sessions.TryGetValue(existing.Id, out var s) ? s.Nodes.ToList() : [];
        foreach (var known in c.NodeHosts.Keys) if (!nodes.Contains(known)) nodes.Add(known);

        var form = new BrokerFormViewModel(existing is null ? "New Proxmox connection" : $"Edit {existing.Name}", "Save",
            "A Proxmox VE cluster or node (API port 8006), or a Proxmox Backup Server (port 8007). The settings are a workspace file shared through git; "
            + "the password or token secret stays on this computer.")
        {
            BrokerField.Choice(ProductField, [VeProduct, BackupProduct], c.IsBackupServer ? BackupProduct : VeProduct),
            BrokerField.Text(NameField, c.Name, "homelab"),
            BrokerField.Text(UrlField, c.Url, "https://pve.lan:8006 or {{pveUrl}}", mono: true),
            BrokerField.Text(UserField, c.User, "root@pam", "The user with its realm (root@pam, ops@pve)"),
            BrokerField.Choice(AuthField, [PasswordAuth, TokenAuth], c.Auth == PveAuthKind.ApiToken ? TokenAuth : PasswordAuth),
            BrokerField.Text(TokenField, c.TokenId ?? "", "postfree", "The API token's id, the part after '!' (Datacenter > Permissions > API Tokens)"),
            BrokerField.Password(SecretField, hadSecret ? Placeholder : "", "Kept on this computer only (protected by the OS keyring), never in the workspace files. Empty: asked when connecting."),
            BrokerField.Text(FingerprintField, c.Fingerprint ?? "", "Filled in when you trust the server's certificate", mono: true),
            BrokerField.Choice(FolderField, [NewFolder, .. folderChoices.Select(f => f.Label)],
                c.HostsFolderId is { } fid && folderChoices.FirstOrDefault(f => f.Group.Id == fid) is { Label: { } fl } ? fl : NewFolder,
                "Add to Hosts and Sync all guests create or update hosts here (labels pve and node:<name>); hosts you made yourself are never touched"),
        };
        foreach (var node in nodes)
            form.Add(BrokerField.Choice(NodeField(node), [NoHost, .. hostChoices.Select(h => h.Label)],
                c.NodeHosts.TryGetValue(node, out var hid) && hostChoices.FirstOrDefault(h => h.Host.Id == hid) is { Label: { } hl } ? hl : NoHost,
                "The host to open SSH sessions on this node with: Shell over SSH (pct enter) and Serial over SSH (qm terminal)"));
        if (nodes.Count == 0)
            form[FolderField].Help += ". The SSH host of each node can be set here once the connection has connected.";
        void ShowAuth() => form[TokenField].Help = form.Value(AuthField) == TokenAuth
            ? "The API token's id, the part after '!' (Datacenter > Permissions > API Tokens)" : "Only for API tokens";
        form.Changed = f =>
        {
            ShowAuth();
            // The other product's default address follows the choice.
            var backup = f.Value(ProductField) == BackupProduct;
            if (f.Value(UrlField).Trim() == (backup ? VeUrl : BackupUrl)) f[UrlField].Value = backup ? BackupUrl : VeUrl;
        };
        ShowAuth();
        form.Validate = f =>
        {
            if (f.Value(NameField).Trim().Length == 0) return "Give the connection a name.";
            try { TargetOf(Apply(Clone(c), f, hostChoices, folderChoices), null); }
            catch (ArgumentException ex) { return ex.Message; }
            return null;
        };
        form.Test = async f =>
        {
            var model = Apply(Clone(c), f, hostChoices, folderChoices);
            var typed = f.Value(SecretField);
            var secret = typed == Placeholder ? existing is null ? null : Secret(existing) : typed;
            for (var attempt = 0; ; attempt++)
            {
                using var client = NewClient(TargetOf(model, secret), model.Name);
                try
                {
                    var version = await client.VersionAsync(CancellationToken.None);
                    if (model.IsBackupServer)
                    {
                        var stores = await client.DatastoresAsync(CancellationToken.None);
                        return $"Connected as {client.AuthUser} to Proxmox Backup Server {version.Version}. Datastores: {(stores.Length == 0 ? "none yet" : string.Join(", ", stores.Select(x => x.Store)))}.";
                    }
                    var nodeNames = (await client.ResourcesAsync(CancellationToken.None, "node")).Select(n => n.Node).Order(StringComparer.Ordinal);
                    return $"Connected as {client.AuthUser} to Proxmox VE {version.Version}. Nodes: {string.Join(", ", nodeNames)}.";
                }
                catch (PveCertificateException ex) when (attempt == 0)
                {
                    var message = $"{ex.Subject}\nSHA-256: {ex.Fingerprint}\n\nCompare it with the node's System > Certificates (or pvenode cert info) before you trust it.";
                    if (!await Ui.ConfirmAsync("Trust certificate", (ex.Changed ? "The server's certificate changed.\n\n" : "No trusted authority signed the server's certificate.\n\n") + message, "Trust"))
                        throw;
                    f[FingerprintField].Value = ex.Fingerprint;
                    model.Fingerprint = ex.Fingerprint;
                }
            }
        };
        if (await Ui.ShowDialogAsync(form) != true) return null;
        Apply(c, form, hostChoices, folderChoices);
        var secretValue = form.Value(SecretField);
        if (secretValue != Placeholder || existing is not null && existing.Auth != c.Auth) SetSecret(c, secretValue == Placeholder ? Secret(existing!) : secretValue);
        await SaveAsync(c, group);
        if (_sessions.TryGetValue(c.Id, out var session)) (session.TypedSecret, session.AskedSecret) = (null, false);
        return List.Find(c.Id);
    }

    static PveConnection Apply(PveConnection c, BrokerFormViewModel f, List<(string Label, HostModel Host)> hosts, List<(string Label, HostGroup Group)> folders)
    {
        static string? N(string s) => s.Trim() is { Length: > 0 } t ? t : null;
        c.Product = f.Value(ProductField) == BackupProduct ? PveProduct.BackupServer : null;
        c.Name = f.Value(NameField).Trim();
        c.Url = f.Value(UrlField).Trim();
        c.User = N(f.Value(UserField)) ?? "root@pam";
        c.Auth = f.Value(AuthField) == TokenAuth ? PveAuthKind.ApiToken : PveAuthKind.Password;
        c.TokenId = N(f.Value(TokenField));
        c.Fingerprint = N(f.Value(FingerprintField));
        c.HostsFolderId = folders.FirstOrDefault(x => x.Label == f.Value(FolderField)).Group?.Id;
        foreach (var field in f.Fields.Where(x => x.Label.StartsWith("SSH host of node ", StringComparison.Ordinal)))
        {
            var node = field.Label["SSH host of node ".Length..];
            if (hosts.FirstOrDefault(h => h.Label == field.Value).Host is { } host) c.NodeHosts[node] = host.Id;
            else c.NodeHosts.Remove(node);
        }
        return c;
    }
}
