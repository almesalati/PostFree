using System.Globalization;

namespace PostFree.Core.Proxmox;

/// <summary>A disk of a new VM: its bus ("scsi", "virtio", "sata", "ide"), storage, size and options.</summary>
public sealed record PveVmDisk(string Bus, string Storage, int SizeGiB)
{
    /// <summary>"raw", "qcow2", "vmdk"; null: the storage's default.</summary>
    public string? Format { get; init; }
    /// <summary>"writeback", "none"…; null: Proxmox's default (no cache).</summary>
    public string? Cache { get; init; }
    public bool Discard { get; init; } = true;
    public bool Ssd { get; init; }
    public bool IoThread { get; init; } = true;
    public bool Backup { get; init; } = true;
}

/// <summary>
/// A new VM as the New VM builder describes it: general (id, name, pool, tags, start at boot), OS (an ISO, a drivers ISO, the OS
/// type), system (BIOS, machine, SCSI controller, EFI disk, TPM, guest agent), disks, CPU, memory and network.
/// <see cref="Form"/> is what <see cref="PveClient.CreateVmAsync(PveVmSpec, CancellationToken)"/> sends.
/// </summary>
public sealed record PveVmSpec(string Node, int VmId, string Name)
{
    public string? Pool { get; init; }
    /// <summary>";"-separated.</summary>
    public string? Tags { get; init; }
    public bool OnBoot { get; init; }

    /// <summary>"l26", "win11", "win10", "other"…</summary>
    public string OsType { get; init; } = "l26";
    /// <summary>The installer ISO in the CD drive (ide2); null: no CD drive.</summary>
    public string? Iso { get; init; }
    /// <summary>A second CD drive with drivers (Windows: virtio-win.iso).</summary>
    public string? DriversIso { get; init; }

    /// <summary>"seabios" or "ovmf" (UEFI).</summary>
    public string Bios { get; init; } = "seabios";
    /// <summary>"q35"; null: Proxmox's default (i440fx).</summary>
    public string? Machine { get; init; }
    public string ScsiController { get; init; } = "virtio-scsi-single";
    /// <summary>With UEFI: the EFI disk's storage (null: none).</summary>
    public string? EfiStorage { get; init; }
    public bool PreEnrolledKeys { get; init; } = true;
    /// <summary>A TPM 2.0's storage (null: none).</summary>
    public string? TpmStorage { get; init; }
    public bool Agent { get; init; } = true;

    public IReadOnlyList<PveVmDisk> Disks { get; init; } = [];

    public int Sockets { get; init; } = 1;
    public int Cores { get; init; } = 2;
    /// <summary>"x86-64-v2-AES", "host"…; null: Proxmox's default.</summary>
    public string? CpuType { get; init; } = "x86-64-v2-AES";
    public bool Numa { get; init; }

    public int MemoryMiB { get; init; } = 2048;
    public bool Ballooning { get; init; } = true;
    /// <summary>With ballooning: the least it gets back down to (null: no minimum set).</summary>
    public int? MinMemoryMiB { get; init; }

    /// <summary>The NIC's bridge (or SDN VNet); null: no NIC.</summary>
    public string? Bridge { get; init; }
    public string NetModel { get; init; } = "virtio";
    public int? Vlan { get; init; }
    public bool Firewall { get; init; } = true;
    /// <summary>null: Proxmox makes one up.</summary>
    public string? Mac { get; init; }

    public bool Start { get; init; }

    public bool IsWindows => OsType.StartsWith("win", StringComparison.Ordinal);

    /// <summary>A guess at the OS type from an ISO's name ("Win11_23H2.iso" → win11, "debian-12.iso" → l26); null when it can't tell.</summary>
    public static string? GuessOs(string? iso)
    {
        var name = (iso ?? "").ToLowerInvariant();
        if (name.Length == 0 || name.Contains("virtio", StringComparison.Ordinal)) return null;
        if (name.Contains("win", StringComparison.Ordinal) || name.Contains("windows", StringComparison.Ordinal))
            return name.Contains("10", StringComparison.Ordinal) || name.Contains("2016", StringComparison.Ordinal) || name.Contains("2019", StringComparison.Ordinal) ? "win10"
                : name.Contains("win7", StringComparison.Ordinal) ? "win7" : "win11";
        string[] linux = ["debian", "ubuntu", "fedora", "rocky", "alma", "centos", "rhel", "arch", "opensuse", "suse", "mint", "alpine", "kali", "nixos", "proxmox", "linux", "talos", "truenas-scale"];
        if (linux.Any(l => name.Contains(l, StringComparison.Ordinal))) return "l26";
        return name.Contains("freebsd", StringComparison.Ordinal) || name.Contains("pfsense", StringComparison.Ordinal) || name.Contains("opnsense", StringComparison.Ordinal) ? "other" : null;
    }

    static string N(int n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>The disks' config keys: each bus numbered from 0 (IDE leaves ide2 for the CD drive).</summary>
    public IReadOnlyList<(string Key, PveVmDisk Disk)> DiskKeys()
    {
        Dictionary<string, int> next = [];
        List<(string, PveVmDisk)> keys = [];
        foreach (var d in Disks)
        {
            var i = next.GetValueOrDefault(d.Bus);
            if (d.Bus == "ide" && i == 2) i++;
            next[d.Bus] = i + 1;
            keys.Add(($"{d.Bus}{N(i)}", d));
        }
        return keys;
    }

    /// <summary>The create call's keys, in a stable order.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Form()
    {
        List<KeyValuePair<string, string>> f = [];
        void P(string k, string v) => f.Add(new(k, v));
        P("vmid", N(VmId));
        P("name", Name);
        if (Pool is { Length: > 0 }) P("pool", Pool);
        if (Tags is { Length: > 0 }) P("tags", Tags);
        if (OnBoot) P("onboot", "1");
        P("ostype", OsType);
        P("bios", Bios);
        if (Machine is { Length: > 0 }) P("machine", Machine);
        P("scsihw", ScsiController);
        if (Bios == "ovmf" && EfiStorage is { Length: > 0 }) P("efidisk0", $"{EfiStorage}:1,efitype=4m,pre-enrolled-keys={(PreEnrolledKeys ? 1 : 0)}");
        if (TpmStorage is { Length: > 0 }) P("tpmstate0", $"{TpmStorage}:1,version=v2.0");
        if (Agent) P("agent", "1");
        P("sockets", N(Sockets));
        P("cores", N(Cores));
        if (CpuType is { Length: > 0 }) P("cpu", CpuType);
        if (Numa) P("numa", "1");
        P("memory", N(MemoryMiB));
        if (!Ballooning) P("balloon", "0");
        else if (MinMemoryMiB is { } min && min < MemoryMiB) P("balloon", N(min));
        var disks = DiskKeys();
        foreach (var (key, d) in disks)
        {
            var value = $"{d.Storage}:{N(d.SizeGiB)}";
            if (d.Format is { Length: > 0 }) value += $",format={d.Format}";
            if (d.Cache is { Length: > 0 }) value += $",cache={d.Cache}";
            if (d.Discard) value += ",discard=on";
            if (d.Ssd && d.Bus != "virtio") value += ",ssd=1";
            if (d.IoThread && d.Bus is "scsi" or "virtio") value += ",iothread=1";
            if (!d.Backup) value += ",backup=0";
            P(key, value);
        }
        if (Iso is { Length: > 0 }) P("ide2", $"{Iso},media=cdrom");
        if (DriversIso is { Length: > 0 })
            P(disks.Any(d => d.Key == "ide0") ? disks.Any(d => d.Key == "ide1") ? "sata5" : "ide1" : "ide0", $"{DriversIso},media=cdrom");
        if (Bridge is { Length: > 0 })
        {
            var net = Mac is { Length: > 0 } ? $"{NetModel}={Mac}" : NetModel;
            net += $",bridge={Bridge}";
            if (Vlan is { } tag) net += $",tag={N(tag)}";
            if (Firewall) net += ",firewall=1";
            P("net0", net);
        }
        // Boot from the first disk, then the installer, then the network.
        List<string> order = [.. disks.Take(1).Select(d => d.Key)];
        if (Iso is { Length: > 0 }) order.Add("ide2");
        if (Bridge is { Length: > 0 }) order.Add("net0");
        if (order.Count > 0) P("boot", "order=" + string.Join(';', order));
        if (Start) P("start", "1");
        return f;
    }
}

public sealed partial class PveClient
{
    /// <summary>Creates a VM from the builder's <paramref name="spec"/>; the task's UPID.</summary>
    public Task<string> CreateVmAsync(PveVmSpec spec, CancellationToken ct) => TaskAsync(HttpMethod.Post, $"nodes/{E(spec.Node)}/qemu", spec.Form(), ct);
}
