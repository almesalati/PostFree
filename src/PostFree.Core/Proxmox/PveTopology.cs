using System.Globalization;

namespace PostFree.Core.Proxmox;

/// <summary>What a network map item is; its column on the map follows this order (left to right).</summary>
public enum PveTopoKind { Port, Bond, Vlan, Bridge, Vnet, Guest, Node }

/// <summary>
/// An item of a cluster's network map: a node (its lane), a physical port, bond, VLAN, bridge or SDN VNet of a node, or a guest. Ids:
/// "n:node", "i:node:iface", "v:node:vnet", "g:vmid".
/// </summary>
public sealed record PveTopoItem(string Id, PveTopoKind Kind, string Node, string Label)
{
    /// <summary>A second line: an address, a bond mode, a guest's id and addresses.</summary>
    public string? Detail { get; init; }
    /// <summary>Running, active, online; false greys it out.</summary>
    public bool Up { get; init; } = true;
    /// <summary>A node with network changes waiting to be applied, or an SDN VNet not applied yet.</summary>
    public bool Pending { get; init; }
    /// <summary>The interface's or VNet's name on its node (for its actions).</summary>
    public string? Name { get; init; }
    public int VmId { get; init; }
    /// <summary>"qemu" or "lxc" for a guest.</summary>
    public string? GuestType { get; init; }
    /// <summary>What a search matches: the label, detail, addresses, MACs, VLAN tags.</summary>
    public string Search { get; init; } = "";
}

/// <summary>A link of the map: from the left item to the right one, with its label (a guest's NIC and tag); dashed when down.</summary>
public sealed record PveTopoLink(string From, string To, string? Label = null, bool Down = false);

/// <summary>A cluster's network map: the items and links; nodes in name order.</summary>
public sealed record PveTopology(IReadOnlyList<PveTopoItem> Items, IReadOnlyList<PveTopoLink> Links)
{
    public static PveTopology Empty { get; } = new([], []);
}

/// <summary>A node's part of the input: its name, whether it is online, its interfaces, whether network changes are pending.</summary>
public sealed record PveTopoNode(string Node, bool Online, IReadOnlyList<PveInterface> Interfaces, bool Pending);

/// <summary>A guest's part of the input: its resource (name, node, status) and its config's network keys (net0…).</summary>
public sealed record PveTopoGuest(PveResource Guest, IReadOnlyDictionary<string, string> Config);

public static class PveTopologyBuilder
{
    static PveTopoKind KindOf(string type) => type switch
    {
        "bridge" or "OVSBridge" => PveTopoKind.Bridge,
        "bond" or "OVSBond" => PveTopoKind.Bond,
        "vlan" or "OVSIntPort" => PveTopoKind.Vlan,
        _ => PveTopoKind.Port,
    };

    static string Words(string? s) => string.Join(' ', (s ?? "").Split([' ', ','], StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// The map: per node its interfaces (ports into bonds, ports and bonds into bridges, raw devices under VLANs), its SDN VNets (on
    /// their zone's bridge, with the tag), and the guests on the node linked by each network device to its bridge or VNet.
    /// <paramref name="showStopped"/> and <paramref name="showTemplates"/> leave guests out.
    /// </summary>
    public static PveTopology Build(IEnumerable<PveTopoNode> nodes, IEnumerable<PveTopoGuest> guests, IReadOnlyList<PveSdnItem> vnets, IReadOnlyList<PveSdnItem> zones,
        bool showStopped = true, bool showTemplates = false)
    {
        List<PveTopoItem> items = [];
        List<PveTopoLink> links = [];
        var byNode = guests.Where(g => g.Guest.Node is not null).ToLookup(g => g.Guest.Node!);
        var zoneOf = zones.ToDictionary(z => z.Id, StringComparer.Ordinal);

        foreach (var n in nodes.OrderBy(n => n.Node, StringComparer.Ordinal))
        {
            var node = n.Node;
            string I(string iface) => $"i:{node}:{iface}";
            var lane = byNode[node].Where(g => (showTemplates || !g.Guest.IsTemplate) && (showStopped || g.Guest.Status == "running")).ToList();
            items.Add(new($"n:{node}", PveTopoKind.Node, node, node)
            {
                Up = n.Online, Pending = n.Pending, Name = node,
                Detail = $"{n.Interfaces.Count(i => KindOf(i.Type) == PveTopoKind.Bridge)} bridges · {lane.Count} guests" + (n.Pending ? " · changes to apply" : ""),
                Search = node,
            });

            var names = n.Interfaces.Select(i => i.Iface).ToHashSet(StringComparer.Ordinal);
            foreach (var i in n.Interfaces)
            {
                var kind = KindOf(i.Type);
                var address = Words($"{i.Get("cidr")} {i.Get("cidr6")}");
                var detail = kind switch
                {
                    PveTopoKind.Bond => Words($"{i.Get("bond_mode")} {address}"),
                    PveTopoKind.Bridge => Words($"{address} {(i.Get("bridge_vlan_aware") == "1" ? "VLAN aware" : "")}"),
                    _ => address,
                };
                items.Add(new(I(i.Iface), kind, node, i.Iface)
                {
                    Up = i.Get("active") == "1" || i.Get("active") is null && n.Online, Name = i.Iface, Detail = detail.Length > 0 ? detail : null,
                    Search = $"{i.Iface} {address} {i.Get("comments")}",
                });
                foreach (var slave in Words(i.Get("slaves")).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(names.Contains)) links.Add(new(I(slave), I(i.Iface)));
                foreach (var port in Words(i.Get("bridge_ports")).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(names.Contains)) links.Add(new(I(port), I(i.Iface)));
                if (kind == PveTopoKind.Vlan)
                {
                    var raw = i.Get("vlan-raw-device") ?? (i.Iface.LastIndexOf('.') is var dot and > 0 ? i.Iface[..dot] : null);
                    var tag = i.Get("vlan-id") ?? (i.Iface.LastIndexOf('.') is var d and > 0 ? i.Iface[(d + 1)..] : null);
                    if (raw is not null && names.Contains(raw)) links.Add(new(I(raw), I(i.Iface), tag is null ? null : $"VLAN {tag}"));
                }
            }

            // SDN VNets on this node: on their zone's bridge (VLAN and QinQ zones), otherwise on their own.
            foreach (var v in vnets)
            {
                var zone = v.Get("zone") is { } zid ? zoneOf.GetValueOrDefault(zid) : null;
                if (zone?.Get("nodes") is { } only && !only.Split(',', StringSplitOptions.TrimEntries).Contains(node)) continue;
                var tag = v.Get("tag");
                items.Add(new($"v:{node}:{v.Id}", PveTopoKind.Vnet, node, v.Id)
                {
                    Name = v.Id, Pending = v.State is not null, Up = v.State != "deleted",
                    Detail = Words($"{zone?.Type ?? "SDN"} {v.Get("zone")} {(tag is null ? "" : $"tag {tag}")}"), Search = $"{v.Id} {v.Get("alias")} {v.Get("zone")} {tag}",
                });
                if (zone?.Get("bridge") is { } bridge && names.Contains(bridge)) links.Add(new(I(bridge), $"v:{node}:{v.Id}", tag is null ? null : $"tag {tag}"));
            }

            foreach (var g in lane.OrderBy(g => g.Guest.VmId))
            {
                var r = g.Guest;
                var id = $"g:{r.VmId}";
                var running = r.Status == "running";
                List<string> search = [r.Name ?? "", r.VmId?.ToString(CultureInfo.InvariantCulture) ?? ""];
                List<string> addresses = [];
                foreach (var (key, value) in g.Config.Where(kv => kv.Key.StartsWith("net", StringComparison.Ordinal) && kv.Key[3..].All(char.IsDigit))
                             .OrderBy(kv => int.Parse(kv.Key[3..], CultureInfo.InvariantCulture)))
                {
                    var bridge = PveOptions.Get(value, "bridge");
                    var tag = PveOptions.Get(value, "tag");
                    var ip = PveOptions.Get(value, "ip");
                    var mac = PveOptions.Get(value, "hwaddr") ?? PveOptions.Parse(value).FirstOrDefault(p => p.Value.Count(c => c == ':') == 5).Value;
                    if (ip is { Length: > 0 } && ip != "dhcp") addresses.Add(ip);
                    search.AddRange([bridge ?? "", tag ?? "", mac ?? "", ip ?? ""]);
                    var target = bridge is null ? null : names.Contains(bridge) ? I(bridge) : vnets.Any(v => v.Id == bridge) ? $"v:{node}:{bridge}" : null;
                    if (target is not null)
                        links.Add(new(target, id, Words($"{key} {(tag is null ? "" : $"tag {tag}")}"), Down: !running || PveOptions.Get(value, "link_down") == "1"));
                }
                items.Add(new(id, PveTopoKind.Guest, node, r.Name ?? $"{r.VmId}")
                {
                    VmId = r.VmId ?? 0, GuestType = r.Type, Up = running, Name = r.Name,
                    Detail = Words($"{(r.IsTemplate ? "template" : r.Type == "lxc" ? "CT" : "VM")} {r.VmId} {string.Join(' ', addresses)}"),
                    Search = string.Join(' ', search),
                });
            }
        }
        return new(items, links);
    }
}
