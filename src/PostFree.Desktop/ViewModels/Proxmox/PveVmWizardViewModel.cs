using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>A step of the New VM builder in its side list.</summary>
public sealed partial class PveWizardStep(int index, string title, string icon) : ObservableObject
{
    public int Index { get; } = index;
    public string Title { get; } = title;
    public string Icon { get; } = icon;
    [ObservableProperty] public partial bool IsCurrent { get; set; }
    [ObservableProperty] public partial bool IsDone { get; set; }
}

/// <summary>A storage to pick, with its free space ("local-lvm · 412 GiB free").</summary>
public sealed record PveStorageChoice(string Name, string? Type, long? Free, long? Total)
{
    public string Label => Free is { } f ? $"{Name} · {RabbitTables.Size(f)} free" : Name;
    public double Percent => Total is > 0 && Free is { } f ? 100d * (Total.Value - f) / Total.Value : 0;
    public override string ToString() => Label;
}

/// <summary>An ISO image to pick: its file name, storage and size.</summary>
public sealed record PveIsoChoice(string VolId, string Storage, long? Size)
{
    public string Name => VolId[(VolId.IndexOf('/') + 1)..];
    public string Detail => $"{Storage}{(Size is { } s ? $" · {RabbitTables.Size(s)}" : "")}";
}

/// <summary>A bridge (or SDN VNet) to plug the network card into, with its address or comment.</summary>
public sealed record PveBridgeChoice(string Name, string? Detail)
{
    public override string ToString() => Detail is { Length: > 0 } d ? $"{Name} · {d}" : Name;
}

/// <summary>An OS type to pick: Proxmox's value and its label.</summary>
public sealed record PveOsChoice(string Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A memory size button of the builder.</summary>
public sealed record PveMemoryPreset(int MiB, string Label);

/// <summary>A disk row of the builder.</summary>
public sealed partial class PveVmDiskRow(PveStorageChoice? storage) : ObservableObject
{
    [ObservableProperty] public partial string Bus { get; set; } = "scsi";
    [ObservableProperty] public partial PveStorageChoice? Storage { get; set; } = storage;
    [ObservableProperty] public partial string Size { get; set; } = "32";
    [ObservableProperty] public partial string Format { get; set; } = "Default";
    [ObservableProperty] public partial string Cache { get; set; } = "Default (no cache)";
    [ObservableProperty] public partial bool Discard { get; set; } = true;
    [ObservableProperty] public partial bool Ssd { get; set; }
    [ObservableProperty] public partial bool IoThread { get; set; } = true;
    [ObservableProperty] public partial bool Backup { get; set; } = true;

    /// <summary>An IO thread is for scsi (with VirtIO SCSI single) and virtio disks; SSD emulation isn't for virtio.</summary>
    public bool IoThreadApplies => Bus is "scsi" or "virtio";
    public bool SsdApplies => Bus != "virtio";

    partial void OnBusChanged(string value)
    {
        OnPropertyChanged(nameof(IoThreadApplies));
        OnPropertyChanged(nameof(SsdApplies));
    }
}

/// <summary>
/// The New VM builder, step by step: General (node, id, name, pool, tags, start at boot), OS (an ISO picked from the node's
/// storages with a search, uploaded or downloaded from a URL on the spot, a drivers ISO for Windows, the OS type guessed from the
/// ISO), System (BIOS, machine, controller, EFI disk, TPM, agent; Windows sets the right ones), Disks (any number: bus, storage
/// by free space, size, format, cache, options), CPU, Memory (ballooning), Network (a bridge picked from the node's, model, VLAN,
/// MAC, firewall) and Confirm (the config Proxmox gets, start after creating). Each step checks itself before the next; changing
/// the node reads its storages, ISOs and bridges again. The dialog closes with true on Create; <see cref="Spec"/> is the VM.
/// </summary>
public sealed partial class PveVmWizardViewModel : ObservableObject
{
    public const int GeneralStep = 0, OsStep = 1, SystemStep = 2, DisksStep = 3, CpuStep = 4, MemoryStep = 5, NetworkStep = 6, ConfirmStep = 7;
    const string NoPool = "(none)";

    readonly ProxmoxViewModel _proxmox;
    readonly PveSession _session;
    bool _osTouched, _systemTouched, _applying;

    public PveVmWizardViewModel(ProxmoxViewModel proxmox, PveSession session, string node, int nextId)
    {
        (_proxmox, _session) = (proxmox, session);
        Nodes = [.. session.Resources.Where(r => r.Type == "node" && r.Status == "online" && r.Node is not null).Select(r => r.Node!).Order(StringComparer.Ordinal)];
        if (!Nodes.Contains(node)) Nodes = [node, .. Nodes];
        Steps = [new(0, "General", "Info"), new(1, "OS", "Document"), new(2, "System", "Board"), new(3, "Disks", "HardDrive"), new(4, "CPU", "DeveloperBoard"),
            new(5, "Memory", "Ram"), new(6, "Network", "Router"), new(7, "Confirm", "Checkmark")];
        Steps[0].IsCurrent = true;
        VmId = nextId.ToString(CultureInfo.InvariantCulture);
        Node = node;
        Ready = LoadAsync(node);
    }

    public string Title => $"New virtual machine on {_session.Connection.Name}";
    public IReadOnlyList<PveWizardStep> Steps { get; }
    public IReadOnlyList<string> Nodes { get; }
    /// <summary>Done when the first node's choices are read (tests wait on it).</summary>
    public Task Ready { get; private set; }

    public IReadOnlyList<PveOsChoice> OsTypes { get; } =
    [
        new("l26", "Linux (kernel 2.6 to 6.x)"), new("win11", "Windows 11 / Server 2022, 2025"), new("win10", "Windows 10 / Server 2016, 2019"),
        new("win8", "Windows 8 / Server 2012"), new("win7", "Windows 7 / Server 2008 R2"), new("solaris", "Solaris"), new("other", "Other (BSD, appliances)"),
    ];
    public IReadOnlyList<string> Biosen { get; } = ["SeaBIOS", "OVMF (UEFI)"];
    public IReadOnlyList<string> Machines { get; } = ["Default (i440fx)", "q35"];
    public IReadOnlyList<string> Controllers { get; } = ["virtio-scsi-single", "virtio-scsi-pci", "lsi", "megasas", "pvscsi"];
    public IReadOnlyList<string> Buses { get; } = ["scsi", "virtio", "sata", "ide"];
    public IReadOnlyList<string> Formats { get; } = ["Default", "raw", "qcow2", "vmdk"];
    public IReadOnlyList<string> Caches { get; } = ["Default (no cache)", "writeback", "writethrough", "directsync", "unsafe", "none"];
    public IReadOnlyList<string> CpuTypes { get; } = ["x86-64-v2-AES", "x86-64-v3", "x86-64-v4", "host", "kvm64", "qemu64", "max"];
    public IReadOnlyList<string> NicModels { get; } = ["virtio", "e1000", "e1000e", "rtl8139", "vmxnet3"];

    [ObservableProperty] public partial int Step { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial string? Progress { get; private set; }

    // General
    [ObservableProperty] public partial string Node { get; set; }
    [ObservableProperty] public partial string VmId { get; set; }
    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<string> Pools { get; private set; } = [NoPool];
    [ObservableProperty] public partial string Pool { get; set; } = NoPool;
    [ObservableProperty] public partial string Tags { get; set; } = "";
    [ObservableProperty] public partial bool OnBoot { get; set; }

    // OS
    [ObservableProperty] public partial bool UseIso { get; set; } = true;
    [ObservableProperty] public partial string IsoFilter { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<PveIsoChoice> AllIsos { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<PveIsoChoice> Isos { get; private set; } = [];
    [ObservableProperty] public partial PveIsoChoice? Iso { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveStorageChoice> IsoStorages { get; private set; } = [];
    [ObservableProperty] public partial PveOsChoice? OsType { get; set; }
    [ObservableProperty] public partial PveIsoChoice? DriversIso { get; set; }

    // System
    [ObservableProperty] public partial string Bios { get; set; } = "SeaBIOS";
    [ObservableProperty] public partial string Machine { get; set; } = "Default (i440fx)";
    [ObservableProperty] public partial string Controller { get; set; } = "virtio-scsi-single";
    [ObservableProperty] public partial bool AddEfiDisk { get; set; } = true;
    [ObservableProperty] public partial bool PreEnrolledKeys { get; set; } = true;
    [ObservableProperty] public partial bool AddTpm { get; set; }
    [ObservableProperty] public partial PveStorageChoice? StateStorage { get; set; }
    [ObservableProperty] public partial bool Agent { get; set; } = true;

    // Disks
    [ObservableProperty] public partial IReadOnlyList<PveStorageChoice> DiskStorages { get; private set; } = [];
    public ObservableCollection<PveVmDiskRow> Disks { get; } = [];

    // CPU and memory
    [ObservableProperty] public partial string Sockets { get; set; } = "1";
    [ObservableProperty] public partial string Cores { get; set; } = "2";
    [ObservableProperty] public partial string CpuType { get; set; } = "x86-64-v2-AES";
    [ObservableProperty] public partial bool Numa { get; set; }
    [ObservableProperty] public partial string Memory { get; set; } = "2048";
    [ObservableProperty] public partial bool Ballooning { get; set; } = true;
    [ObservableProperty] public partial string MinMemory { get; set; } = "";

    // Network
    [ObservableProperty] public partial bool UseNetwork { get; set; } = true;
    [ObservableProperty] public partial IReadOnlyList<PveBridgeChoice> Bridges { get; private set; } = [];
    [ObservableProperty] public partial PveBridgeChoice? Bridge { get; set; }
    [ObservableProperty] public partial string NicModel { get; set; } = "virtio";
    [ObservableProperty] public partial string Vlan { get; set; } = "";
    [ObservableProperty] public partial string Mac { get; set; } = "";
    [ObservableProperty] public partial bool Firewall { get; set; } = true;

    // Confirm
    [ObservableProperty] public partial bool Start { get; set; }
    [ObservableProperty] public partial IReadOnlyList<NetworkField> Summary { get; private set; } = [];

    public bool IsFirst => Step == 0;
    public bool IsLast => Step == ConfirmStep;
    public bool IsUefi => Bios.StartsWith("OVMF", StringComparison.Ordinal);
    public bool IsWindows => OsType?.Value.StartsWith("win", StringComparison.Ordinal) == true;
    public string CpuSummary => int.TryParse(Sockets, out var s) && int.TryParse(Cores, out var c) && s > 0 && c > 0 ? $"{s * c} vCPU{(s * c == 1 ? "" : "s")}" : "";
    public string MemorySummary => int.TryParse(Memory, out var m) && m > 0 ? $"{m / 1024d:0.##} GiB" : "";
    public IReadOnlyList<PveMemoryPreset> MemoryPresets { get; } = [.. ((int[])[1024, 2048, 4096, 8192, 16384, 32768]).Select(m => new PveMemoryPreset(m, $"{m / 1024} GiB"))];

    partial void OnStepChanged(int value)
    {
        foreach (var s in Steps) (s.IsCurrent, s.IsDone) = (s.Index == value, s.IsDone || s.Index < value);
        OnPropertyChanged(nameof(IsFirst));
        OnPropertyChanged(nameof(IsLast));
        if (value == ConfirmStep) Summary = BuildSummary();
    }

    partial void OnNodeChanged(string value)
    {
        if (Ready is not null) Ready = LoadAsync(value);
    }

    partial void OnIsoFilterChanged(string value) => FilterIsos();
    partial void OnAllIsosChanged(IReadOnlyList<PveIsoChoice> value) => FilterIsos();
    partial void OnSocketsChanged(string value) => OnPropertyChanged(nameof(CpuSummary));
    partial void OnCoresChanged(string value) => OnPropertyChanged(nameof(CpuSummary));
    partial void OnMemoryChanged(string value) => OnPropertyChanged(nameof(MemorySummary));

    partial void OnIsoChanged(PveIsoChoice? value)
    {
        if (value is not null) UseIso = true;
        if (!_osTouched && PveVmSpec.GuessOs(value?.Name) is { } guess) SetOs(guess);
    }

    partial void OnOsTypeChanged(PveOsChoice? value)
    {
        if (!_applying) _osTouched = true;
        OnPropertyChanged(nameof(IsWindows));
        ApplyOsDefaults();
    }

    partial void OnBiosChanged(string value)
    {
        if (!_applying) _systemTouched = true;
        OnPropertyChanged(nameof(IsUefi));
    }

    partial void OnMachineChanged(string value)
    {
        if (!_applying) _systemTouched = true;
    }

    partial void OnAddTpmChanged(bool value)
    {
        if (!_applying) _systemTouched = true;
    }

    void SetOs(string value)
    {
        _applying = true;
        OsType = OsTypes.FirstOrDefault(o => o.Value == value) ?? OsType;
        _applying = false;
    }

    /// <summary>Windows: UEFI, q35, a TPM, the VirtIO drivers ISO when one is there; other systems: SeaBIOS, i440fx. Not after the user changed System.</summary>
    void ApplyOsDefaults()
    {
        if (_systemTouched) return;
        _applying = true;
        var win = IsWindows;
        (Bios, Machine, AddTpm, AddEfiDisk) = win ? ("OVMF (UEFI)", "q35", OsType!.Value is "win11" or "win10", true) : ("SeaBIOS", "Default (i440fx)", false, true);
        if (win && DriversIso is null) DriversIso = AllIsos.FirstOrDefault(i => i.Name.Contains("virtio", StringComparison.OrdinalIgnoreCase));
        _applying = false;
    }

    void FilterIsos()
    {
        var q = IsoFilter.Trim();
        Isos = q.Length == 0 ? AllIsos : [.. AllIsos.Where(i => i.Name.Contains(q, StringComparison.OrdinalIgnoreCase))];
    }

    /// <summary>The node's storages (with free space), ISOs, bridges, and the cluster's pools.</summary>
    async Task LoadAsync(string node)
    {
        IsLoading = true;
        Error = null;
        try
        {
            var client = _proxmox.Client(_session);
            var storages = await client.StoragesAsync(node, CancellationToken.None);
            var active = storages.Where(x => x.Active != 0).ToList();
            var images = active.Where(x => x.Holds("images")).Select(x => new PveStorageChoice(x.Storage, x.Type, x.Avail, x.Total)).ToList();
            var isoStores = active.Where(x => x.Holds("iso")).ToList();
            var lists = await Task.WhenAll(isoStores.Select(x => client.ContentAsync(node, x.Storage, "iso", CancellationToken.None)));
            var bridges = await client.NetworkAsync(node, CancellationToken.None, "any_bridge");
            IReadOnlyList<PvePool> pools;
            try { pools = await client.PoolsAsync(CancellationToken.None); }
            catch (PveApiException) { pools = []; }

            var keepIso = Iso?.VolId;
            var keepDrivers = DriversIso?.VolId;
            DiskStorages = images;
            IsoStorages = [.. isoStores.Select(x => new PveStorageChoice(x.Storage, x.Type, x.Avail, x.Total))];
            AllIsos = [.. isoStores.Zip(lists).SelectMany(p => p.Second.Select(v => new PveIsoChoice(v.VolId, p.First.Storage, v.Size))).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)];
            Iso = AllIsos.FirstOrDefault(i => i.VolId == keepIso);
            DriversIso = AllIsos.FirstOrDefault(i => i.VolId == keepDrivers);
            Bridges = [.. bridges.OrderBy(b => b.Iface, StringComparer.Ordinal).Select(b => new PveBridgeChoice(b.Iface, b.Cidr ?? b.Comments?.Trim()))];
            Bridge = Bridges.FirstOrDefault(b => b.Name == Bridge?.Name) ?? Bridges.FirstOrDefault();
            Pools = [NoPool, .. pools.Select(p => p.PoolId)];
            // The roomiest storage for disks and the EFI disk and TPM; rows keep a storage that this node also has.
            var roomiest = images.OrderByDescending(x => x.Free ?? 0).FirstOrDefault();
            StateStorage = images.FirstOrDefault(x => x.Name == StateStorage?.Name) ?? roomiest;
            if (Disks.Count == 0) Disks.Add(new PveVmDiskRow(roomiest));
            else foreach (var d in Disks) d.Storage = images.FirstOrDefault(x => x.Name == d.Storage?.Name) ?? roomiest;
            if (OsType is null) SetOs("l26");
            _osTouched = false;
        }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex)) { Error = $"{node}: {ex.Message}"; }
        finally { IsLoading = false; }
    }

    // ---- Disks ----

    [RelayCommand]
    void AddDisk() => Disks.Add(new PveVmDiskRow(Disks.LastOrDefault()?.Storage ?? DiskStorages.FirstOrDefault()) { Size = "32", Bus = Disks.LastOrDefault()?.Bus ?? "scsi" });

    [RelayCommand]
    void RemoveDisk(PveVmDiskRow? row)
    {
        if (row is not null) Disks.Remove(row);
    }

    [RelayCommand]
    void SetMemory(int mib) => Memory = mib.ToString(CultureInfo.InvariantCulture);

    // ---- ISOs from here ----

    /// <summary>Uploads an ISO from this computer to an ISO storage of the node, then picks it.</summary>
    [RelayCommand]
    async Task UploadIso()
    {
        if (IsoStorages.Count == 0)
        {
            _ = Ui.AlertAsync("Upload ISO", $"No storage of {Node} holds ISO images: add the ISO content to one (Datacenter > Storage).");
            return;
        }
        if (await Ui.PickOpenFileAsync("Upload an ISO image", "ISO images|*.iso;*.img|All files|*.*") is not { } file) return;
        var storage = IsoStorages.Count == 1 ? IsoStorages[0].Name : await PickStorageAsync("Upload ISO");
        if (storage is null) return;
        var total = new FileInfo(file).Length;
        var progress = new Progress<long>(sent => Progress = $"Uploading {Path.GetFileName(file)}: {(total > 0 ? 100 * sent / total : 0)}%");
        await IsoTaskAsync($"Upload {Path.GetFileName(file)}", (c, ct) => c.UploadAsync(Node, storage, "iso", file, progress, ct)!, $"{storage}:iso/{Path.GetFileName(file)}");
    }

    /// <summary>Has the node download an ISO from a URL, then picks it.</summary>
    [RelayCommand]
    async Task DownloadIso()
    {
        if (IsoStorages.Count == 0)
        {
            _ = Ui.AlertAsync("Download ISO", $"No storage of {Node} holds ISO images.");
            return;
        }
        var form = new BrokerFormViewModel("Download an ISO image", "Download", $"{Node} downloads it itself: nothing goes through this computer.")
        {
            BrokerField.Text("URL", "", "https://cdimage.debian.org/…/debian-12-amd64-netinst.iso"),
            BrokerField.Choice("Storage", [.. IsoStorages.Select(x => x.Name)]),
            BrokerField.Text("SHA-256", "", help: "Optional: Proxmox checks the file with it", mono: true),
        };
        form.Validate = f => Uri.TryCreate(f.Value("URL").Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? null : "An http(s) URL.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var url = form.Value("URL").Trim();
        var name = Uri.UnescapeDataString(new Uri(url).Segments[^1]);
        if (!name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".img", StringComparison.OrdinalIgnoreCase)) name += ".iso";
        var (storage, sum) = (form.Value("Storage"), form.Value("SHA-256").Trim());
        Progress = $"{Node} is downloading {name}…";
        await IsoTaskAsync($"Download {name}", (c, ct) => c.DownloadUrlAsync(Node, storage, url, "iso", name, ct, sum.Length > 0 ? sum : null, sum.Length > 0 ? "sha256" : null)!, $"{storage}:iso/{name}");
    }

    async Task<string?> PickStorageAsync(string what)
    {
        var form = new BrokerFormViewModel(what, "Next") { BrokerField.Choice("Storage", [.. IsoStorages.Select(x => x.Label)]) };
        return await Ui.ShowDialogAsync(form) == true ? IsoStorages.First(x => x.Label == form.Value("Storage")).Name : null;
    }

    async Task IsoTaskAsync(string what, Func<PveClient, CancellationToken, Task<string?>> start, string volId)
    {
        if (await _proxmox.RunTaskAsync(_session, null, "", what, start)) await LoadAsync(Node);
        Progress = null;
        Iso = AllIsos.FirstOrDefault(i => i.VolId == volId) ?? Iso;
    }

    // ---- Steps ----

    [RelayCommand]
    void Next()
    {
        if (Check(Step) is { } error)
        {
            Error = error;
            return;
        }
        Error = null;
        if (Step < ConfirmStep) Step++;
    }

    [RelayCommand]
    void Back()
    {
        Error = null;
        if (Step > 0) Step--;
    }

    /// <summary>A step from the side list: back to any, forward once those before it check out.</summary>
    [RelayCommand]
    void GoTo(PveWizardStep? step)
    {
        if (step is null || step.Index == Step) return;
        for (var i = 0; i < step.Index; i++)
            if (Check(i) is { } error)
            {
                (Step, Error) = (i, error);
                return;
            }
        (Step, Error) = (step.Index, null);
    }

    /// <summary>Create: every step checks out; true closes the dialog.</summary>
    public bool TryFinish()
    {
        for (var i = 0; i < ConfirmStep; i++)
            if (Check(i) is { } error)
            {
                (Step, Error) = (i, error);
                return false;
            }
        return true;
    }

    static bool Int(string text, int min, out int value) => int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min;

    /// <summary>What is wrong on a step, or null.</summary>
    public string? Check(int step) => step switch
    {
        GeneralStep => !Int(VmId, 100, out _) ? "VM id: a number from 100."
            : _session.Find(int.Parse(VmId.Trim(), CultureInfo.InvariantCulture)) is { } taken ? $"{VmId} is {taken.Name}'s id: pick another."
            : Name.Trim().Length == 0 ? "Give it a name."
            : !System.Text.RegularExpressions.Regex.IsMatch(Name.Trim(), "^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$") ? "Name: letters, digits, - and . (a DNS name)." : null,
        OsStep => UseIso && Iso is null ? "Pick an ISO image, or choose No media." : OsType is null ? "Pick the OS type." : null,
        SystemStep => (IsUefi && AddEfiDisk || AddTpm) && StateStorage is null ? "Pick a storage for the EFI disk and TPM." : null,
        DisksStep => Disks.Select((d, i) => d.Storage is null ? $"Disk {i + 1}: pick a storage." : !Int(d.Size, 1, out _) ? $"Disk {i + 1}: a size in GiB from 1." : null)
            .FirstOrDefault(e => e is not null),
        CpuStep => !Int(Sockets, 1, out _) ? "Sockets: a number from 1." : !Int(Cores, 1, out _) ? "Cores: a number from 1." : null,
        MemoryStep => !Int(Memory, 16, out var mem) ? "Memory: MiB, from 16."
            : Ballooning && MinMemory.Trim().Length > 0 && !(Int(MinMemory, 16, out var min) && min <= mem) ? "Minimum memory: MiB, at most the memory." : null,
        NetworkStep => !UseNetwork ? null : Bridge is null ? "Pick a bridge, or choose No network."
            : Vlan.Trim().Length > 0 && !(Int(Vlan, 1, out var tag) && tag <= 4094) ? "VLAN tag: 1 to 4094."
            : Mac.Trim().Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(Mac.Trim(), "^([0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}$") ? "MAC address: six pairs such as BC:24:11:AA:BB:CC." : null,
        _ => null,
    };

    /// <summary>The VM as built (once <see cref="TryFinish"/> is true).</summary>
    public PveVmSpec Spec()
    {
        static int I(string s) => int.Parse(s.Trim(), CultureInfo.InvariantCulture);
        var uefi = IsUefi;
        return new PveVmSpec(Node, I(VmId), Name.Trim())
        {
            Pool = Pool == NoPool ? null : Pool, Tags = string.Join(';', Tags.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries)) is { Length: > 0 } t ? t : null, OnBoot = OnBoot,
            OsType = OsType?.Value ?? "l26", Iso = UseIso ? Iso?.VolId : null, DriversIso = IsWindows ? DriversIso?.VolId : null,
            Bios = uefi ? "ovmf" : "seabios", Machine = Machine == Machines[0] ? null : Machine, ScsiController = Controller,
            EfiStorage = uefi && AddEfiDisk ? StateStorage?.Name : null, PreEnrolledKeys = PreEnrolledKeys, TpmStorage = AddTpm ? StateStorage?.Name : null, Agent = Agent,
            Disks = [.. Disks.Select(d => new PveVmDisk(d.Bus, d.Storage!.Name, I(d.Size))
            {
                Format = d.Format == Formats[0] ? null : d.Format, Cache = d.Cache == Caches[0] ? null : d.Cache, Discard = d.Discard, Ssd = d.Ssd, IoThread = d.IoThread, Backup = d.Backup,
            })],
            Sockets = I(Sockets), Cores = I(Cores), CpuType = CpuType, Numa = Numa,
            MemoryMiB = I(Memory), Ballooning = Ballooning, MinMemoryMiB = Ballooning && MinMemory.Trim().Length > 0 ? I(MinMemory) : null,
            Bridge = UseNetwork ? Bridge?.Name : null, NetModel = NicModel, Vlan = Vlan.Trim().Length > 0 ? I(Vlan) : null, Firewall = Firewall,
            Mac = Mac.Trim().Length > 0 ? Mac.Trim().ToUpperInvariant() : null, Start = Start,
        };
    }

    /// <summary>The Confirm step: what Proxmox will get, readably.</summary>
    IReadOnlyList<NetworkField> BuildSummary()
    {
        for (var i = 0; i < ConfirmStep; i++)
            if (Check(i) is not null) return [new("Not ready", Check(i)!)];
        var s = Spec();
        List<NetworkField> facts =
        [
            new("VM", $"{s.Name} ({s.VmId}) on {s.Node}{(s.Pool is { } p ? $", pool {p}" : "")}{(s.OnBoot ? ", starts at boot" : "")}"),
            new("OS", $"{OsType?.Label}{(s.Iso is { } iso ? $", installs from {iso}" : ", no media")}{(s.DriversIso is { } dr ? $", drivers {dr}" : "")}"),
            new("System", $"{(s.Bios == "ovmf" ? "UEFI" : "SeaBIOS")}, {s.Machine ?? "i440fx"}, {s.ScsiController}{(s.EfiStorage is not null ? ", EFI disk" : "")}{(s.TpmStorage is not null ? ", TPM 2.0" : "")}{(s.Agent ? ", guest agent" : "")}"),
            new("Disks", string.Join("\n", s.DiskKeys().Select(d => $"{d.Key}: {d.Disk.SizeGiB} GiB on {d.Disk.Storage}"))),
            new("CPU", $"{s.Sockets * s.Cores} vCPUs ({s.Sockets} × {s.Cores}), {s.CpuType}"),
            new("Memory", $"{s.MemoryMiB} MiB{(s.Ballooning ? s.MinMemoryMiB is { } min ? $", ballooning down to {min} MiB" : ", ballooning" : "")}"),
            new("Network", s.Bridge is { } b ? $"{s.NetModel} on {b}{(s.Vlan is { } v ? $", VLAN {v}" : "")}{(s.Firewall ? ", firewall" : "")}" : "none"),
            new("Config", string.Join("\n", s.Form().Where(kv => kv.Key is not ("vmid" or "name" or "start")).Select(kv => $"{kv.Key}: {kv.Value}"))),
        ];
        return facts;
    }
}
