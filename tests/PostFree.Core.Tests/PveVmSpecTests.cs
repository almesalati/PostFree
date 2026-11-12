using PostFree.Core.Proxmox;

namespace PostFree.Core.Tests;

/// <summary>The New VM builder's spec as Proxmox gets it: UEFI with an EFI disk and TPM, disks numbered per bus, a drivers CD, the boot order; the OS guessed from an ISO's name.</summary>
public sealed class PveVmSpecTests
{
    [Fact]
    public void A_windows_vm_with_two_disks_a_drivers_cd_and_a_tagged_nic()
    {
        var spec = new PveVmSpec("pve1", 120, "win-01")
        {
            Pool = "lab", Tags = "win;test", OnBoot = true, OsType = "win11", Iso = "local:iso/Win11.iso", DriversIso = "local:iso/virtio-win.iso",
            Bios = "ovmf", Machine = "q35", EfiStorage = "local-lvm", TpmStorage = "local-lvm", Sockets = 1, Cores = 4, CpuType = "host",
            MemoryMiB = 8192, MinMemoryMiB = 4096,
            Disks = [new("scsi", "local-lvm", 64), new("ide", "nas", 10) { Format = "qcow2", Discard = false }, new("ide", "nas", 10) { IoThread = true }, new("ide", "nas", 10)],
            Bridge = "vmbr0", Vlan = 10, Mac = "BC:24:11:AA:BB:CC", Start = true,
        };
        Assert.Equal(["scsi0", "ide0", "ide1", "ide3"], spec.DiskKeys().Select(d => d.Key)); // ide2 is the CD drive's
        var form = spec.Form().ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Equal("local-lvm:1,efitype=4m,pre-enrolled-keys=1", form["efidisk0"]);
        Assert.Equal("local-lvm:1,version=v2.0", form["tpmstate0"]);
        Assert.Equal("local-lvm:64,discard=on,iothread=1", form["scsi0"]);
        Assert.Equal("nas:10,format=qcow2", form["ide0"]); // IO thread only on scsi and virtio
        Assert.Equal("local:iso/Win11.iso,media=cdrom", form["ide2"]);
        Assert.Equal("local:iso/virtio-win.iso,media=cdrom", form["sata5"]); // ide0 and ide1 hold disks
        Assert.Equal("virtio=BC:24:11:AA:BB:CC,bridge=vmbr0,tag=10,firewall=1", form["net0"]);
        Assert.Equal("order=scsi0;ide2;net0", form["boot"]);
        Assert.Equal(("4096", "1", "lab", "win;test", "1", "host"), (form["balloon"], form["onboot"], form["pool"], form["tags"], form["start"], form["cpu"]));

        // SeaBIOS: no EFI disk even with a storage set; no ballooning sends balloon=0; no NIC, no ISO: boot from the disk only.
        var plain = new PveVmSpec("pve1", 121, "plain") { EfiStorage = "local-lvm", Ballooning = false, Disks = [new("virtio", "local-lvm", 8) { Ssd = true }] }.Form().ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.False(plain.ContainsKey("efidisk0") || plain.ContainsKey("net0") || plain.ContainsKey("ide2"));
        Assert.Equal(("0", "order=virtio0", "local-lvm:8,discard=on,iothread=1"), (plain["balloon"], plain["boot"], plain["virtio0"])); // no ssd on virtio
    }

    [Theory]
    [InlineData("Win11_23H2_English_x64.iso", "win11")]
    [InlineData("en_windows_server_2019_x64.iso", "win10")]
    [InlineData("debian-12.8.0-amd64-netinst.iso", "l26")]
    [InlineData("ubuntu-24.04-live-server-amd64.iso", "l26")]
    [InlineData("OPNsense-24.7-dvd-amd64.iso", "other")]
    [InlineData("virtio-win-0.1.262.iso", null)]
    [InlineData("tools.iso", null)]
    public void The_os_is_guessed_from_the_iso(string iso, string? os) => Assert.Equal(os, PveVmSpec.GuessOs(iso));
}
