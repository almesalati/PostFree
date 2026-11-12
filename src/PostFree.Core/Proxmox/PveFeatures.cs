namespace PostFree.Core.Proxmox;

/// <summary>
/// What a Proxmox VE version's API has, for the features that changed between versions. A version that couldn't be read counts as
/// the newest (the app is written for it); the older paths stay for servers that are behind.
/// </summary>
public static class PveFeatures
{
    static bool AtLeast(Version? v, int major, int minor) => v is null || v >= new Version(major, minor);

    /// <summary>HA rules (node and resource affinity) instead of HA groups; a resource's "failback" instead of its group's "nofailback": 9.0.</summary>
    public static bool HaRules(Version? v) => AtLeast(v, 9, 0);

    /// <summary>The nftables firewall a node can opt into (its "nftables" option): 8.2.</summary>
    public static bool Nftables(Version? v) => AtLeast(v, 8, 2);

    /// <summary>Firewall rules of direction "forward" and the datacenter's forward policy (with nftables): 8.3.</summary>
    public static bool ForwardRules(Version? v) => AtLeast(v, 8, 3);

    /// <summary><c>PUT /pools</c> and <c>DELETE /pools?poolid=</c>; before, <c>/pools/{poolid}</c>: 8.1.</summary>
    public static bool PoolsByQuery(Version? v) => AtLeast(v, 8, 1);

    /// <summary>Cluster resource mappings for USB and PCI devices (<c>/cluster/mapping</c>): 8.0.</summary>
    public static bool Mappings(Version? v) => AtLeast(v, 8, 0);
}
