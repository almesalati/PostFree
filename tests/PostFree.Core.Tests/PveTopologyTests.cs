using PostFree.Core.Proxmox;

namespace PostFree.Core.Tests;

/// <summary>The network map's graph: ports into bonds into bridges, VLANs on their raw device, SDN VNets on their zone's bridge, guests on their bridges and VNets.</summary>
public sealed class PveTopologyTests
{
    static PveInterface Iface(string name, string type, params (string Key, string Value)[] keys)
    {
        Dictionary<string, string> all = new() { ["iface"] = name, ["type"] = type, ["active"] = "1" };
        foreach (var (k, v) in keys) all[k] = v;
        return new(name, type, all);
    }

    static PveTopoGuest Guest(int vmid, string name, string type, string status, int template = 0, params (string Key, string Value)[] nets) =>
        new(new PveResource { Id = $"{type}/{vmid}", Type = type, Node = "pve1", VmId = vmid, Name = name, Status = status, Template = template },
            nets.ToDictionary(n => n.Key, n => n.Value));

    static readonly PveTopoNode Node = new("pve1", true,
    [
        Iface("eno1", "eth"), Iface("eno2", "eth"), Iface("bond0", "bond", ("slaves", "eno1 eno2"), ("bond_mode", "802.3ad")),
        Iface("vmbr0", "bridge", ("bridge_ports", "bond0"), ("cidr", "192.168.1.2/24"), ("bridge_vlan_aware", "1")), Iface("vmbr0.20", "vlan", ("cidr", "10.20.0.2/24")),
    ], Pending: true);

    static readonly PveSdnItem[] Vnets = [new("web", "", new Dictionary<string, string> { ["vnet"] = "web", ["zone"] = "lab", ["tag"] = "30" }, "new")];
    static readonly PveSdnItem[] Zones = [new("lab", "vlan", new Dictionary<string, string> { ["zone"] = "lab", ["type"] = "vlan", ["bridge"] = "vmbr0" }, null)];

    static readonly PveTopoGuest[] Guests =
    [
        Guest(100, "web", "qemu", "running", 0, ("net0", "virtio=BC:24:11:00:00:01,bridge=vmbr0,tag=10"), ("net1", "virtio=BC:24:11:00:00:02,bridge=web,link_down=1")),
        Guest(101, "db", "lxc", "stopped", 0, ("net0", "name=eth0,bridge=vmbr0,ip=10.0.0.5/24,hwaddr=BC:24:11:00:00:03")),
        Guest(9000, "tpl", "qemu", "stopped", 1, ("net0", "virtio=BC:24:11:00:00:09,bridge=vmbr0")),
    ];

    [Fact]
    public void The_graph_follows_the_configuration()
    {
        var t = PveTopologyBuilder.Build([Node], Guests, Vnets, Zones);
        var kinds = t.Items.ToDictionary(i => i.Id, i => i.Kind);
        Assert.Equal(PveTopoKind.Node, kinds["n:pve1"]);
        Assert.Equal((PveTopoKind.Port, PveTopoKind.Bond, PveTopoKind.Bridge, PveTopoKind.Vlan, PveTopoKind.Vnet),
            (kinds["i:pve1:eno1"], kinds["i:pve1:bond0"], kinds["i:pve1:vmbr0"], kinds["i:pve1:vmbr0.20"], kinds["v:pve1:web"]));
        Assert.False(kinds.ContainsKey("g:9000")); // templates hidden by default

        var links = t.Links.Select(l => (l.From, l.To, l.Label, l.Down)).ToList();
        Assert.Contains(("i:pve1:eno1", "i:pve1:bond0", (string?)null, false), links);
        Assert.Contains(("i:pve1:bond0", "i:pve1:vmbr0", (string?)null, false), links);
        Assert.Contains(("i:pve1:vmbr0", "i:pve1:vmbr0.20", "VLAN 20", false), links); // from the name
        Assert.Contains(("i:pve1:vmbr0", "v:pve1:web", "tag 30", false), links); // the VNet on its zone's bridge
        Assert.Contains(("i:pve1:vmbr0", "g:100", "net0 tag 10", false), links);
        Assert.Contains(("v:pve1:web", "g:100", "net1", true), links); // link_down
        Assert.Contains(("i:pve1:vmbr0", "g:101", "net0", true), links); // a stopped guest's links are down

        var node = t.Items.Single(i => i.Id == "n:pve1");
        Assert.True(node is { Pending: true, Up: true });
        Assert.Equal("1 bridges · 2 guests · changes to apply", node.Detail);
        Assert.Equal("802.3ad", t.Items.Single(i => i.Id == "i:pve1:bond0").Detail);
        Assert.Equal("192.168.1.2/24 VLAN aware", t.Items.Single(i => i.Id == "i:pve1:vmbr0").Detail);
        var db = t.Items.Single(i => i.Id == "g:101");
        Assert.True(db is { Up: false, GuestType: "lxc", Detail: "CT 101 10.0.0.5/24" });
        Assert.Contains("BC:24:11:00:00:03", db.Search, StringComparison.Ordinal);
        Assert.Contains("BC:24:11:00:00:01", t.Items.Single(i => i.Id == "g:100").Search, StringComparison.Ordinal);
        Assert.True(t.Items.Single(i => i.Id == "v:pve1:web").Pending);

        var running = PveTopologyBuilder.Build([Node], Guests, Vnets, Zones, showStopped: false, showTemplates: true);
        Assert.Equal(["g:100"], running.Items.Where(i => i.Kind == PveTopoKind.Guest).Select(i => i.Id)); // the stopped template too
    }
}
