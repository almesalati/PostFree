using PostFree.Core.Proxmox;

namespace PostFree.Core.Tests;

/// <summary>The New container builder's spec as Proxmox gets it: features, mount points (volumes and bind mounts), the network device, DNS.</summary>
public sealed class PveCtSpecTests
{
    [Fact]
    public void A_container_with_mounts_a_static_nic_and_dns()
    {
        var spec = new PveCtSpec("pve1", 200, "app-01", "local:vztmpl/debian-12.tar.zst", "local-lvm")
        {
            DiskGiB = 16, Pool = "lab", Tags = "app;prod", OnBoot = true, Password = "secret", SshKeys = "ssh-ed25519 AAAA me\n",
            Keyctl = true, Fuse = true, Cores = null, CpuLimit = 1.5, MemoryMiB = 2048, SwapMiB = 0,
            Mounts = [new("/data", "local-lvm", 32) { ReadOnly = true }, new("/srv", null, 0, "/tank/media") { Backup = true }],
            Bridge = "vmbr0", Ip = "10.0.0.5/24", Gateway = "10.0.0.1", Ip6 = "auto", Gateway6 = "fd00::1", Vlan = 20, Mac = "BC:24:11:AA:BB:CC",
            DnsDomain = "lan", DnsServers = "1.1.1.1 9.9.9.9", Start = true,
        };
        var form = spec.Form().ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Equal(("local-lvm:16", "1", "nesting=1,keyctl=1,fuse=1"), (form["rootfs"], form["unprivileged"], form["features"]));
        Assert.Equal("ssh-ed25519 AAAA me\n", form["ssh-public-keys"]);
        Assert.False(form.ContainsKey("cores")); // all of the node's
        Assert.Equal(("1.5", "2048", "0"), (form["cpulimit"], form["memory"], form["swap"]));
        Assert.Equal("local-lvm:32,mp=/data,backup=1,ro=1", form["mp0"]);
        Assert.Equal("/tank/media,mp=/srv", form["mp1"]); // a bind mount is never backed up
        Assert.Equal("name=eth0,bridge=vmbr0,hwaddr=BC:24:11:AA:BB:CC,ip=10.0.0.5/24,gw=10.0.0.1,ip6=auto,tag=20,firewall=1", form["net0"]); // no gw6 with SLAAC
        Assert.Equal(("lan", "1.1.1.1 9.9.9.9", "lab", "app;prod", "1", "1"), (form["searchdomain"], form["nameserver"], form["pool"], form["tags"], form["onboot"], form["start"]));

        // Privileged: no keyctl; DHCP: no gateway; no bridge: no network device; no password: none sent.
        var plain = new PveCtSpec("pve1", 201, "c", "local:vztmpl/a.tar.xz", "local-lvm") { Unprivileged = false, Nesting = false, Keyctl = true, Gateway = "10.0.0.1" }
            .Form().ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Equal("0", plain["unprivileged"]);
        Assert.False(plain.ContainsKey("features") || plain.ContainsKey("net0") || plain.ContainsKey("password") || plain.ContainsKey("start"));
        var dhcp = new PveCtSpec("pve1", 202, "d", "t", "s") { Bridge = "vmbr0", Gateway = "10.0.0.1", Firewall = false }.Form().Single(kv => kv.Key == "net0").Value;
        Assert.Equal("name=eth0,bridge=vmbr0,ip=dhcp", dhcp);
    }
}
