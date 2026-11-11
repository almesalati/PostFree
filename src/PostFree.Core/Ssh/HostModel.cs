using System.Text.Json.Serialization;

namespace PostFree.Core.Ssh;

// The remote hosts on disk, under <workspace>/hosts/ (WorkspaceStore.Hosts.cs):
//   <folder>/group.json            a folder of hosts (and what a new host in it starts with); folders nest
//   [<folder>/]<name>.host.json    a host (never its password or key passphrase: those live in .postfree/state.json)
//   labels.json                    label colours (optional; a label without one gets a colour from its name)
//   snippets/<name>.snippet.json   a saved command (HostSnippets.cs); the folder has no group.json, so it is no host folder
// Property order is the on-disk key order and is pinned by a test: append new properties, never reorder.

/// <summary>How the SSH login authenticates. Passwords and passphrases are local state, never in the host file.</summary>
/// <remarks><see cref="DefaultKeys"/> tries the usual key files in ~/.ssh (id_ed25519, id_ecdsa, id_rsa), as ssh does without an agent.</remarks>
// NOTE: no ssh-agent: SSH.NET has no agent client. DefaultKeys covers the unencrypted default keys; the upgrade path is an
// IPrivateKeySource that talks to the agent socket (Unix) or named pipe (Windows OpenSSH, Pageant), appended here as Agent.
public enum SshAuthKind { Password, PrivateKey, KeyboardInteractive, DefaultKeys }

/// <summary>A hint for icons and for the features that open a session (shell, remote desktop).</summary>
public enum HostOs { Linux, Windows, MacOs, Bsd, Network, Other }

/// <summary>Local: a port here reaches TargetHost:TargetPort from the server. Remote: a port on the server reaches TargetHost:TargetPort from here. Dynamic: a SOCKS proxy here.</summary>
public enum TunnelKind { Local, Remote, Dynamic }

/// <summary>A folder of hosts. Identity is <see cref="Id"/>; the directory name follows the name.</summary>
public sealed class HostGroup
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public int Seq { get; set; }
    /// <summary>What a new host in this folder starts with (<see cref="HostDefaults"/>); null when it sets nothing, and then not in the file.</summary>
    public HostDefaults? Defaults { get; set; }

    [JsonIgnore] public string Path { get; set; } = "";
    [JsonIgnore] public HostGroup? Parent { get; set; }
    [JsonIgnore] public List<HostGroup> Groups { get; } = [];
    [JsonIgnore] public List<HostModel> Hosts { get; } = [];

    /// <summary>"Production / Web", for pickers and menus.</summary>
    [JsonIgnore] public string DisplayPath => Parent is { Name.Length: > 0 } p ? p.DisplayPath + " / " + Name : Name;

    /// <summary>
    /// A copy to change and save (a rename, a new position): every field, so a move can't lose one that came later. The live one
    /// changes only when the files are read again. It shares the tree links, which aren't saved.
    /// </summary>
    public HostGroup Copy() => (HostGroup)MemberwiseClone();
}

/// <summary>A remote machine. Address, port and user may hold <c>{{variables}}</c> resolved against the active environment.</summary>
public sealed class HostModel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    /// <summary>Host name or IP address.</summary>
    public string Address { get; set; } = "";
    /// <summary>SSH port; null is 22.</summary>
    public int? Port { get; set; }
    /// <summary>SSH user; null is the local user name.</summary>
    public string? User { get; set; }
    public SshAuthKind Auth { get; set; } = SshAuthKind.Password;
    /// <summary>Private key file (PrivateKey auth): absolute, <c>~/</c>, or relative to the workspace folder.</summary>
    public string? KeyPath { get; set; }
    /// <summary>ProxyJump: hosts (by id) to go through, first one first.</summary>
    public List<Guid> JumpHosts { get; set; } = [];
    public List<string> Labels { get; set; } = [];
    /// <summary>"prod", "staging", "dev" or any name; the pane filters by it.</summary>
    public string? Environment { get; set; }
    public string? Description { get; set; }
    public HostOs? Os { get; set; }
    /// <summary>The infrastructure inventory item this host is (Infra/InfraModel.cs), if any.</summary>
    public Guid? InfraItemId { get; set; }
    public List<HostTunnel> Tunnels { get; set; } = [];
    public HostProtocols Protocols { get; set; } = new();
    public int Seq { get; set; }
    /// <summary>
    /// What made the host when a sync did: <c>pve:&lt;connection id&gt;:&lt;vmid&gt;</c> for a Proxmox VE guest. Null for a host made by
    /// hand, which no sync changes or deletes.
    /// </summary>
    public string? Source { get; set; }

    [JsonIgnore] public string Path { get; set; } = "";
    [JsonIgnore] public HostGroup? Group { get; set; }

    [JsonIgnore] public int SshPort => Port ?? 22;

    /// <summary>"deploy@web1.example.com:2222", for rows and tooltips.</summary>
    [JsonIgnore]
    public string Summary => $"{(string.IsNullOrEmpty(User) ? "" : User + "@")}{Address}{(Port is { } p && p != 22 ? $":{p}" : "")}";
}

/// <summary>A saved port forward of a host.</summary>
public sealed class HostTunnel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? Name { get; set; }
    public TunnelKind Kind { get; set; } = TunnelKind.Local;
    /// <summary>Listening address (here for Local and Dynamic, on the server for Remote); null is 127.0.0.1.</summary>
    public string? BindAddress { get; set; }
    public int BindPort { get; set; }
    /// <summary>Where connections go (not used by Dynamic).</summary>
    public string? TargetHost { get; set; }
    public int? TargetPort { get; set; }

    /// <summary>"L 127.0.0.1:5433 → db:5432", "D 127.0.0.1:1080 (SOCKS)".</summary>
    [JsonIgnore]
    public string Summary => Kind switch
    {
        TunnelKind.Dynamic => $"D {BindAddress ?? "127.0.0.1"}:{BindPort} (SOCKS)",
        _ => $"{(Kind == TunnelKind.Local ? "L" : "R")} {BindAddress ?? "127.0.0.1"}:{BindPort} → {TargetHost ?? "127.0.0.1"}:{TargetPort}",
    };
}

/// <summary>Which ways in the host offers. Features that open a session (shell, files, remote desktop) read these.</summary>
public sealed class HostProtocols
{
    public bool Ssh { get; set; } = true;
    /// <summary>Remote desktop; null when the host has none.</summary>
    public RdpSettings? Rdp { get; set; }
}

/// <summary>Remote desktop settings; the password is local state, like the SSH one. Null options take the session defaults.</summary>
public sealed class RdpSettings
{
    /// <summary>Null is 3389.</summary>
    public int? Port { get; set; }
    /// <summary>Null is the SSH user.</summary>
    public string? User { get; set; }
    public string? Domain { get; set; }
    /// <summary>Null fits the tab (or window).</summary>
    public Rdp.RdpDisplay? Display { get; set; }
    /// <summary>The size of a fixed display; null is 1920 × 1080.</summary>
    public int? Width { get; set; }
    public int? Height { get; set; }
    /// <summary>Full screen on every monitor.</summary>
    public bool? MultiMonitor { get; set; }
    /// <summary>An RD Gateway to connect through.</summary>
    public string? Gateway { get; set; }
    /// <summary>Null shares the clipboard.</summary>
    public bool? Clipboard { get; set; }
    public bool? Drives { get; set; }
    /// <summary>The console session (<c>mstsc /admin</c>).</summary>
    public bool? Admin { get; set; }
}

/// <summary>hosts/labels.json: a colour slot (1-8, the chart series palette) per label.</summary>
public sealed class HostLabels
{
    public Dictionary<string, int> Colors { get; set; } = [];
}

/// <summary>Everything under hosts/: the top level is an unnamed root folder.</summary>
public sealed class HostTree
{
    public HostGroup Root { get; } = new() { Name = "" };
    public HostLabels Labels { get; set; } = new();
    /// <summary>hosts/snippets/, by name.</summary>
    public List<HostSnippet> Snippets { get; } = [];
    /// <summary>Files that could not be read (skipped, not fatal).</summary>
    public List<string> Notices { get; } = [];

    public IEnumerable<HostGroup> AllGroups() => Walk(Root).Skip(1);
    public IEnumerable<HostModel> AllHosts() => Walk(Root).SelectMany(g => g.Hosts);
    public HostModel? Find(Guid id) => AllHosts().FirstOrDefault(h => h.Id == id);
    public HostModel? Find(string name) => AllHosts().FirstOrDefault(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The label's colour slot, 1-8: from labels.json, else a stable one from its name.</summary>
    public int ColorOf(string label) => Labels.Colors.TryGetValue(label, out var slot) && slot is >= 1 and <= 8 ? slot : DefaultColor(label);

    public static int DefaultColor(string label)
    {
        var h = 0u;
        foreach (var c in label.ToLowerInvariant()) h = h * 31 + c;
        return (int)(h % 8) + 1;
    }

    static IEnumerable<HostGroup> Walk(HostGroup g) => g.Groups.SelectMany(Walk).Prepend(g);
}
