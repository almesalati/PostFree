using System.Globalization;

namespace PostFree.Core.Proxmox;

/// <summary>A mount point of a new container: a new volume (<see cref="Storage"/> and size) or a node directory (<see cref="HostPath"/>, a bind mount).</summary>
public sealed record PveCtMount(string Path, string? Storage, int SizeGiB, string? HostPath = null)
{
    public bool Backup { get; init; } = true;
    public bool ReadOnly { get; init; }
}

/// <summary>
/// A new container as the New container builder describes it: general (id, hostname, root password and SSH keys, unprivileged,
/// features, pool, tags, start at boot), the template, the root disk and mount points, CPU, memory and swap, the network device
/// (bridge, IPv4 and IPv6, VLAN, MAC, firewall) and DNS. <see cref="Form"/> is what
/// <see cref="PveClient.CreateLxcAsync(PveCtSpec, CancellationToken)"/> sends.
/// </summary>
public sealed record PveCtSpec(string Node, int VmId, string Hostname, string Template, string Storage)
{
    public int DiskGiB { get; init; } = 8;
    public string? Pool { get; init; }
    /// <summary>";"-separated.</summary>
    public string? Tags { get; init; }
    public bool OnBoot { get; init; }
    /// <summary>root's password; sent to Proxmox once, kept nowhere.</summary>
    public string? Password { get; init; }
    /// <summary>SSH public keys for root, one per line.</summary>
    public string? SshKeys { get; init; }
    public bool Unprivileged { get; init; } = true;
    public bool Nesting { get; init; } = true;
    /// <summary>For Docker in an unprivileged container.</summary>
    public bool Keyctl { get; init; }
    public bool Fuse { get; init; }

    public IReadOnlyList<PveCtMount> Mounts { get; init; } = [];

    /// <summary>null: all of the node's cores.</summary>
    public int? Cores { get; init; } = 1;
    /// <summary>In cores' worth of time (1.5); null: no limit.</summary>
    public double? CpuLimit { get; init; }
    public int MemoryMiB { get; init; } = 512;
    public int SwapMiB { get; init; } = 512;

    /// <summary>The network device's bridge (or SDN VNet); null: no network.</summary>
    public string? Bridge { get; init; }
    public string NicName { get; init; } = "eth0";
    /// <summary>"dhcp", an address with its prefix, or null (none).</summary>
    public string? Ip { get; init; } = "dhcp";
    public string? Gateway { get; init; }
    /// <summary>"dhcp", "auto", an address with its prefix, or null (none).</summary>
    public string? Ip6 { get; init; }
    public string? Gateway6 { get; init; }
    public int? Vlan { get; init; }
    public bool Firewall { get; init; } = true;
    public string? Mac { get; init; }

    /// <summary>The DNS domain and servers (space-separated); null: the node's.</summary>
    public string? DnsDomain { get; init; }
    public string? DnsServers { get; init; }

    public bool Start { get; init; }

    static string N(int n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>The create call's keys, in a stable order (secrets included: don't log it).</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Form()
    {
        List<KeyValuePair<string, string>> f = [];
        void P(string k, string v) => f.Add(new(k, v));
        P("vmid", N(VmId));
        P("hostname", Hostname);
        P("ostemplate", Template);
        P("rootfs", $"{Storage}:{N(DiskGiB)}");
        P("unprivileged", Unprivileged ? "1" : "0");
        List<string> features = [];
        if (Nesting) features.Add("nesting=1");
        if (Keyctl && Unprivileged) features.Add("keyctl=1");
        if (Fuse) features.Add("fuse=1");
        if (features.Count > 0) P("features", string.Join(',', features));
        if (Pool is { Length: > 0 }) P("pool", Pool);
        if (Tags is { Length: > 0 }) P("tags", Tags);
        if (OnBoot) P("onboot", "1");
        if (Password is { Length: > 0 }) P("password", Password);
        if (SshKeys?.Trim() is { Length: > 0 } keys) P("ssh-public-keys", keys + "\n");
        if (Cores is { } cores) P("cores", N(cores));
        if (CpuLimit is { } limit && limit > 0) P("cpulimit", limit.ToString(CultureInfo.InvariantCulture));
        P("memory", N(MemoryMiB));
        P("swap", N(SwapMiB));
        for (var i = 0; i < Mounts.Count; i++)
        {
            var m = Mounts[i];
            var value = m.HostPath is { Length: > 0 } host ? $"{host},mp={m.Path}" : $"{m.Storage}:{N(m.SizeGiB)},mp={m.Path}{(m.Backup ? ",backup=1" : "")}";
            if (m.ReadOnly) value += ",ro=1";
            P($"mp{N(i)}", value);
        }
        if (Bridge is { Length: > 0 })
        {
            var net = $"name={NicName},bridge={Bridge}";
            if (Mac is { Length: > 0 }) net += $",hwaddr={Mac}";
            if (Ip is { Length: > 0 }) net += $",ip={Ip}";
            if (Gateway is { Length: > 0 } && Ip is not (null or "dhcp")) net += $",gw={Gateway}";
            if (Ip6 is { Length: > 0 }) net += $",ip6={Ip6}";
            if (Gateway6 is { Length: > 0 } && Ip6 is not (null or "dhcp" or "auto")) net += $",gw6={Gateway6}";
            if (Vlan is { } tag) net += $",tag={N(tag)}";
            if (Firewall) net += ",firewall=1";
            P("net0", net);
        }
        if (DnsDomain is { Length: > 0 }) P("searchdomain", DnsDomain);
        if (DnsServers is { Length: > 0 }) P("nameserver", DnsServers);
        if (Start) P("start", "1");
        return f;
    }
}

public sealed partial class PveClient
{
    /// <summary>Creates a container from the builder's <paramref name="spec"/>; the task's UPID.</summary>
    public Task<string> CreateLxcAsync(PveCtSpec spec, CancellationToken ct) => TaskAsync(HttpMethod.Post, $"nodes/{E(spec.Node)}/lxc", spec.Form(), ct);
}
