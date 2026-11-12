using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// A guest's Hardware section: memory, processors, BIOS, display, machine, controller, disks, CD drives, network devices, USB and
/// PCI passthrough, serial ports, EFI disk and TPM, unused disks, boot order and the agent (a container's memory, cores, root disk,
/// mount points, network devices and features). Add, edit, detach or remove, move a disk to another storage, resize it; a change a
/// running guest can't take at once shows as pending until its next start. Any row can be edited as its raw value.
/// </summary>
public sealed partial class PveGuestTabViewModel
{
    [ObservableProperty] public partial IReadOnlyList<PveHardwareItem> Hardware { get; private set; } = [];
    [ObservableProperty] public partial PveHardwareItem? SelectedHardware { get; set; }

    /// <summary>The config after the next start (pending changes in): free slots and the boot order come from it.</summary>
    IReadOnlyDictionary<string, string> _next = new Dictionary<string, string>();

    IReadOnlyDictionary<string, string> Next => _next.Count > 0 ? _next : Config?.All ?? new Dictionary<string, string>();

    async Task RefreshHardwareAsync(PveClient client, PveGuest guest)
    {
        var (now, next) = await client.PendingAsync(guest, CancellationToken.None);
        _next = next;
        var keep = SelectedHardware?.Key;
        Hardware = PveHardware.WithPending(guest.Kind, now, next);
        SelectedHardware = Hardware.FirstOrDefault(h => h.Key == keep);
    }

    /// <summary>A read for a form (storages, bridges, ISOs, devices) on the guest's node; null after an alert when it fails.</summary>
    async Task<T?> ReadAsync<T>(string what, Func<PveClient, string, Task<T>> read) where T : class
    {
        if (Session is not { } s || Row?.Resource?.Node is not { } node) return null;
        try { return await read(Proxmox.Client(s), node); }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex))
        {
            _ = Ui.AlertAsync(what, ex.Message);
            return null;
        }
    }

    Task<string[]?> StoragesAsync(string what, string content) =>
        ReadAsync(what, async (client, node) => (string[])[.. (await client.StoragesAsync(node, CancellationToken.None, content)).Where(x => x.Active != 0).Select(x => x.Storage)]);

    /// <summary>Saves config keys (and deletes some); the digest guards against a change made meanwhile.</summary>
    Task<bool> SetConfigAsync(string what, IReadOnlyDictionary<string, string>? set, IReadOnlyList<string>? delete = null)
    {
        if (Row is not { } row || Config is not { } c) return Task.FromResult(false);
        ConfigChanged();
        return RunAsync(row, "Saving…", what, async (client, ct) =>
        {
            await client.UpdateConfigAsync(row.Guest, new() { Other = set, Delete = delete, Digest = c.Digest }, ct);
            return null;
        });
    }

    Task<bool> SetAsync(string what, string key, string value) => SetConfigAsync(what, new Dictionary<string, string> { [key] = value });

    static string? Positive(string text, string label, int min = 1) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min ? null : $"{label}: a whole number from {min}.";

    static string? Optional(string text, Func<string, string?> check) => text.Trim().Length == 0 ? null : check(text);

    static string I(string text) => int.Parse(text.Trim(), CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);

    // ---- Add ----

    /// <summary>Add ▾: "disk", "cd", "net", "usb", "pci", "serial", "efi", "tpm" (VMs); "mp", "net" (containers).</summary>
    [RelayCommand]
    async Task AddHardware(string? kind)
    {
        if (Row is not { } row || Config is null) return;
        switch (kind)
        {
            case "disk" when IsQemu: await AddDiskAsync(row); break;
            case "mp" or "disk": await AddMountPointAsync(row); break;
            case "cd": await EditCdAsync(row, null); break;
            case "net": await EditNicAsync(row, null); break;
            case "usb": await EditUsbAsync(row, null); break;
            case "pci": await EditPciAsync(row, null); break;
            case "serial":
                if (PveHardware.FreeKey(Next, "serial") is { } serial) await SetAsync($"Add {serial} to {row.Name}", serial, "socket");
                break;
            case "efi" or "tpm": await AddStateDiskAsync(row, kind == "efi"); break;
        }
    }

    const string Bus = "Bus", Storage = "Storage", SizeGiB = "Size (GiB)", Discard = "Discard (TRIM)", Ssd = "SSD emulation", IoThread = "IO thread", Backup = "Include in backups";
    static readonly string[] Caches = ["Default (no cache)", "writeback", "writethrough", "directsync", "unsafe", "none"];

    static readonly string[] Formats = ["Default", "raw", "qcow2", "vmdk"];

    async Task AddDiskAsync(PveRow row)
    {
        if (await StoragesAsync("Add disk", "images") is not { } storages) return;
        var form = new BrokerFormViewModel($"Add a disk to {row.Name}", "Add", "VirtIO SCSI (scsi) is the fastest choice for Linux and recent Windows with the VirtIO drivers.")
        {
            BrokerField.Choice(Bus, PveHardware.Buses, "scsi"),
            BrokerField.Choice(Storage, storages),
            BrokerField.Text(SizeGiB, "32"),
            BrokerField.Choice("Format", Formats, help: "Default: raw on block storages (LVM, ZFS, Ceph), qcow2 on file storages; qcow2 and vmdk need a file storage (directory, NFS, SMB)"),
            BrokerField.Choice("Cache", Caches),
            BrokerField.Check(Discard, true, "Gives freed space back to a thin storage"),
            BrokerField.Check(Ssd, false, "Shows the disk as an SSD (not on virtio)"),
            BrokerField.Check(IoThread, true, "Its own IO thread (scsi with the VirtIO SCSI single controller, and virtio)"),
            BrokerField.Check(Backup, true),
        };
        form.Validate = f => f.Value(Storage).Length == 0 ? "Pick a storage." : Positive(f.Value(SizeGiB), SizeGiB)
            ?? (PveHardware.FreeKey(Next, f.Value(Bus)) is null ? $"Every {f.Value(Bus)} slot is in use." : null);
        if (await Ui.ShowDialogAsync(form) != true) return;
        var bus = form.Value(Bus);
        var key = PveHardware.FreeKey(Next, bus)!;
        var value = DiskOptions($"{form.Value(Storage)}:{I(form.Value(SizeGiB))}", form, bus);
        if (form.Value("Format") is var format && format != Formats[0]) value = PveOptions.Set(value, "format", format);
        await SetAsync($"Add {key} to {row.Name}", key, value);
    }

    /// <summary>The disk form's options onto a disk value (an edit keeps the options the form doesn't show).</summary>
    static string DiskOptions(string value, BrokerFormViewModel f, string bus)
    {
        value = PveOptions.Set(value, "cache", f.Value("Cache") is var cache && cache == Caches[0] ? null : cache);
        value = PveOptions.Set(value, "discard", f.Checked(Discard) ? "on" : null);
        value = PveOptions.Set(value, "ssd", f.Checked(Ssd) && bus != "virtio" ? "1" : null);
        value = PveOptions.Set(value, "iothread", f.Checked(IoThread) && bus is "scsi" or "virtio" ? "1" : null);
        return PveOptions.Set(value, "backup", f.Checked(Backup) ? null : "0");
    }

    const string BindMount = "(bind mount: a host directory)", MountPath = "Path in the container", HostPath = "Host directory";

    async Task AddMountPointAsync(PveRow row)
    {
        if (await StoragesAsync("Add mount point", "rootdir") is not { } storages) return;
        var form = new BrokerFormViewModel($"Add a mount point to {row.Name}", "Add", "A new volume on a storage, or a directory of the node (a bind mount, root only).")
        {
            BrokerField.Choice(Storage, [.. storages, BindMount]),
            BrokerField.Text(SizeGiB, "8", help: "For a new volume"),
            BrokerField.Text(HostPath, "", "/srv/data", "For a bind mount"),
            BrokerField.Text(MountPath, "/data"),
            BrokerField.Check(Backup, true, "Bind mounts are never backed up"),
        };
        form.Validate = f => !f.Value(MountPath).Trim().StartsWith('/') ? "The path in the container starts with /."
            : f.Value(Storage) == BindMount ? !f.Value(HostPath).Trim().StartsWith('/') ? "The host directory starts with /." : null
            : Positive(f.Value(SizeGiB), SizeGiB);
        if (await Ui.ShowDialogAsync(form) != true || PveHardware.FreeKey(Next, "mp") is not { } key) return;
        var bind = form.Value(Storage) == BindMount;
        var value = $"{(bind ? form.Value(HostPath).Trim() : $"{form.Value(Storage)}:{I(form.Value(SizeGiB))}")},mp={form.Value(MountPath).Trim()}";
        if (!bind && form.Checked(Backup)) value += ",backup=1";
        await SetAsync($"Add {key} to {row.Name}", key, value);
    }

    async Task AddStateDiskAsync(PveRow row, bool efi)
    {
        var key = efi ? "efidisk0" : "tpmstate0";
        if (Next.ContainsKey(key))
        {
            _ = Ui.AlertAsync(efi ? "EFI disk" : "TPM", $"{row.Name} has one already.");
            return;
        }
        if (await StoragesAsync(efi ? "Add EFI disk" : "Add TPM", "images") is not { } storages) return;
        var form = new BrokerFormViewModel(efi ? $"Add an EFI disk to {row.Name}" : $"Add a TPM to {row.Name}", "Add",
            efi ? "Where UEFI (BIOS: OVMF) keeps its settings, such as the boot entries." : "A TPM 2.0 (Windows 11 asks for one).")
        {
            BrokerField.Choice(Storage, storages),
        };
        if (efi) form.Add(BrokerField.Check("Pre-enrolled keys", true, "Secure Boot on, with Microsoft's keys"));
        if (await Ui.ShowDialogAsync(form) != true) return;
        var value = efi ? $"{form.Value(Storage)}:1,efitype=4m,pre-enrolled-keys={(form.Checked("Pre-enrolled keys") ? 1 : 0)}" : $"{form.Value(Storage)}:1,version=v2.0";
        await SetAsync($"Add {key} to {row.Name}", key, value);
    }

    // ---- Edit ----

    [RelayCommand]
    async Task EditHardware(PveHardwareItem? item)
    {
        if (Row is not { } row || Config is null || (item ?? SelectedHardware) is not { } h) return;
        var value = Next.GetValueOrDefault(h.Key, "");
        switch (h.Kind)
        {
            case PveHardwareKind.Memory: await EditMemoryAsync(row); break;
            case PveHardwareKind.Processors: await EditProcessorsAsync(row); break;
            case PveHardwareKind.Bios: await ChooseAsync(row, "bios", "BIOS", ["SeaBIOS", "ovmf"], "UEFI (ovmf) keeps its settings on an EFI disk: Add > EFI disk."); break;
            case PveHardwareKind.Display: await ChooseAsync(row, "vga", "Display", ["Default", "std", "virtio", "virtio-gl", "qxl", "vmware", "cirrus", "serial0", "none"], "serial0: the serial console only"); break;
            case PveHardwareKind.Machine: await ChooseAsync(row, "machine", "Machine", ["Default (i440fx)", "q35"], "q35 for PCI-Express passthrough; Windows keeps its version (pc-q35-8.1)"); break;
            case PveHardwareKind.Controller:
                await ChooseAsync(row, "scsihw", "SCSI controller", ["Default (LSI 53C895A)", "virtio-scsi-single", "virtio-scsi-pci", "lsi", "lsi53c810", "megasas", "pvscsi"],
                    "virtio-scsi-single: one controller per disk (IO threads)");
                break;
            case PveHardwareKind.Boot: await EditBootOrderAsync(row); break;
            case PveHardwareKind.Agent:
                if (await Ui.ConfirmAsync("QEMU guest agent", $"{(PveHardware.AgentEnabled(Next) ? "Turn off" : "Turn on")} the guest agent of {row.Name}? It applies once the VM is stopped and started again.", "Save"))
                    await SetAsync($"Guest agent of {row.Name}", "agent", PveHardware.AgentEnabled(Next) ? "0" : "1");
                break;
            case PveHardwareKind.Disk: await EditDiskAsync(row, h.Key, value); break;
            case PveHardwareKind.MountPoint: await EditMountPointAsync(row, h.Key, value); break;
            case PveHardwareKind.CdDrive: await EditCdAsync(row, h.Key); break;
            case PveHardwareKind.Network: await EditNicAsync(row, h.Key); break;
            case PveHardwareKind.Usb: await EditUsbAsync(row, h.Key); break;
            case PveHardwareKind.Pci: await EditPciAsync(row, h.Key); break;
            case PveHardwareKind.Unused: await AttachUnusedAsync(row, h.Key, value); break;
            case PveHardwareKind.Features: await EditFeaturesAsync(row, value); break;
            default: await EditRawAsync(h); break;
        }
    }

    /// <summary>Any row as its raw config value, in Proxmox's syntax.</summary>
    [RelayCommand]
    async Task EditRaw(PveHardwareItem? item)
    {
        if ((item ?? SelectedHardware) is { } h) await EditRawAsync(h);
    }

    async Task EditRawAsync(PveHardwareItem h)
    {
        if (Row is not { } row) return;
        var key = h.Kind switch { PveHardwareKind.Memory or PveHardwareKind.Processors => null, _ => h.Key };
        if (key is null)
        {
            _ = Ui.AlertAsync("Edit value", $"{h.Label} spans several keys: use Edit.");
            return;
        }
        var form = new BrokerFormViewModel($"{h.Label} of {row.Name}", "Save", "The value as Proxmox writes it in the config (qm.conf / pct.conf syntax).")
        {
            BrokerField.Text(key, Next.GetValueOrDefault(key, ""), mono: true),
        };
        form.Validate = f => f.Value(key).Trim().Length == 0 ? "A value is needed (Remove takes the device off)." : null;
        if (await Ui.ShowDialogAsync(form) != true || form.Value(key).Trim() == Next.GetValueOrDefault(key)) return;
        await SetAsync($"{h.Label} of {row.Name}", key, form.Value(key).Trim());
    }

    /// <summary>A setting from a list: the first choice is the default (the key is deleted); the current value stays a choice.</summary>
    async Task ChooseAsync(PveRow row, string key, string label, string[] choices, string help)
    {
        var current = Next.GetValueOrDefault(key);
        var bare = PveOptions.Parse(current).FirstOrDefault(p => p.Key is "" or "type").Value;
        var form = new BrokerFormViewModel($"{label} of {row.Name}", "Save")
        {
            BrokerField.Choice(label, bare is null || choices.Contains(bare) ? choices : [.. choices, bare], bare ?? choices[0], help),
        };
        if (await Ui.ShowDialogAsync(form) != true) return;
        var pick = form.Value(label);
        if (pick == (bare ?? choices[0])) return;
        if (pick == choices[0]) await SetConfigAsync($"{label} of {row.Name}", null, [key]);
        else await SetAsync($"{label} of {row.Name}", key, current is not null ? SetBare(current, pick) : pick);
    }

    /// <summary>The bare part (or type=) of a value replaced, its other options kept ("qxl,memory=32" to "virtio,memory=32").</summary>
    static string SetBare(string value, string bare)
    {
        var pairs = PveOptions.Parse(value);
        var at = pairs.FindIndex(p => p.Key is "" or "type");
        if (at >= 0) pairs[at] = new(pairs[at].Key, bare);
        else pairs.Insert(0, new("", bare));
        return PveOptions.Join(pairs);
    }

    async Task EditMemoryAsync(PveRow row)
    {
        var all = Next;
        var memory = all.GetValueOrDefault("memory", "512");
        if (!IsQemu)
        {
            var lxc = new BrokerFormViewModel($"Memory of {row.Name}", "Save")
            {
                BrokerField.Text("Memory (MiB)", memory),
                BrokerField.Text("Swap (MiB)", all.GetValueOrDefault("swap", "512")),
            };
            lxc.Validate = f => Positive(f.Value("Memory (MiB)"), "Memory", 16) ?? Positive(f.Value("Swap (MiB)"), "Swap", 0);
            if (await Ui.ShowDialogAsync(lxc) != true) return;
            await SetConfigAsync($"Memory of {row.Name}", new Dictionary<string, string> { ["memory"] = I(lxc.Value("Memory (MiB)")), ["swap"] = I(lxc.Value("Swap (MiB)")) });
            return;
        }
        var balloon = all.GetValueOrDefault("balloon");
        var form = new BrokerFormViewModel($"Memory of {row.Name}", "Save", "With ballooning the VM gives memory back to the node down to its minimum (it needs the balloon driver: Linux has it, Windows with the VirtIO drivers).")
        {
            BrokerField.Text("Memory (MiB)", memory),
            BrokerField.Check("Ballooning", balloon != "0"),
            BrokerField.Text("Minimum memory (MiB)", balloon is null or "0" ? "" : balloon, "As much as the memory", "With ballooning; blank: no lower limit set"),
        };
        form.Validate = f => Positive(f.Value("Memory (MiB)"), "Memory", 16) ?? Optional(f.Value("Minimum memory (MiB)"), v => Positive(v, "Minimum memory", 1)
            ?? (int.Parse(v, CultureInfo.InvariantCulture) > int.Parse(f.Value("Memory (MiB)"), CultureInfo.InvariantCulture) ? "The minimum is at most the memory." : null));
        if (await Ui.ShowDialogAsync(form) != true) return;
        Dictionary<string, string> set = new() { ["memory"] = I(form.Value("Memory (MiB)")) };
        List<string> delete = [];
        if (!form.Checked("Ballooning")) set["balloon"] = "0";
        else if (form.Value("Minimum memory (MiB)").Trim() is { Length: > 0 } min) set["balloon"] = I(min);
        else if (balloon is not null) delete.Add("balloon");
        await SetConfigAsync($"Memory of {row.Name}", set, delete);
    }

    static readonly string[] CpuTypes = ["Default", "host", "x86-64-v2-AES", "x86-64-v3", "x86-64-v4", "kvm64", "qemu64", "max"];

    async Task EditProcessorsAsync(PveRow row)
    {
        var all = Next;
        if (!IsQemu)
        {
            var lxc = new BrokerFormViewModel($"Cores of {row.Name}", "Save")
            {
                BrokerField.Text("Cores", all.GetValueOrDefault("cores", ""), "All of the node's", "Blank: all of them"),
                BrokerField.Text("CPU limit", all.GetValueOrDefault("cpulimit", ""), "No limit", "In cores' worth of time, such as 1.5"),
            };
            lxc.Validate = f => Optional(f.Value("Cores"), v => Positive(v, "Cores")) ?? Optional(f.Value("CPU limit"), CpuLimit);
            if (await Ui.ShowDialogAsync(lxc) != true) return;
            var (set, delete) = Changes(all, new() { ["cores"] = lxc.Value("Cores").Trim(), ["cpulimit"] = lxc.Value("CPU limit").Trim() });
            if (set.Count + delete.Count > 0) await SetConfigAsync($"Cores of {row.Name}", set, delete);
            return;
        }
        var cpu = all.GetValueOrDefault("cpu");
        var type = PveOptions.Parse(cpu).FirstOrDefault(p => p.Key is "" or "cputype").Value ?? CpuTypes[0];
        var form = new BrokerFormViewModel($"Processors of {row.Name}", "Save", "host is the fastest type, but a VM with it can only move to a node with the same CPU.")
        {
            BrokerField.Text("Sockets", all.GetValueOrDefault("sockets", "1")),
            BrokerField.Text("Cores", all.GetValueOrDefault("cores", "1"), help: "Per socket"),
            BrokerField.Choice("Type", CpuTypes.Contains(type) ? CpuTypes : [.. CpuTypes, type], type),
            BrokerField.Text("CPU limit", all.GetValueOrDefault("cpulimit", ""), "No limit", "In cores' worth of time, such as 1.5"),
            BrokerField.Check("NUMA", all.GetValueOrDefault("numa") == "1", "For VMs with more than one socket"),
        };
        form.Validate = f => Positive(f.Value("Sockets"), "Sockets") ?? Positive(f.Value("Cores"), "Cores") ?? Optional(f.Value("CPU limit"), CpuLimit);
        if (await Ui.ShowDialogAsync(form) != true) return;
        var pick = form.Value("Type");
        var newCpu = pick == CpuTypes[0] ? "" : pick == type ? cpu ?? "" : cpu is null ? pick : SetBare(cpu, pick);
        var (s, d) = Changes(all, new()
        {
            ["sockets"] = I(form.Value("Sockets")), ["cores"] = I(form.Value("Cores")), ["cpu"] = newCpu, ["cpulimit"] = form.Value("CPU limit").Trim(),
            ["numa"] = form.Checked("NUMA") ? "1" : "",
        });
        if (s.Count + d.Count > 0) await SetConfigAsync($"Processors of {row.Name}", s, d);
    }

    static string? CpuLimit(string v) =>
        double.TryParse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n is >= 0 and <= 128 ? null : "CPU limit: a number such as 1.5 (0: no limit).";

    static (Dictionary<string, string> Set, List<string> Delete) Changes(IReadOnlyDictionary<string, string> was, Dictionary<string, string> want) =>
        PveOptions.Changes(was, want, want.Keys);

    async Task EditBootOrderAsync(PveRow row)
    {
        var candidates = PveHardware.BootCandidates(Next);
        var order = PveHardware.BootOrder(Next);
        var form = new BrokerFormViewModel($"Boot order of {row.Name}", "Save", $"The devices to try, first to last, separated by spaces. It has: {string.Join(", ", candidates)}.")
        {
            BrokerField.Text("Order", string.Join(' ', order.Count > 0 ? order : candidates), "scsi0 ide2 net0", mono: true),
        };
        form.Validate = f => f.Value("Order").Split(' ', StringSplitOptions.RemoveEmptyEntries) is var keys && keys.Length == 0 ? "Name at least one device."
            : keys.FirstOrDefault(k => !candidates.Contains(k)) is { } bad ? $"{row.Name} has no {bad}." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        await SetAsync($"Boot order of {row.Name}", "boot", "order=" + string.Join(';', form.Value("Order").Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct()));
    }

    async Task EditDiskAsync(PveRow row, string key, string value)
    {
        var bus = string.Concat(key.TakeWhile(char.IsLetter));
        var cache = PveOptions.Get(value, "cache");
        var form = new BrokerFormViewModel($"{key} of {row.Name}", "Save", $"{PveOptions.Parse(value).FirstOrDefault().Value}. Resize grows it; Move disk puts it on another storage.")
        {
            BrokerField.Choice("Cache", cache is null || Caches.Contains(cache) ? Caches : [.. Caches, cache], cache ?? Caches[0]),
            BrokerField.Check(Discard, PveOptions.Get(value, "discard") == "on"),
            BrokerField.Check(Ssd, PveOptions.Get(value, "ssd") == "1", "Not on virtio"),
            BrokerField.Check(IoThread, PveOptions.Get(value, "iothread") == "1"),
            BrokerField.Check(Backup, PveOptions.Get(value, "backup") != "0"),
        };
        if (await Ui.ShowDialogAsync(form) != true) return;
        var updated = DiskOptions(value, form, bus);
        if (updated != value) await SetAsync($"{key} of {row.Name}", key, updated);
    }

    async Task EditMountPointAsync(PveRow row, string key, string value)
    {
        var form = new BrokerFormViewModel($"{key} of {row.Name}", "Save", PveOptions.Parse(value).FirstOrDefault().Value)
        {
            BrokerField.Text(MountPath, PveOptions.Get(value, "mp") ?? ""),
            BrokerField.Check(Backup, PveOptions.Get(value, "backup") == "1", "Bind mounts are never backed up"),
            BrokerField.Check("Read-only", PveOptions.Get(value, "ro") == "1"),
        };
        form.Validate = f => f.Value(MountPath).Trim().StartsWith('/') ? null : "The path in the container starts with /.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var updated = PveOptions.Set(value, "mp", form.Value(MountPath).Trim());
        updated = PveOptions.Set(updated, "backup", form.Checked(Backup) ? "1" : null);
        updated = PveOptions.Set(updated, "ro", form.Checked("Read-only") ? "1" : null);
        if (updated != value) await SetAsync($"{key} of {row.Name}", key, updated);
    }

    const string NoDisc = "(no disc)", PhysicalDrive = "The node's physical drive";

    /// <summary>A CD drive's disc (an ISO of the node's storages), or a new drive (<paramref name="key"/> null).</summary>
    async Task EditCdAsync(PveRow row, string? key)
    {
        var isos = await ReadAsync("CD/DVD drive", async (client, node) =>
        {
            var storages = await client.StoragesAsync(node, CancellationToken.None, "iso");
            var lists = await Task.WhenAll(storages.Where(x => x.Active != 0).Select(x => client.ContentAsync(node, x.Storage, "iso", CancellationToken.None)));
            return (string[])[.. lists.SelectMany(l => l).Select(v => v.VolId).Order(StringComparer.Ordinal)];
        });
        if (isos is null) return;
        var current = key is null ? null : PveOptions.Parse(Next.GetValueOrDefault(key)).FirstOrDefault().Value;
        var media = current switch { null or "none" => NoDisc, "cdrom" => PhysicalDrive, _ => current };
        string[] choices = [NoDisc, PhysicalDrive, .. isos];
        var form = new BrokerFormViewModel(key is null ? $"Add a CD/DVD drive to {row.Name}" : $"{key} of {row.Name}", key is null ? "Add" : "Save",
            isos.Length == 0 ? "No ISO image on the node's storages yet: upload one in the node's Storage section." : null)
        {
            BrokerField.Choice("Disc", choices.Contains(media) ? choices : [.. choices, media], media),
        };
        if (key is null) form.Add(BrokerField.Choice(Bus, ["ide", "sata", "scsi"], "ide", "IDE works everywhere; SATA or SCSI where the guest has no IDE"));
        form.Validate = f => key is null && PveHardware.FreeKey(Next, f.Value(Bus)) is null ? $"Every {f.Value(Bus)} slot is in use." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var disc = form.Value("Disc") switch { NoDisc => "none", PhysicalDrive => "cdrom", var v => v };
        var slot = key ?? PveHardware.FreeKey(Next, form.Value(Bus))!;
        await SetAsync(key is null ? $"Add {slot} to {row.Name}" : $"{slot} of {row.Name}", slot, key is null ? $"{disc},media=cdrom" : SetBare(Next[key], disc));
    }

    static readonly string[] NicModels = ["virtio", "e1000", "e1000e", "rtl8139", "vmxnet3"];
    const string Bridge = "Bridge", Vlan = "VLAN tag", Mac = "MAC address", FirewallBox = "Firewall", Down = "Disconnected", Rate = "Rate limit (MB/s)";

    /// <summary>A network device of a VM or a container, or a new one (<paramref name="key"/> null).</summary>
    async Task EditNicAsync(PveRow row, string? key)
    {
        if (await ReadAsync("Network device", async (client, node) => (string[])[.. (await client.NetworkAsync(node, CancellationToken.None, "any_bridge")).Select(n => n.Iface).Order(StringComparer.Ordinal)])
            is not { } bridges) return;
        var value = key is null ? null : Next.GetValueOrDefault(key);
        var pairs = PveOptions.Parse(value);
        var bridge = PveOptions.Get(value, "bridge") ?? bridges.FirstOrDefault() ?? "vmbr0";
        var form = new BrokerFormViewModel(key is null ? $"Add a network device to {row.Name}" : $"{key} of {row.Name}", key is null ? "Add" : "Save");
        if (IsQemu)
        {
            var model = pairs.FirstOrDefault(p => NicModels.Contains(p.Key));
            form.Add(BrokerField.Choice("Model", NicModels, model.Key ?? "virtio", "VirtIO is the fastest; e1000 for guests without its driver"));
            form.Add(BrokerField.Text(Mac, model.Value ?? "", "Made up by Proxmox", mono: true));
        }
        else
        {
            var n = key is null ? PveHardware.FreeKey(Next, "net")?[3..] ?? "0" : key[3..];
            form.Add(BrokerField.Text("Name", PveOptions.Get(value, "name") ?? $"eth{n}", help: "Inside the container"));
            form.Add(BrokerField.Text("IPv4", PveOptions.Get(value, "ip") ?? "dhcp", "dhcp, or 192.168.1.20/24", "Blank: none"));
            form.Add(BrokerField.Text("IPv4 gateway", PveOptions.Get(value, "gw") ?? ""));
            form.Add(BrokerField.Text("IPv6", PveOptions.Get(value, "ip6") ?? "", "auto, dhcp, or fd00::20/64", "Blank: none"));
            form.Add(BrokerField.Text("IPv6 gateway", PveOptions.Get(value, "gw6") ?? ""));
        }
        form.Add(BrokerField.Choice(Bridge, bridges.Contains(bridge) ? bridges : [.. bridges, bridge], bridge));
        form.Add(BrokerField.Text(Vlan, PveOptions.Get(value, "tag") ?? "", "None"));
        form.Add(BrokerField.Text(Rate, PveOptions.Get(value, "rate") ?? "", "No limit"));
        form.Add(BrokerField.Check(FirewallBox, value is null || PveOptions.Get(value, "firewall") == "1", "Proxmox's firewall rules apply to it"));
        form.Add(BrokerField.Check(Down, PveOptions.Get(value, "link_down") == "1", "Unplugs the cable"));
        form.Validate = f => Optional(f.Value(Vlan), v => Positive(v, Vlan) ?? (int.Parse(v, CultureInfo.InvariantCulture) > 4094 ? "VLAN tag: 1 to 4094." : null))
            ?? Optional(f.Value(Rate), v => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var r) && r > 0 ? null : "Rate limit: a number of MB/s.")
            ?? (IsQemu ? Optional(f.Value(Mac), v => System.Text.RegularExpressions.Regex.IsMatch(v.Trim(), "^([0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}$") ? null : "MAC address: six pairs such as BC:24:11:AA:BB:CC.")
                : f.Value("Name").Trim().Length == 0 ? "Give it a name (eth0)."
                : !PveIpConfig.IsValid(f.Value("IPv4"), false) || !PveIpConfig.IsValid(f.Value("IPv6"), true) ? "An address is dhcp (IPv6: auto too) or an address with its prefix (192.168.1.20/24)."
                : !PveIpConfig.IsValidGateway(f.Value("IPv4 gateway"), false) || !PveIpConfig.IsValidGateway(f.Value("IPv6 gateway"), true) ? "A gateway is a plain address." : null)
            ?? (key is null && PveHardware.FreeKey(Next, "net") is null ? "Every network slot is in use." : null);
        if (await Ui.ShowDialogAsync(form) != true) return;
        string updated;
        if (IsQemu)
        {
            pairs.RemoveAll(p => NicModels.Contains(p.Key));
            var mac = form.Value(Mac).Trim().ToUpperInvariant();
            pairs.Insert(0, mac.Length > 0 ? new(form.Value("Model"), mac) : new("", form.Value("Model")));
            updated = PveOptions.Join(pairs);
        }
        else
        {
            updated = PveOptions.Set(value, "name", form.Value("Name").Trim());
            foreach (var (k, label) in (ValueTuple<string, string>[])[("ip", "IPv4"), ("gw", "IPv4 gateway"), ("ip6", "IPv6"), ("gw6", "IPv6 gateway")])
                updated = PveOptions.Set(updated, k, form.Value(label).Trim());
        }
        updated = PveOptions.Set(updated, "bridge", form.Value(Bridge));
        updated = PveOptions.Set(updated, "tag", form.Value(Vlan).Trim());
        updated = PveOptions.Set(updated, "rate", form.Value(Rate).Trim());
        updated = PveOptions.Set(updated, "firewall", form.Checked(FirewallBox) ? "1" : null);
        updated = PveOptions.Set(updated, "link_down", form.Checked(Down) ? "1" : null);
        var slot = key ?? PveHardware.FreeKey(Next, "net")!;
        if (updated != value) await SetAsync(key is null ? $"Add {slot} to {row.Name}" : $"{slot} of {row.Name}", slot, updated);
    }

    const string Spice = "SPICE port (a device from the viewer)", ByPort = "Pass the port (whatever is plugged in there)";

    /// <summary>The cluster's resource mappings of a kind (Proxmox 8 on; none on an older server or when they can't be read).</summary>
    async Task<PveMapping[]> MappingsForAsync(string kind)
    {
        if (Session is not { } s || !PveFeatures.Mappings(await Proxmox.VersionAsync(s))) return [];
        try { return await Proxmox.Client(s).MappingsAsync(kind, CancellationToken.None); }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex)) { return []; }
    }

    static string MappingLabel(PveMapping m) => $"Mapping: {m.Id}{(m.Description is { Length: > 0 } d ? $" ({d})" : "")}";

    /// <summary>A device value's first part (the device, or mapping=…) replaced, its options kept.</summary>
    static string WithDevice(string? value, KeyValuePair<string, string> device)
    {
        var pairs = PveOptions.Parse(value);
        pairs.RemoveAll(p => p.Key is "" or "host" or "mapping");
        pairs.Insert(0, device);
        return PveOptions.Join(pairs);
    }

    async Task EditUsbAsync(PveRow row, string? key)
    {
        if (await ReadAsync("USB device", (client, node) => client.UsbDevicesAsync(node, CancellationToken.None)) is not { } devices) return;
        var mappings = await MappingsForAsync("usb");
        var value = key is null ? null : Next.GetValueOrDefault(key);
        var host = PveOptions.Get(value, "host");
        var mapped = PveOptions.Get(value, "mapping");
        var current = value is null ? null
            : mapped is not null ? mappings.FirstOrDefault(m => m.Id == mapped) is { } m ? MappingLabel(m) : $"Mapping: {mapped}"
            : PveOptions.Parse(value).Any(p => p is { Key: "", Value: "spice" }) ? Spice
            : devices.FirstOrDefault(d => d.Id.Equals(host, StringComparison.OrdinalIgnoreCase) || d.PortPath == host)?.Label ?? host;
        string[] choices = [.. mappings.Select(MappingLabel), .. devices.Select(d => d.Label), Spice];
        var form = new BrokerFormViewModel(key is null ? $"Add a USB device to {row.Name}" : $"{key} of {row.Name}", key is null ? "Add" : "Save",
            mappings.Length > 0 ? "A mapping (Datacenter > Resource mappings) lets the VM move to the other nodes that have the device; a device of this node keeps it here."
                : "A device passed through keeps the VM on this node. A resource mapping (Datacenter > Resource mappings, Proxmox 8) lets it move.")
        {
            BrokerField.Choice("Device", current is null || choices.Contains(current) ? choices : [.. choices, current], current ?? choices[0]),
            BrokerField.Check(ByPort, host?.Contains('-', StringComparison.Ordinal) == true, "For a device of this node"),
            BrokerField.Check("USB 3", PveOptions.Get(value, "usb3") == "1"),
        };
        form.Validate = f => key is null && PveHardware.FreeKey(Next, "usb") is null ? "Every USB slot is in use." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var pick = form.Value("Device");
        var mapping = mappings.FirstOrDefault(m => MappingLabel(m) == pick);
        var device = devices.FirstOrDefault(d => d.Label == pick);
        var updated = pick == Spice ? "spice"
            : mapping is not null ? $"mapping={mapping.Id}"
            : device is not null ? $"host={(form.Checked(ByPort) ? device.PortPath : device.Id)}"
            : value ?? "";
        if (form.Checked("USB 3") && pick != Spice) updated = PveOptions.Set(updated, "usb3", "1");
        else updated = PveOptions.Set(updated, "usb3", null);
        var slot = key ?? PveHardware.FreeKey(Next, "usb")!;
        if (updated.Length > 0 && updated != value) await SetAsync(key is null ? $"Add {slot} to {row.Name}" : $"{slot} of {row.Name}", slot, updated);
    }

    async Task EditPciAsync(PveRow row, string? key)
    {
        if (await ReadAsync("PCI device", (client, node) => client.PciDevicesAsync(node, CancellationToken.None)) is not { } devices) return;
        var mappings = await MappingsForAsync("pci");
        var value = key is null ? null : Next.GetValueOrDefault(key);
        var mapped = PveOptions.Get(value, "mapping");
        var id = mapped is null ? PveOptions.Parse(value).FirstOrDefault(p => p.Key is "" or "host").Value : null;
        var current = mapped is not null ? mappings.FirstOrDefault(m => m.Id == mapped) is { } m ? MappingLabel(m) : $"Mapping: {mapped}"
            : id is null ? null : devices.FirstOrDefault(d => d.Id == id || d.Id.StartsWith(id + ".", StringComparison.Ordinal))?.Label ?? id;
        string[] choices = [.. mappings.Select(MappingLabel), .. devices.Select(d => d.Label)];
        if (choices.Length == 0 && current is null)
        {
            _ = Ui.AlertAsync("PCI device", "The node lists no PCI device to pass through (IOMMU off?).");
            return;
        }
        var form = new BrokerFormViewModel(key is null ? $"Add a PCI device to {row.Name}" : $"{key} of {row.Name}", key is null ? "Add" : "Save",
            "Needs IOMMU on in the node's firmware and kernel; the whole IOMMU group goes to the VM. A device of this node keeps the VM here; a mapping (Datacenter > Resource mappings, Proxmox 8) lets it move to the other nodes that have one.")
        {
            BrokerField.Choice("Device", current is null || choices.Contains(current) ? choices : [.. choices, current], current ?? choices[0]),
            BrokerField.Check("All functions", id is not null && !id.Contains('.', StringComparison.Ordinal), "For a device of this node: every function of the card (a GPU's audio too)"),
            BrokerField.Check("PCI-Express", PveOptions.Get(value, "pcie") == "1", "Needs the q35 machine"),
            BrokerField.Check("Primary GPU", PveOptions.Get(value, "x-vga") == "1"),
            BrokerField.Check("ROM-Bar", PveOptions.Get(value, "rombar") != "0"),
        };
        form.Validate = f => f.Checked("PCI-Express") && !(Next.GetValueOrDefault("machine") ?? "").Contains("q35", StringComparison.Ordinal) ? "PCI-Express needs the q35 machine: change Machine first."
            : key is null && PveHardware.FreeKey(Next, "hostpci") is null ? "Every PCI slot is in use." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var mapping = mappings.FirstOrDefault(m => MappingLabel(m) == form.Value("Device"));
        string updated;
        if (mapping is not null) updated = WithDevice(value, new("mapping", mapping.Id));
        else
        {
            var pick = devices.FirstOrDefault(d => d.Label == form.Value("Device"))?.Id ?? id ?? "";
            if (form.Checked("All functions") && pick.LastIndexOf('.') is var dot and > 0) pick = pick[..dot];
            updated = WithDevice(value, new("", pick));
        }
        updated = PveOptions.Set(updated, "pcie", form.Checked("PCI-Express") ? "1" : null);
        updated = PveOptions.Set(updated, "x-vga", form.Checked("Primary GPU") ? "1" : null);
        updated = PveOptions.Set(updated, "rombar", form.Checked("ROM-Bar") ? null : "0");
        var slot = key ?? PveHardware.FreeKey(Next, "hostpci")!;
        if (updated != value) await SetAsync(key is null ? $"Add {slot} to {row.Name}" : $"{slot} of {row.Name}", slot, updated);
    }

    async Task AttachUnusedAsync(PveRow row, string key, string volume)
    {
        var form = new BrokerFormViewModel($"Attach {volume}", "Attach", $"Puts the unused disk back on {row.Name}.");
        if (IsQemu) form.Add(BrokerField.Choice(Bus, PveHardware.Buses, "scsi"));
        else form.Add(BrokerField.Text(MountPath, "/data"));
        form.Validate = f => IsQemu ? PveHardware.FreeKey(Next, f.Value(Bus)) is null ? $"Every {f.Value(Bus)} slot is in use." : null
            : f.Value(MountPath).Trim().StartsWith('/') ? null : "The path in the container starts with /.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var slot = PveHardware.FreeKey(Next, IsQemu ? form.Value(Bus) : "mp");
        if (slot is null) return;
        await SetAsync($"Attach {volume} as {slot}", slot, IsQemu ? volume : $"{volume},mp={form.Value(MountPath).Trim()}");
    }

    static readonly (string Key, string Label, string Help)[] Features =
    [
        ("nesting", "Nesting", "Containers or Docker inside (with unprivileged containers, systemd needs it too)"),
        ("keyctl", "keyctl", "For Docker in an unprivileged container"),
        ("fuse", "FUSE", "FUSE file systems inside"),
    ];

    async Task EditFeaturesAsync(PveRow row, string value)
    {
        var form = new BrokerFormViewModel($"Features of {row.Name}", "Save", "They apply at the container's next start.");
        foreach (var (k, label, help) in Features) form.Add(BrokerField.Check(label, PveOptions.Get(value, k) == "1", help));
        if (await Ui.ShowDialogAsync(form) != true) return;
        var updated = value is "none" ? "" : value;
        foreach (var (k, label, _) in Features) updated = PveOptions.Set(updated, k, form.Checked(label) ? "1" : null);
        if (updated == (value is "none" ? "" : value)) return;
        if (updated.Length == 0) await SetConfigAsync($"Features of {row.Name}", null, ["features"]);
        else await SetAsync($"Features of {row.Name}", "features", updated);
    }

    // ---- Remove, move ----

    [RelayCommand]
    async Task RemoveHardware(PveHardwareItem? item)
    {
        if (Row is not { } row || (item ?? SelectedHardware) is not { CanRemove: true } h) return;
        var (title, text, button) = h.Kind switch
        {
            PveHardwareKind.Disk or PveHardwareKind.MountPoint when !h.Value.StartsWith('/') =>
                ("Detach disk", $"Detach {h.Key} from {row.Name}? It stays as an unused disk (remove that to delete its data).", "Detach"),
            PveHardwareKind.Unused => ("Delete disk", $"Delete {h.Value}? Its data is gone for good.", "Delete"),
            _ => ("Remove", $"Remove {h.Label} from {row.Name}?", "Remove"),
        };
        if (!await Ui.ConfirmAsync(title, text, button, danger: true)) return;
        await SetConfigAsync($"{button} {h.Key} of {row.Name}", null, [h.Key]);
    }

    [RelayCommand]
    async Task MoveDisk(PveHardwareItem? item)
    {
        if (Row is not { } row || (item ?? SelectedHardware) is not { CanMove: true } h) return;
        var from = PveOptions.Parse(h.Value).FirstOrDefault().Value?.Split(':')[0];
        if (await StoragesAsync("Move disk", IsQemu ? "images" : "rootdir") is not { } storages) return;
        var targets = storages.Where(x => x != from).ToArray();
        if (targets.Length == 0)
        {
            _ = Ui.AlertAsync("Move disk", "The node has no other storage for disks.");
            return;
        }
        var form = new BrokerFormViewModel($"Move {h.Key} of {row.Name}", "Move", $"From {from}. A running VM's disk moves live; a container must be stopped.")
        {
            BrokerField.Choice(Storage, targets),
            BrokerField.Check("Delete the source", true, "Else the old copy stays as an unused disk"),
        };
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (storage, delete) = (form.Value(Storage), form.Checked("Delete the source"));
        ConfigChanged();
        await RunAsync(row, "Moving the disk…", $"Move {h.Key} of {row.Name} to {storage}", (client, ct) => client.MoveDiskAsync(row.Guest, h.Key, storage, delete, ct)!);
    }
}
