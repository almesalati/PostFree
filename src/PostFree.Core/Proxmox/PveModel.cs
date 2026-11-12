using System.Text.Json.Serialization;

namespace PostFree.Core.Proxmox;

// Proxmox VE connections on disk, under <workspace>/proxmox/ (WorkspaceStore.Proxmox.cs):
//   <group>/group.json            a group (folder) of connections; groups nest
//   [<group>/]<name>.pve.json     a connection (never its password or token secret: those live in .postfree/state.json)
//   cloud-init/<name>.cloudinit.json  a cloud-init profile (the builder's), shared by every connection; never a password
// Property order is the on-disk key order and is pinned by a test: append new properties, never reorder.

/// <summary>How the API signs in: an API token (<c>user@realm!tokenid</c> plus its secret) or the user's password (a ticket).</summary>
public enum PveAuthKind { ApiToken, Password }

/// <summary>
/// A Proxmox VE cluster or single node, reached through its API (<c>https://host:8006</c>). Text fields may hold
/// <c>{{variables}}</c> of the active environment. The password or token secret is local state under <see cref="Id"/>
/// (<see cref="PasswordKey"/>, <see cref="TokenSecretKey"/>).
/// </summary>
public sealed class PveConnection
{
    /// <summary>The local-state keys (under the connection's id) of its secrets.</summary>
    public const string PasswordKey = "password", TokenSecretKey = "tokenSecret";

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    /// <summary>The API's address, such as <c>https://pve.lan:8006</c> (port 8006 when none is given).</summary>
    public string Url { get; set; } = "https://localhost:8006";
    /// <summary><c>root@pam</c>: the user, with its realm.</summary>
    public string User { get; set; } = "root@pam";
    public PveAuthKind Auth { get; set; } = PveAuthKind.Password;
    /// <summary>What the server is: Proxmox VE (null, the default) or Proxmox Backup Server.</summary>
    public PveProduct? Product { get; set; }
    /// <summary>The API token's id (the part after <c>!</c>), for <see cref="PveAuthKind.ApiToken"/>.</summary>
    public string? TokenId { get; set; }
    /// <summary>
    /// The server certificate trusted although no system root signs it (Proxmox's own self-signed one): its SHA-256 as colon-separated
    /// hex, as <c>pvenode cert info</c> prints it. Not secret.
    /// </summary>
    public string? Fingerprint { get; set; }
    /// <summary>A node's host (HostModel id) to open SSH sessions on that node with, by node name.</summary>
    public Dictionary<string, Guid> NodeHosts { get; set; } = [];
    /// <summary>The hosts folder (HostGroup id) the guests are synced into as hosts, if any.</summary>
    public Guid? HostsFolderId { get; set; }
    public int Seq { get; set; }

    [JsonIgnore] public string Path { get; set; } = "";
    /// <summary>The group it is in (<see cref="PveList.Root"/> at the top level).</summary>
    [JsonIgnore] public PveGroup? Group { get; set; }

    /// <summary>"pve.lan:8006" for the pane and tab headers.</summary>
    [JsonIgnore] public string Summary => Uri.TryCreate(Url, UriKind.Absolute, out var u) ? u.Authority : Url;

    /// <summary>A Proxmox Backup Server, not a Proxmox VE cluster.</summary>
    [JsonIgnore] public bool IsBackupServer => Product == PveProduct.BackupServer;
}

/// <summary>The Proxmox product a connection talks to: their APIs share their shape, not their paths.</summary>
public enum PveProduct { VirtualEnvironment, BackupServer }

/// <summary>A connection as it is reached now: variables resolved, the secret from local state.</summary>
public sealed record PveTarget(Uri Url, string User, PveAuthKind Auth, string? TokenId, string? Secret, string? Fingerprint,
    PveProduct Product = PveProduct.VirtualEnvironment)
{
    public bool IsBackupServer => Product == PveProduct.BackupServer;

    /// <summary>The API port when the URL gives none: 8006 (VE), 8007 (Backup Server).</summary>
    public static int DefaultPort(PveProduct product) => product == PveProduct.BackupServer ? 8007 : 8006;

    /// <summary>The API root: <c>https://host:8006/api2/json/</c>.</summary>
    public Uri ApiUrl => new(Url, "api2/json/");

    /// <summary>Resolves <paramref name="connection"/>'s fields with <paramref name="resolve"/>; <paramref name="secret"/> is the password or token secret.</summary>
    /// <exception cref="ArgumentException">The URL isn't an absolute http(s) URL, or a token connection has no token id.</exception>
    public static PveTarget From(PveConnection connection, string? secret, Func<string, string> resolve)
    {
        string? R(string? s) => string.IsNullOrEmpty(s) ? s : resolve(s);
        var text = R(connection.Url)?.Trim() ?? "";
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http") || url.Host.Length == 0)
            throw new ArgumentException($"The Proxmox URL \"{text}\" isn't an https URL, such as https://{(connection.IsBackupServer ? "pbs.lan:8007" : "pve.lan:8006")}.");
        var b = new UriBuilder(url) { Path = "/", Query = "", Fragment = "" };
        var product = connection.Product ?? PveProduct.VirtualEnvironment;
        if (url.IsDefaultPort && !text.Contains($":{url.Port}", StringComparison.Ordinal)) b.Port = DefaultPort(product);
        var tokenId = R(connection.TokenId)?.Trim();
        if (connection.Auth == PveAuthKind.ApiToken && string.IsNullOrEmpty(tokenId))
            throw new ArgumentException("An API token connection needs the token id (the part after '!').");
        return new(b.Uri, R(connection.User)?.Trim() is { Length: > 0 } user ? user : "root@pam", connection.Auth, tokenId, secret, connection.Fingerprint, product);
    }
}

/// <summary>A group of connections: a folder of connections and other groups. Identity is <see cref="Id"/>; the directory name follows the name.</summary>
public sealed class PveGroup
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public int Seq { get; set; }

    /// <summary>A copy to edit and save (a rename, a move); the tree's object stays as it is until the reload.</summary>
    public PveGroup Copy() => (PveGroup)MemberwiseClone();

    [JsonIgnore] public string Path { get; set; } = "";
    [JsonIgnore] public PveGroup? Parent { get; set; }
    [JsonIgnore] public List<PveGroup> Groups { get; } = [];
    [JsonIgnore] public List<PveConnection> Connections { get; } = [];
}

/// <summary>Everything under proxmox/, in order: the top level is an unnamed root group.</summary>
public sealed class PveList
{
    public PveGroup Root { get; } = new();
    /// <summary>Every connection, depth-first in tree order (groups first, then the group's own connections).</summary>
    public List<PveConnection> Connections { get; } = [];
    /// <summary>Files that could not be read (skipped, not fatal).</summary>
    public List<string> Notices { get; } = [];
    /// <summary>The cloud-init profiles (proxmox/cloud-init/), by order then name.</summary>
    public List<PveCloudProfile> Profiles { get; } = [];

    public PveConnection? Find(Guid id) => Connections.FirstOrDefault(c => c.Id == id);

    /// <summary>Every group below the root, depth-first.</summary>
    public IEnumerable<PveGroup> AllGroups() => Walk(Root).Skip(1);

    static IEnumerable<PveGroup> Walk(PveGroup g) => g.Groups.SelectMany(Walk).Prepend(g);
}

/// <summary>
/// A cloud-init profile from the builder: what a VM sets up on its first boot (user and SSH keys, packages, the guest agent, SSH
/// settings, files, commands), turned into a cloud-config (<see cref="PveCloudConfig.Yaml"/>) and applied as the VM's custom
/// user-data snippet. Never holds a password: Proxmox's own cloud-init password (or keys) is for that.
/// </summary>
public sealed class PveCloudProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    /// <summary>"Europe/Berlin"; null: the image's.</summary>
    public string? Timezone { get; set; }
    /// <summary>"en_US.UTF-8"; null: the image's.</summary>
    public string? Locale { get; set; }
    /// <summary>The user to create; null: the image's default user gets the keys.</summary>
    public string? User { get; set; }
    /// <summary>The user may sudo without a password.</summary>
    public bool Sudo { get; set; } = true;
    public string? Shell { get; set; } = "/bin/bash";
    /// <summary>Extra groups of the user (","-separated: "docker,adm").</summary>
    public string? Groups { get; set; }
    /// <summary>OpenSSH public keys allowed to sign in.</summary>
    public List<string> SshKeys { get; set; } = [];
    public bool PackageUpdate { get; set; } = true;
    public bool PackageUpgrade { get; set; }
    public List<string> Packages { get; set; } = [];
    /// <summary>Install and start the QEMU guest agent (addresses, clean shutdown, freeze for backups).</summary>
    public bool GuestAgent { get; set; } = true;
    /// <summary>Allow SSH sign-in with a password.</summary>
    public bool SshPasswordAuth { get; set; }
    /// <summary>No SSH sign-in as root.</summary>
    public bool DisableRoot { get; set; } = true;
    public List<PveCloudFile> Files { get; set; } = [];
    /// <summary>Shell commands run once at the end of the first boot, in order.</summary>
    public List<string> RunCmd { get; set; } = [];
    /// <summary>Reboot once everything is done (after an upgrade, say).</summary>
    public bool Reboot { get; set; }
    /// <summary>More cloud-config (YAML), merged over the rest: lists add up, maps merge, values replace.</summary>
    public string? Extra { get; set; }
    public int Seq { get; set; }

    [JsonIgnore] public string Path { get; set; } = "";

    /// <summary>The snippet file it is applied as ("postfree-web-server.yaml").</summary>
    [JsonIgnore] public string SnippetName => $"postfree-{PveCloudConfig.Slug(Name)}.yaml";

    public PveCloudProfile Copy()
    {
        var copy = (PveCloudProfile)MemberwiseClone();
        (copy.SshKeys, copy.Packages, copy.RunCmd) = ([.. SshKeys], [.. Packages], [.. RunCmd]);
        copy.Files = [.. Files.Select(f => new PveCloudFile { Path = f.Path, Content = f.Content, Permissions = f.Permissions, Owner = f.Owner })];
        return copy;
    }
}

/// <summary>A file cloud-init writes (<c>write_files</c>).</summary>
public sealed class PveCloudFile
{
    public string Path { get; set; } = "";
    public string Content { get; set; } = "";
    /// <summary>"0644".</summary>
    public string? Permissions { get; set; }
    /// <summary>"root:root".</summary>
    public string? Owner { get; set; }
}
