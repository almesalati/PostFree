using System.Text.Json;

namespace PostFree.Core.Proxmox;

/// <summary>
/// An SDN object (zone, VNet, subnet, controller): its id, type, keys as they will be once applied (pending values over the
/// running ones), and <see cref="State"/> ("new", "changed", "deleted") until the configuration is applied.
/// </summary>
public sealed record PveSdnItem(string Id, string Type, IReadOnlyDictionary<string, string> All, string? State)
{
    public string? Get(string key) => All.GetValueOrDefault(key) is { Length: > 0 } v ? v : null;
}

/// <summary>A kind of zone or controller and the keys its form asks for.</summary>
public sealed record PveSdnType(string Type, string Name, IReadOnlyList<PveStorageField> Fields, string? Help = null);

public static class PveSdnTypes
{
    static readonly PveStorageField Bridge = new("bridge", "Bridge", "vmbr0"), Mtu = new("mtu", "MTU", "1500", false),
        Nodes = new("nodes", "Nodes", "pve1,pve2", false, Help: "Blank: every node"), Ipam = new("ipam", "IPAM", "pve", false, Help: "Where the zone's addresses are tracked (pve)"),
        Dns = new("dns", "DNS server", "", false), DnsZone = new("dnszone", "DNS zone", "", false);

    public static IReadOnlyList<PveSdnType> Zones { get; } =
    [
        new("simple", "Simple", [Ipam, new("dhcp", "DHCP", "dnsmasq", false, Help: "dnsmasq: hand out addresses in the subnets' ranges"), Mtu, Nodes, Dns, DnsZone],
            "An isolated bridge on each node, with routing and SNAT through the subnets' gateways"),
        new("vlan", "VLAN", [Bridge, Ipam, Mtu, Nodes], "VNets tagged on an existing bridge"),
        new("qinq", "QinQ", [Bridge, new("tag", "Service VLAN", "100"), new("vlan-protocol", "Protocol", "802.1q or 802.1ad", false), Ipam, Mtu, Nodes], "Stacked VLANs"),
        new("vxlan", "VXLAN", [new("peers", "Peers", "10.0.0.1,10.0.0.2,10.0.0.3", Help: "Every node's address on the underlay"), Ipam, new("mtu", "MTU", "1450", false), Nodes],
            "Layer 2 over UDP between the nodes"),
        new("evpn", "EVPN", [new("controller", "Controller", "evpn1"), new("vrf-vxlan", "VRF VXLAN tag", "10000"), new("mac", "VNet MAC", "", false),
            new("exitnodes", "Exit nodes", "pve1", false), new("advertise-subnets", "Advertise subnets (1)", "", false), Ipam, new("mtu", "MTU", "1450", false), Nodes],
            "Routed layer 3 with BGP EVPN (needs an EVPN controller)"),
    ];

    public static IReadOnlyList<PveSdnType> Controllers { get; } =
    [
        new("evpn", "EVPN", [new("asn", "ASN", "65000"), new("peers", "Peers", "10.0.0.1,10.0.0.2,10.0.0.3")]),
        new("bgp", "BGP", [new("node", "Node", "pve1"), new("asn", "ASN", "65000"), new("peers", "Peers", "10.0.0.254"), new("ebgp", "eBGP (1)", "", false)]),
        new("isis", "IS-IS", [new("node", "Node", "pve1"), new("isis-domain", "Domain", "pve"), new("isis-ifaces", "Interfaces", "eno1"), new("isis-net", "NET", "49.0001.1720.1600.1001.00")]),
    ];

    public static PveSdnType Zone(string type) => Zones.FirstOrDefault(t => t.Type == type) ?? new(type, type, []);
    public static PveSdnType Controller(string type) => Controllers.FirstOrDefault(t => t.Type == type) ?? new(type, type, []);
}

public sealed partial class PveClient
{
    /// <summary>A list with its pending changes (<c>?pending=1</c>): the values once applied, and the state.</summary>
    async Task<PveSdnItem[]> SdnListAsync(string path, string idKey, CancellationToken ct)
    {
        var data = await GetAsync($"{path}?pending=1", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e =>
        {
            var all = Flat(e);
            if (e.TryGetProperty("pending", out var pending) && pending.ValueKind == JsonValueKind.Object)
                foreach (var (k, v) in Flat(pending)) all[k] = v;
            all.Remove("pending");
            return new PveSdnItem(all.GetValueOrDefault(idKey, ""), all.GetValueOrDefault("type", ""), all, all.GetValueOrDefault("state") is { Length: > 0 } st ? st : null);
        }).Where(x => x.Id.Length > 0).OrderBy(x => x.Id, StringComparer.Ordinal)];
    }

    public Task<PveSdnItem[]> SdnZonesAsync(CancellationToken ct) => SdnListAsync("cluster/sdn/zones", "zone", ct);
    public Task<PveSdnItem[]> SdnVnetsAsync(CancellationToken ct) => SdnListAsync("cluster/sdn/vnets", "vnet", ct);
    public Task<PveSdnItem[]> SdnSubnetsAsync(string vnet, CancellationToken ct) => SdnListAsync($"cluster/sdn/vnets/{E(vnet)}/subnets", "subnet", ct);
    public Task<PveSdnItem[]> SdnControllersAsync(CancellationToken ct) => SdnListAsync("cluster/sdn/controllers", "controller", ct);

    /// <summary>"zones", "vnets", "controllers" or "vnets/{vnet}/subnets": adds one (<paramref name="values"/> with its id key and type); pending until applied.</summary>
    public async Task CreateSdnAsync(string kind, IReadOnlyDictionary<string, string> values, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, $"cluster/sdn/{kind}", values, ct).ConfigureAwait(false);

    public async Task UpdateSdnAsync(string kind, string id, IReadOnlyDictionary<string, string> values, IReadOnlyList<string> delete, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [.. values];
        if (delete.Count > 0) form.Add(P("delete", string.Join(',', delete)));
        await CallAsync(HttpMethod.Put, $"cluster/sdn/{kind}/{E(id)}", form, ct).ConfigureAwait(false);
    }

    public async Task DeleteSdnAsync(string kind, string id, CancellationToken ct) => await CallAsync(HttpMethod.Delete, $"cluster/sdn/{kind}/{E(id)}", null, ct).ConfigureAwait(false);

    /// <summary>Applies the pending SDN configuration on every node; the task's UPID.</summary>
    public Task<string> ApplySdnAsync(CancellationToken ct) => TaskAsync(HttpMethod.Put, "cluster/sdn", null, ct);

    /// <summary>Drops the pending SDN changes (Proxmox 8.1 on).</summary>
    public async Task RollbackSdnAsync(CancellationToken ct) => await CallAsync(HttpMethod.Post, "cluster/sdn/rollback", null, ct).ConfigureAwait(false);
}
