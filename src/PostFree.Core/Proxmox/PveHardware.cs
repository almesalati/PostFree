using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PostFree.Core.Proxmox;

/// <summary>What a row of a guest's Hardware list is (it picks the editor); the list is in this order.</summary>
public enum PveHardwareKind
{
    Memory, Processors, Bios, Display, Machine, Controller, RootFs, Disk, MountPoint, EfiDisk, Tpm, CdDrive, CloudInit, Network, Usb, Pci, Serial, Other,
    Unused, Features, Boot, Agent,
}

/// <summary>
/// A row of a guest's Hardware list: its config key, kind, label, and value as shown; <see cref="Pending"/> is the value after the
/// next start when a change waits for one ("" when the device goes then).
/// </summary>
public sealed record PveHardwareItem(string Key, PveHardwareKind Kind, string Label, string Value, string? Pending = null)
{
    public bool IsPending => Pending is not null;
    public string PendingText => Pending is null ? "" : Pending.Length == 0 ? "removed at the next start" : $"at the next start: {Pending}";

    /// <summary>Devices go (a disk becomes an unused disk, an unused disk is deleted); settings such as memory stay.</summary>
    public bool CanRemove => Kind is PveHardwareKind.Disk or PveHardwareKind.MountPoint or PveHardwareKind.EfiDisk or PveHardwareKind.Tpm or PveHardwareKind.CdDrive
        or PveHardwareKind.CloudInit or PveHardwareKind.Network or PveHardwareKind.Usb or PveHardwareKind.Pci or PveHardwareKind.Serial or PveHardwareKind.Other or PveHardwareKind.Unused;

    /// <summary>A volume on a storage (not a bind mount or a passed-through device): it can move to another storage.</summary>
    public bool CanMove => Kind is PveHardwareKind.Disk or PveHardwareKind.RootFs or PveHardwareKind.EfiDisk or PveHardwareKind.Tpm
        || Kind == PveHardwareKind.MountPoint && !Value.StartsWith('/');

    public bool CanResize => Kind is PveHardwareKind.Disk or PveHardwareKind.RootFs || Kind == PveHardwareKind.MountPoint && !Value.StartsWith('/');
}

/// <summary>
/// A config value's options ("virtio=AA:BB,bridge=vmbr0,tag=10") as ordered pairs; a bare part ("local-lvm:vm-100-disk-0",
/// "0000:01:00.0") has an empty key.
/// </summary>
public static class PveOptions
{
    public static List<KeyValuePair<string, string>> Parse(string? text) =>
        [.. (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.IndexOf('=') is var i and >= 0 ? new KeyValuePair<string, string>(p[..i], p[(i + 1)..]) : new("", p))];

    public static string? Get(string? text, string key) => Parse(text).Where(p => p.Key == key).Select(p => p.Value).FirstOrDefault();

    public static string Join(IEnumerable<KeyValuePair<string, string>> pairs) => string.Join(',', pairs.Select(p => p.Key.Length == 0 ? p.Value : $"{p.Key}={p.Value}"));

    /// <summary>Sets <paramref name="key"/> where it is (or last); null or "" removes it.</summary>
    public static string Set(string? text, string key, string? value)
    {
        var pairs = Parse(text);
        var at = pairs.FindIndex(p => p.Key == key);
        if (string.IsNullOrEmpty(value)) { if (at >= 0) pairs.RemoveAt(at); }
        else if (at >= 0) pairs[at] = new(key, value);
        else pairs.Add(new(key, value));
        return Join(pairs);
    }

    /// <summary>What an edit sends: the keys of <paramref name="keys"/> whose value changed, and those that are gone.</summary>
    public static (Dictionary<string, string> Set, List<string> Delete) Changes(IReadOnlyDictionary<string, string>? was, IReadOnlyDictionary<string, string> want, IEnumerable<string> keys)
    {
        Dictionary<string, string> set = [];
        List<string> delete = [];
        foreach (var key in keys)
        {
            var before = was?.GetValueOrDefault(key) is { Length: > 0 } b ? b : null;
            var after = want.GetValueOrDefault(key) is { Length: > 0 } a ? a : null;
            if (after is not null && after != before) set[key] = after;
            else if (after is null && before is not null) delete.Add(key);
        }
        return (set, delete);
    }
}

/// <summary>A guest's hardware from its config: the list, free slots, the boot order and the agent setting.</summary>
public static partial class PveHardware
{
    [GeneratedRegex(@"^(?<p>[a-z]+)(?<n>\d+)$")]
    private static partial Regex Numbered();

    [GeneratedRegex(@"^(scsi|virtio|sata|ide)\d+$")]
    private static partial Regex VmDisk();

    /// <summary>The buses a VM's disk can sit on, and how many slots each has.</summary>
    public static IReadOnlyList<string> Buses { get; } = ["scsi", "virtio", "sata", "ide"];

    static int Slots(string prefix) => prefix switch
    {
        "scsi" => 31, "virtio" => 16, "sata" => 6, "ide" => 4, "net" => 32, "usb" => 14, "hostpci" => 16, "serial" => 4, "mp" => 256, "unused" => 256, "dev" => 256, _ => 32,
    };

    /// <summary>The first free key of <paramref name="prefix"/> ("scsi" gives "scsi1" when scsi0 is used), or null when all are.</summary>
    public static string? FreeKey(IReadOnlyDictionary<string, string> all, string prefix) =>
        Enumerable.Range(0, Slots(prefix)).Select(i => prefix + i.ToString(CultureInfo.InvariantCulture)).FirstOrDefault(k => !all.ContainsKey(k));

    /// <summary>The order the VM boots from: the keys of "boot: order=…" (empty: Proxmox's default).</summary>
    public static IReadOnlyList<string> BootOrder(IReadOnlyDictionary<string, string> all) =>
        PveOptions.Get(all.GetValueOrDefault("boot"), "order") is { Length: > 0 } order ? order.Split(';', StringSplitOptions.RemoveEmptyEntries) : [];

    /// <summary>What a VM can boot from: its disks, CD drives and network devices.</summary>
    public static IReadOnlyList<string> BootCandidates(IReadOnlyDictionary<string, string> all) =>
        [.. all.Where(kv => VmDisk().IsMatch(kv.Key) && !kv.Value.Contains("cloudinit", StringComparison.Ordinal) || kv.Key.StartsWith("net", StringComparison.Ordinal) && Numbered().IsMatch(kv.Key))
            .Select(kv => kv.Key).OrderBy(k => k, KeyOrder.Instance)];

    /// <summary>Is the QEMU guest agent on in the config ("agent: 1", "agent: enabled=1,…")?</summary>
    public static bool AgentEnabled(IReadOnlyDictionary<string, string> all) =>
        PveOptions.Parse(all.GetValueOrDefault("agent")).FirstOrDefault(p => p.Key is "" or "enabled").Value == "1";

    /// <summary>The hardware list of a config, in <see cref="PveHardwareKind"/> order.</summary>
    public static IReadOnlyList<PveHardwareItem> Items(PveGuestKind kind, IReadOnlyDictionary<string, string> all)
    {
        string? S(string k) => all.GetValueOrDefault(k) is { Length: > 0 } v ? v : null;
        List<PveHardwareItem> items = [];
        void Add(string key, PveHardwareKind k, string label, string value) => items.Add(new(key, k, label, value));
        if (kind == PveGuestKind.Qemu)
        {
            Add("memory", PveHardwareKind.Memory, "Memory", $"{S("memory") ?? "512"} MiB" + S("balloon") switch { "0" => " · no ballooning", { } b => $" · at least {b} MiB", null => "" });
            var sockets = int.TryParse(S("sockets"), out var so) ? so : 1;
            var cores = int.TryParse(S("cores"), out var co) ? co : 1;
            var type = PveOptions.Parse(S("cpu")).FirstOrDefault(p => p.Key is "" or "cputype").Value;
            Add("cores", PveHardwareKind.Processors, "Processors", $"{sockets * cores} ({sockets} socket{(sockets == 1 ? "" : "s")}, {cores} core{(cores == 1 ? "" : "s")}) · {type ?? "default type"}"
                + (S("cpulimit") is { } limit && limit != "0" ? $" · limit {limit}" : "") + (S("numa") == "1" ? " · NUMA" : ""));
            Add("bios", PveHardwareKind.Bios, "BIOS", S("bios") == "ovmf" ? "OVMF (UEFI)" : "SeaBIOS");
            Add("vga", PveHardwareKind.Display, "Display", S("vga") ?? "Default");
            Add("machine", PveHardwareKind.Machine, "Machine", S("machine") ?? "Default (i440fx)");
            Add("scsihw", PveHardwareKind.Controller, "SCSI controller", S("scsihw") ?? "Default (LSI 53C895A)");
            Add("boot", PveHardwareKind.Boot, "Boot order", BootOrder(all) is { Count: > 0 } order ? string.Join(", ", order) : S("boot") ?? "Default");
            Add("agent", PveHardwareKind.Agent, "QEMU guest agent", AgentEnabled(all) ? "enabled" : "disabled");
        }
        else
        {
            Add("memory", PveHardwareKind.Memory, "Memory", $"{S("memory") ?? "512"} MiB · swap {S("swap") ?? "512"} MiB");
            Add("cores", PveHardwareKind.Processors, "Cores", (S("cores") ?? "all of the node's") + (S("cpulimit") is { } limit && limit != "0" ? $" · limit {limit}" : ""));
            if (S("rootfs") is { } root) Add("rootfs", PveHardwareKind.RootFs, "Root disk", root);
            Add("features", PveHardwareKind.Features, "Features", S("features") ?? "none");
        }
        foreach (var (key, value) in all)
        {
            if (Numbered().Match(key) is not { Success: true } m) continue;
            var p = m.Groups["p"].Value;
            var (k, label) = p switch
            {
                "scsi" or "virtio" or "sata" or "ide" when kind == PveGuestKind.Qemu => value.Contains("cloudinit", StringComparison.Ordinal) ? (PveHardwareKind.CloudInit, "Cloud-init drive")
                    : value.Contains("media=cdrom", StringComparison.Ordinal) ? (PveHardwareKind.CdDrive, "CD/DVD drive") : (PveHardwareKind.Disk, "Hard disk"),
                "efidisk" => (PveHardwareKind.EfiDisk, "EFI disk"),
                "tpmstate" => (PveHardwareKind.Tpm, "TPM state"),
                "mp" => (PveHardwareKind.MountPoint, "Mount point"),
                "net" => (PveHardwareKind.Network, "Network device"),
                "usb" => (PveHardwareKind.Usb, "USB device"),
                "hostpci" => (PveHardwareKind.Pci, "PCI device"),
                "serial" => (PveHardwareKind.Serial, "Serial port"),
                "unused" => (PveHardwareKind.Unused, "Unused disk"),
                "audio" => (PveHardwareKind.Other, "Audio device"),
                "rng" => (PveHardwareKind.Other, "VirtIO RNG"),
                "dev" => (PveHardwareKind.Other, "Device"),
                _ => (PveHardwareKind.Other, ""),
            };
            if (label.Length > 0) Add(key, k, $"{label} ({key})", value);
        }
        return [.. Sorted(items)];
    }

    static IEnumerable<PveHardwareItem> Sorted(IEnumerable<PveHardwareItem> items) => items.OrderBy(i => i.Kind).ThenBy(i => i.Key, KeyOrder.Instance);

    /// <summary>
    /// The list with what waits for the next start: <paramref name="now"/> as running, <paramref name="next"/> with the pending
    /// changes (<see cref="PveClient.PendingAsync"/>); a device that comes shows with an empty value, one that goes as "".
    /// </summary>
    public static IReadOnlyList<PveHardwareItem> WithPending(PveGuestKind kind, IReadOnlyDictionary<string, string> now, IReadOnlyDictionary<string, string> next)
    {
        var before = Items(kind, now);
        var after = Items(kind, next).ToDictionary(i => i.Key);
        List<PveHardwareItem> items = [.. before.Select(i => after.TryGetValue(i.Key, out var n) ? n.Value == i.Value ? i : i with { Pending = n.Value } : i with { Pending = "" })];
        items.AddRange(after.Values.Where(n => !before.Any(i => i.Key == n.Key)).Select(n => n with { Value = "", Pending = n.Value }));
        return [.. Sorted(items)];
    }

    /// <summary>"scsi2" before "scsi10": by prefix, then number.</summary>
    sealed class KeyOrder : IComparer<string>
    {
        public static readonly KeyOrder Instance = new();

        public int Compare(string? x, string? y)
        {
            if (Numbered().Match(x ?? "") is { Success: true } a && Numbered().Match(y ?? "") is { Success: true } b)
            {
                var c = string.CompareOrdinal(a.Groups["p"].Value, b.Groups["p"].Value);
                return c != 0 ? c : int.Parse(a.Groups["n"].Value, CultureInfo.InvariantCulture).CompareTo(int.Parse(b.Groups["n"].Value, CultureInfo.InvariantCulture));
            }
            return string.CompareOrdinal(x, y);
        }
    }
}

/// <summary>A USB device plugged into a node (<c>/nodes/{n}/hardware/usb</c>).</summary>
public sealed record PveUsbDevice(string VendorId, string ProductId, string? Product, string? Manufacturer, string Bus, string Port)
{
    /// <summary>"0781:5583": this device, wherever it is plugged.</summary>
    public string Id => $"{VendorId}:{ProductId}";
    /// <summary>"2-1.3": whatever is plugged into this port.</summary>
    public string PortPath => $"{Bus}-{Port}";
    public string Label => $"{Id} {string.Join(' ', new[] { Manufacturer, Product }.Where(s => !string.IsNullOrWhiteSpace(s)))} (port {PortPath})".Replace("  ", " ", StringComparison.Ordinal);
}

/// <summary>A PCI device of a node (<c>/nodes/{n}/hardware/pci</c>).</summary>
/// <param name="VendorDevice">"10de:1b80": its vendor and device ids (what a mapping checks).</param>
public sealed record PvePciDevice(string Id, string? Vendor, string? Device, int? IommuGroup, string? VendorDevice = null)
{
    public string Label => $"{Id} {Vendor} {Device}{(IommuGroup is >= 0 ? $" (IOMMU group {IommuGroup})" : "")}".Replace("  ", " ", StringComparison.Ordinal);
}

public sealed partial class PveClient
{
    static string? Str(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v)
        ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Null or JsonValueKind.Undefined => null, _ => v.GetRawText() }
        : null;

    /// <summary>
    /// A guest's config as it runs (<c>Now</c>) and as it will be after the next start (<c>Next</c>: changes that wait for one
    /// applied, removals gone).
    /// </summary>
    public async Task<(IReadOnlyDictionary<string, string> Now, IReadOnlyDictionary<string, string> Next)> PendingAsync(PveGuest guest, CancellationToken ct)
    {
        var data = await GetAsync($"{guest.Path}/pending", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        Dictionary<string, string> now = new(StringComparer.Ordinal), next = new(StringComparer.Ordinal);
        foreach (var e in Items(data))
        {
            if (Str(e, "key") is not { } key) continue;
            var value = Str(e, "value");
            if (value is not null) now[key] = value;
            if (Str(e, "delete") is { } d && d != "0") continue;
            if ((Str(e, "pending") ?? value) is { } v) next[key] = v;
        }
        return (now, next);
    }

    /// <summary>Moves a disk ("scsi0"; a container's "rootfs", "mp0") to <paramref name="storage"/>; <paramref name="deleteSource"/> drops the old copy. The task's UPID.</summary>
    public Task<string> MoveDiskAsync(PveGuest guest, string disk, string storage, bool deleteSource, CancellationToken ct) => guest.Kind == PveGuestKind.Qemu
        ? TaskAsync(HttpMethod.Post, $"{guest.Path}/move_disk", [P("disk", disk), P("storage", storage), P("delete", deleteSource)], ct)
        : TaskAsync(HttpMethod.Post, $"{guest.Path}/move_volume", [P("volume", disk), P("storage", storage), P("delete", deleteSource)], ct);

    /// <summary>The USB devices plugged into a node (hubs aside).</summary>
    public async Task<PveUsbDevice[]> UsbDevicesAsync(string node, CancellationToken ct)
    {
        var data = await GetAsync($"nodes/{E(node)}/hardware/usb", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        static string Hex(string? s) => (s ?? "").StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s![2..] : s ?? "";
        return [.. Items(data).Where(e => Str(e, "class") != "9")
            .Select(e => new PveUsbDevice(Hex(Str(e, "vendid")), Hex(Str(e, "prodid")), Str(e, "product"), Str(e, "manufacturer"), Str(e, "busnum") ?? "", Str(e, "usbpath") ?? Str(e, "port") ?? ""))
            .OrderBy(d => d.PortPath, StringComparer.Ordinal)];
    }

    /// <summary>A node's PCI devices (bridges aside), for passthrough.</summary>
    public async Task<PvePciDevice[]> PciDevicesAsync(string node, CancellationToken ct)
    {
        var data = await GetAsync($"nodes/{E(node)}/hardware/pci", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        static string Hex(string? s) => (s ?? "").StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s![2..] : s ?? "";
        return [.. Items(data).Select(e => new PvePciDevice(Str(e, "id") ?? "", Str(e, "vendor_name"), Str(e, "device_name"),
            int.TryParse(Str(e, "iommugroup"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var g) ? g : null,
            Str(e, "vendor") is { } v && Str(e, "device") is { } dev ? $"{Hex(v)}:{Hex(dev)}" : null)).Where(d => d.Id.Length > 0)];
    }
}
