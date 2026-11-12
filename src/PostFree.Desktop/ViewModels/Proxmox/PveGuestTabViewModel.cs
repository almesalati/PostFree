using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>A snapshot in the list, indented under its parent; "current" is the running state (not a snapshot).</summary>
public sealed record PveSnapshotRow(PveSnapshot Snapshot, int Depth)
{
    public string Name => Snapshot.IsCurrent ? "Now (running state)" : Snapshot.Name;
    public double Indent => Depth * 14;
    public string When => Snapshot.SnapTime is { } t ? DateTimeOffset.FromUnixTimeSeconds(t).ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "";
    public string? Description => Snapshot.Description?.Trim();
    public bool IsCurrent => Snapshot.IsCurrent;
    public bool WithRam => Snapshot.WithRam;
}

/// <summary>A backup of the guest on one of the node's backup storages.</summary>
public sealed record PveBackupRow(PveVolume Volume, string Storage)
{
    public string Name => Volume.FileName;
    public string When => Volume.CTime is { } t ? DateTimeOffset.FromUnixTimeSeconds(t).ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "";
    public string Size => Volume.Size is { } b ? RabbitTables.Size(b) : "";
    public string? Notes => Volume.Notes;
    public bool IsProtected => Volume.Protected == 1;
}

/// <summary>
/// A guest's details tab: Summary (status, addresses, usage, settings to edit, disk resize), Hardware (devices and settings, with
/// what waits for the next start), Metrics (rrddata charts, hour / day / week), Snapshots (as a tree: take, roll back, delete,
/// describe), Backups (across the node's backup storages: back up now, restore, delete), Cloud-Init (VMs: user, keys, addresses,
/// drive, regenerate, preview), Agent (VMs: the guest agent's facts and tools), Firewall and Tasks (with a running task's log as it grows).
/// Only the section on screen is read, while the tab shows.
/// </summary>
public sealed partial class PveGuestTabViewModel : PveTabBase
{
    public const int SummaryTab = 0, HardwareTab = 1, MetricsTab = 2, SnapshotsTab = 3, BackupsTab = 4, CloudInitTab = 5, AgentTab = 6, FirewallTab = 7, GuestTasksTab = 8;
    bool _configStale = true, _hardwareStale = true, _agentStale = true, _snapshotsStale = true, _backupsStale = true;

    /// <summary>The config changed (or will): the sections that show it read it again.</summary>
    void ConfigChanged() => _configStale = _hardwareStale = _agentStale = true;

    public PveGuestTabViewModel(WorkspaceViewModel owner, Guid connectionId, int vmId) : base(owner, connectionId)
    {
        VmId = vmId;
        Title = Row?.Name is { } name ? $"{name} ({vmId})" : $"Guest {vmId}";
        Facts = BuildFacts();
    }

    public int VmId { get; }

    /// <summary>The guest's live row in the pane (null while the connection hasn't been read, or once the guest is gone).</summary>
    public PveRow? Row => Session?.GuestRows.GetValueOrDefault(VmId);

    protected override int TasksTab => GuestTasksTab;
    protected override int ChartsTab => MetricsTab;

    [ObservableProperty] public partial PveGuestConfig? Config { get; private set; }

    /// <summary>The guest's firewall (made when the section first shows, again after a migration).</summary>
    [ObservableProperty] public partial PveFirewallViewModel? Firewall { get; private set; }
    [ObservableProperty] public partial string? Addresses { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<NetworkField> Facts { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<PveSnapshotRow> Snapshots { get; private set; } = [];
    [ObservableProperty] public partial PveSnapshotRow? SelectedSnapshot { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveBackupRow> Backups { get; private set; } = [];
    [ObservableProperty] public partial PveBackupRow? SelectedBackup { get; set; }
    [ObservableProperty] public partial PveCloudInitSettings? CloudInit { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<NetworkField> CloudInitFacts { get; private set; } = [];

    /// <summary>VMs and VM templates have cloud-init; containers don't.</summary>
    public bool IsQemu => Row?.Resource?.Type == "qemu";
    public bool HasCloudInitDrive => CloudInit?.Drive is not null;

    partial void OnCloudInitChanged(PveCloudInitSettings? value) => OnPropertyChanged(nameof(HasCloudInitDrive));

    protected override bool Mine(PveTask task) => task.Id == VmId.ToString(CultureInfo.InvariantCulture);

    protected override void OnSessionPolled(PveSession s)
    {
        if (Row is { } row) Title = $"{row.Name} ({VmId})";
        OnPropertyChanged(nameof(Row));
        OnPropertyChanged(nameof(IsQemu));
        OnPropertyChanged(nameof(IsVm));
        Facts = BuildFacts();
    }

    protected override async Task RefreshCoreAsync(PveClient client, PveSession s, bool all, bool charts)
    {
        if (Row is not { Resource: { } r }) return;
        var guest = r.Guest;
        if ((SubTab is SummaryTab or CloudInitTab or HardwareTab or AgentTab) && (all || _configStale))
        {
            _configStale = false;
            Config = await client.ConfigAsync(guest, CancellationToken.None);
            var nics = r.Status == "running" ? await client.InterfacesAsync(guest, CancellationToken.None) : [];
            Addresses = string.Join(", ", nics.SelectMany(n => n.Addresses).Where(a => !System.Net.IPAddress.IsLoopback(a) && !a.IsIPv6LinkLocal).Select(a => a.ToString()));
            Facts = BuildFacts();
            CloudInit = guest.Kind == PveGuestKind.Qemu ? PveCloudInitSettings.From(Config.All) : null;
            CloudInitFacts = BuildCloudInitFacts();
        }
        if (SubTab == HardwareTab && (all || _hardwareStale))
        {
            _hardwareStale = false;
            await RefreshHardwareAsync(client, guest);
        }
        if (SubTab == AgentTab && (all || _agentStale) && guest.Kind == PveGuestKind.Qemu)
        {
            _agentStale = false;
            await RefreshAgentAsync(client, r);
        }
        if (SubTab == FirewallTab)
        {
            // A migration moves the guest to another node: its firewall's path follows.
            if (Firewall?.Scope != PveFirewallScope.Guest(guest)) Firewall = new(Proxmox, () => Session, PveFirewallScope.Guest(guest));
            await Firewall.RefreshAsync(all);
        }
        if (charts) ShowCharts(await client.GuestMetricsAsync(guest, Timeframe, CancellationToken.None), node: false);
        if (SubTab == SnapshotsTab && (all || _snapshotsStale) && !Row.IsTemplate)
        {
            _snapshotsStale = false;
            Snapshots = Tree(await client.SnapshotsAsync(guest, CancellationToken.None));
        }
        if (SubTab == BackupsTab && (all || _backupsStale))
        {
            _backupsStale = false;
            var storages = await client.StoragesAsync(r.Node!, CancellationToken.None, "backup");
            var lists = await Task.WhenAll(storages.Where(x => x.Active != 0).Select(async x =>
                (await client.ContentAsync(r.Node!, x.Storage, "backup", CancellationToken.None, VmId)).Select(v => new PveBackupRow(v, x.Storage))));
            Backups = [.. lists.SelectMany(l => l).OrderByDescending(b => b.Volume.CTime)];
            BackupStorages = [.. storages.Select(x => x.Storage)];
        }
    }

    IReadOnlyList<string> BackupStorages { get; set; } = [];

    /// <summary>Snapshots as a tree, depth-first from the oldest; "current" last under its parent.</summary>
    static List<PveSnapshotRow> Tree(PveSnapshot[] all)
    {
        List<PveSnapshotRow> rows = [];
        var byParent = all.ToLookup(x => string.IsNullOrEmpty(x.Parent) ? "" : x.Parent);
        void Walk(string parent, int depth)
        {
            foreach (var x in byParent[parent].OrderBy(x => x.IsCurrent).ThenBy(x => x.SnapTime))
            {
                rows.Add(new(x, depth));
                if (!x.IsCurrent) Walk(x.Name, depth + 1);
            }
        }
        Walk("", 0);
        return rows;
    }

    IReadOnlyList<NetworkField> BuildFacts()
    {
        if (Row is not { Resource: { } r } row) return [new("Status", Session?.Error ?? "Waiting for the connection…")];
        List<NetworkField> facts =
        [
            new("Status", r.Status == "running" && r.Uptime is > 0 ? $"running · up {PveGuestValues.Uptime(r.Uptime.Value)}" : r.Status ?? ""),
            new("Node", r.Node ?? ""),
            new("Kind", row.IsTemplate ? "Template" : row.IsContainer ? "Container (LXC)" : "Virtual machine (QEMU)"),
        ];
        if (Config?.OsType is { } os) facts.Add(new("OS type", PveClient.OsOf(os) is { } hostOs ? $"{os} ({hostOs})" : os));
        if (!string.IsNullOrEmpty(Addresses)) facts.Add(new("Addresses", Addresses));
        facts.Add(new("CPU", $"{PveGuestValues.Percent(r.Cpu)} of {r.MaxCpu?.ToString(CultureInfo.CurrentCulture) ?? "?"} core(s)"));
        facts.Add(new("Memory", $"{PveGuestValues.Gib(r.Mem)} of {PveGuestValues.Gib(r.MaxMem)}"));
        facts.Add(new("Disk", r.Disk is > 0 ? $"{PveGuestValues.Gib(r.Disk)} of {PveGuestValues.Gib(r.MaxDisk)}" : PveGuestValues.Gib(r.MaxDisk)));
        if (row.Tags is { } tags) facts.Add(new("Tags", tags));
        if (Config is { } c) facts.Add(new("Start at boot", c.OnBoot ? "yes" : "no"));
        if (r.HaState is { Length: > 0 } ha) facts.Add(new("HA", ha));
        if (r.Lock is { Length: > 0 } l) facts.Add(new("Lock", l));
        return facts;
    }

    // ---- Summary: settings and disk ----

    /// <summary>Edit settings: name, cores, memory, tags, description, start at boot (the config's digest guards against a change since it was read).</summary>
    [RelayCommand]
    async Task EditSettings()
    {
        if (Row is not { } row || Config is not { } c) return;
        var form = new BrokerFormViewModel($"Settings of {row.Name}", "Save", "Cores and memory of a running guest apply at once where Proxmox can (hotplug), else at the next start.")
        {
            BrokerField.Text("Name", c.Name ?? row.Name),
            BrokerField.Text("Cores", c.Cores?.ToString(CultureInfo.InvariantCulture) ?? "1"),
            BrokerField.Text("Memory (MiB)", c.MemoryMiB?.ToString(CultureInfo.InvariantCulture) ?? "512"),
            BrokerField.Text("Tags", (c.Tags ?? "").Replace(';', ' '), "web prod", "Separated by spaces"),
            BrokerField.Multiline("Description", c.Description ?? ""),
            BrokerField.Check("Start at boot", c.OnBoot),
        };
        form.Validate = f => f.Value("Name").Trim().Length == 0 ? "Give it a name."
            : !int.TryParse(f.Value("Cores"), out var cores) || cores < 1 ? "Cores: a number from 1."
            : !int.TryParse(f.Value("Memory (MiB)"), out var mem) || mem < 16 ? "Memory: a number of MiB from 16." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var update = new PveConfigUpdate
        {
            Name = form.Value("Name").Trim() is var n && n != c.Name ? n : null,
            Cores = int.Parse(form.Value("Cores"), CultureInfo.InvariantCulture) is var cr && cr != c.Cores ? cr : null,
            MemoryMiB = int.Parse(form.Value("Memory (MiB)"), CultureInfo.InvariantCulture) is var m && m != c.MemoryMiB ? m : null,
            Tags = string.Join(';', form.Value("Tags").Split([' ', ';', ','], StringSplitOptions.RemoveEmptyEntries)) is var t && t != (c.Tags ?? "") ? t : null,
            Description = form.Value("Description") is var d && d != (c.Description ?? "") ? d : null,
            OnBoot = form.Checked("Start at boot") is var b && b != c.OnBoot ? b : null,
            Digest = c.Digest,
        };
        ConfigChanged();
        await RunAsync(row, "Saving settings…", $"Settings of {row.Name}", async (client, ct) =>
        {
            await client.UpdateConfigAsync(row.Guest, update, ct);
            return null;
        });
    }

    /// <summary>The guest's disks a resize can grow: a VM's scsi/virtio/sata/ide disks (not CD drives), a container's rootfs and mount points.</summary>
    internal static IReadOnlyList<string> Disks(PveGuestConfig c) => PveCloudInit.Disks(c.All);

    /// <param name="item">The Hardware section's selected disk (the list's first otherwise).</param>
    [RelayCommand]
    async Task ResizeDisk(PveHardwareItem? item)
    {
        if (Row is not { } row || Config is not { } c) return;
        var disks = Disks(c);
        if (disks.Count == 0) return;
        var pick = item is { CanResize: true } && disks.Contains(item.Key) ? item.Key : disks[0];
        var form = new BrokerFormViewModel($"Resize a disk of {row.Name}", "Resize", "Disks only grow. The file system inside grows by itself in a container; in a VM, extend the partition there.")
        {
            BrokerField.Choice("Disk", disks, help: string.Join("\n", disks.Select(d => $"{d}: {c.All[d]}"))),
            BrokerField.Text("Grow by", "+10G", "+10G, or the new size: 64G"),
        };
        form.Validate = f => SizeText().IsMatch(f.Value("Grow by").Trim()) ? null : "A size such as +10G or 64G.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (disk, size) = (form.Value("Disk"), form.Value("Grow by").Trim());
        ConfigChanged();
        await RunAsync(row, "Resizing…", $"Resize {disk} of {row.Name}", (client, ct) => client.ResizeDiskAsync(row.Guest, disk, size, ct));
    }

    [GeneratedRegex(@"^\+?\d+(\.\d+)?[KMGT]?$")]
    private static partial Regex SizeText();

    // ---- Snapshots ----

    [RelayCommand]
    async Task TakeSnapshot()
    {
        if (Row is not { } row) return;
        await Proxmox.SnapshotCommand.ExecuteAsync(row);
        _snapshotsStale = true;
        Soon();
    }

    [RelayCommand]
    async Task Rollback(PveSnapshotRow? snap)
    {
        if (Row is not { } row || (snap ?? SelectedSnapshot) is not { IsCurrent: false } s) return;
        if (!await Ui.ConfirmAsync("Roll back", $"Roll {row.Name} back to \"{s.Name}\"? Everything since then is lost (the running state too).", "Roll back", danger: true)) return;
        _snapshotsStale = true;
        await RunAsync(row, "Rolling back…", $"Roll back {row.Name}", (client, ct) => client.RollbackSnapshotAsync(row.Guest, s.Snapshot.Name, ct)!);
    }

    [RelayCommand]
    async Task DeleteSnapshot(PveSnapshotRow? snap)
    {
        if (Row is not { } row || (snap ?? SelectedSnapshot) is not { IsCurrent: false } s) return;
        if (!await Ui.ConfirmAsync("Delete snapshot", $"Delete the snapshot \"{s.Name}\" of {row.Name}? The guest stays as it is now.", "Delete", danger: true)) return;
        _snapshotsStale = true;
        await RunAsync(row, "Deleting a snapshot…", $"Delete snapshot {s.Name}", (client, ct) => client.DeleteSnapshotAsync(row.Guest, s.Snapshot.Name, ct)!);
    }

    [RelayCommand]
    async Task DescribeSnapshot(PveSnapshotRow? snap)
    {
        if (Row is not { } row || (snap ?? SelectedSnapshot) is not { IsCurrent: false } s) return;
        if (await Ui.TextAsync($"Description of {s.Name}", "What this snapshot is.", s.Description ?? "") is not { } text) return;
        _snapshotsStale = true;
        await RunAsync(null, "", $"Describe snapshot {s.Name}", async (client, ct) =>
        {
            await client.SetSnapshotDescriptionAsync(row.Guest, s.Snapshot.Name, text, ct);
            return null;
        });
    }

    // ---- Backups ----

    static readonly string[] Modes = ["snapshot", "suspend", "stop"], Compressions = ["zstd", "lzo", "gzip", "none"];

    [RelayCommand]
    async Task BackupNow()
    {
        if (Row is not { } row) return;
        if (BackupStorages.Count == 0)
        {
            _ = Ui.AlertAsync("Back up now", "No storage of this node holds backups (Datacenter > Storage: content VZDump backup file).");
            return;
        }
        var form = new BrokerFormViewModel($"Back up {row.Name}", "Back up")
        {
            BrokerField.Choice("Storage", BackupStorages),
            BrokerField.Choice("Mode", Modes, help: "snapshot: while it runs; suspend: pauses it briefly; stop: shuts it down for the backup"),
            BrokerField.Choice("Compression", Compressions),
            BrokerField.Text("Notes", "{{guestname}}", help: "Shown with the backup; {{guestname}}, {{node}}, {{vmid}} are filled in"),
        };
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (storage, mode, notes) = (form.Value("Storage"), form.Value("Mode"), form.Value("Notes").Trim());
        var compress = form.Value("Compression") is var c && c == "none" ? "0" : c;
        _backupsStale = true;
        await RunAsync(row, "Backing up…", $"Back up {row.Name}", (client, ct) => client.BackupNowAsync(row.Guest, storage, ct, mode, compress, notes)!);
    }

    [RelayCommand]
    async Task Restore(PveBackupRow? backup)
    {
        if (Row is not { Resource: { } r } row || (backup ?? SelectedBackup) is not { } b || Session is not { } s) return;
        const string Same = "Over this guest (same id)", New = "As a new guest";
        const string AsBackup = "(as in the backup)";
        int next;
        string[] storages;
        try
        {
            var client = Proxmox.Client(s);
            next = await client.NextIdAsync(CancellationToken.None);
            storages = [.. (await client.StoragesAsync(r.Node!, CancellationToken.None, row.IsContainer ? "rootdir" : "images")).Select(x => x.Storage)];
        }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex))
        {
            _ = Ui.AlertAsync("Restore", ex.Message);
            return;
        }
        var form = new BrokerFormViewModel($"Restore {b.Name}", "Restore")
        {
            BrokerField.Choice("Restore", [New, Same], New, $"Over this guest replaces {row.Name} ({VmId}) with the backup: it must be stopped"),
            BrokerField.Text("New id", next.ToString(CultureInfo.InvariantCulture), help: "For a new guest"),
            BrokerField.Choice("Storage", [AsBackup, .. storages], AsBackup),
        };
        form.Validate = f => f.Value("Restore") == New && !(int.TryParse(f.Value("New id"), out var id) && id >= 100) ? "The new id is a number from 100." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var over = form.Value("Restore") == Same;
        if (over && !await Ui.ConfirmAsync("Restore over the guest", $"Replace {row.Name} ({VmId}) with {b.Name}? What it holds now is lost.", "Restore", danger: true)) return;
        var id = over ? VmId : int.Parse(form.Value("New id"), CultureInfo.InvariantCulture);
        var storage = form.Value("Storage") is var st && st != AsBackup ? st : null;
        var kind = b.Volume.Subtype == "lxc" || row.IsContainer ? PveGuestKind.Lxc : PveGuestKind.Qemu;
        await RunAsync(over ? row : null, "Restoring…", $"Restore {b.Name}", (client, ct) => client.RestoreAsync(r.Node!, kind, id, b.Volume.VolId, ct, storage, force: over, unique: !over)!);
    }

    [RelayCommand]
    async Task DeleteBackup(PveBackupRow? backup)
    {
        if (Row is not { Resource: { } r } || (backup ?? SelectedBackup) is not { } b) return;
        if (b.IsProtected)
        {
            _ = Ui.AlertAsync("Delete backup", $"{b.Name} is protected: remove the protection in Proxmox first.");
            return;
        }
        if (!await Ui.ConfirmAsync("Delete backup", $"Delete {b.Name} from {b.Storage}? This can't be undone.", "Delete", danger: true)) return;
        _backupsStale = true;
        await RunAsync(null, "", $"Delete backup {b.Name}", (client, ct) => client.DeleteVolumeAsync(r.Node!, b.Volume.VolId, ct));
    }

    // ---- Cloud-init ----

    IReadOnlyList<NetworkField> BuildCloudInitFacts()
    {
        if (CloudInit is not { } c) return [];
        if (c.Drive is null) return [new("Cloud-init drive", "none: add one to configure the guest at boot")];
        List<NetworkField> facts =
        [
            new("Drive", $"{c.Drive}: {Config?.All.GetValueOrDefault(c.Drive)}"),
            new("User", c.User ?? "(the image's default)"),
            new("Password", c.HasPassword ? "set" : "not set"),
            new("SSH keys", c.SshKeys.Length == 0 ? "none" : string.Join("\n", c.SshKeys.Split('\n').Select(Short))),
        ];
        foreach (var nic in c.Nics.Count > 0 ? c.Nics : [.. c.IpConfigs.Keys])
            facts.Add(new($"net{nic}", c.IpConfigs.GetValueOrDefault(nic)?.ToString() is { Length: > 0 } ip ? ip : "not configured"));
        facts.Add(new("DNS", $"{c.Nameserver ?? "the node's"}{(c.SearchDomain is { } d ? $" · search {d}" : "")}"));
        facts.Add(new("Upgrade on first boot", c.Upgrade ? "yes" : "no"));
        if (PveCloudConfig.UserOf(Config?.All.GetValueOrDefault("cicustom")) is { } custom)
            facts.Insert(1, new("Custom user-data", $"{custom}: it replaces the user, password and keys here"));
        return facts;
    }

    /// <summary>"ssh-ed25519 AAAA…xyz me@pc": a key's type, the ends of its body and its comment.</summary>
    static string Short(string key) => key.Split(' ', 3) is [var type, var body, ..] parts
        ? $"{type} {(body.Length > 16 ? $"{body[..6]}…{body[^6..]}" : body)}{(parts.Length > 2 ? " " + parts[2] : "")}"
        : key;

    static IReadOnlyList<int> NicsOf(PveCloudInitSettings c) => c.Nics.Count > 0 ? c.Nics : [0];

    [RelayCommand]
    async Task EditCloudInit()
    {
        if (Row is not { } row || Config is not { } config || CloudInit is not { } c) return;
        var keys = c.SshKeys.Length == 0 ? await Task.Run(LocalSshKeys.Read) : "";
        var nics = NicsOf(c);
        var form = new BrokerFormViewModel($"Cloud-init of {row.Name}", "Save",
            "The guest reads it at boot: Proxmox writes the drive again at the next start (or Regenerate now). Most images apply it on their first boot only.");
        foreach (var field in ProxmoxViewModel.CloudInitFields(c, keys, nics)) form.Add(field);
        form.Validate = f => ProxmoxViewModel.CheckCloudInit(f, nics);
        if (await Ui.ShowDialogAsync(form) != true) return;
        var update = ProxmoxViewModel.CloudInitUpdate(form, c, nics);
        form[ProxmoxViewModel.CiPasswordLabel].Value = "";
        ConfigChanged();
        await RunAsync(row, "Saving cloud-init…", $"Cloud-init of {row.Name}", async (client, ct) =>
        {
            await client.UpdateCloudInitAsync(row.Guest, update, ct, config.Digest);
            return null;
        });
    }

    [RelayCommand]
    async Task RegenerateCloudInit()
    {
        if (Row is not { } row || !HasCloudInitDrive) return;
        ConfigChanged();
        if (await RunAsync(row, "Regenerating…", $"Regenerate cloud-init of {row.Name}", async (client, ct) =>
            {
                await client.RegenerateCloudInitAsync(row.Guest, ct);
                return null;
            }))
            Ui.Notify("Cloud-init regenerated", $"{row.Name} reads it at its next boot.", UiNotice.Success);
    }

    [RelayCommand]
    async Task AddCloudInitDrive()
    {
        if (Row is not { Resource: { } r } row || Config is not { } config || Session is not { } s || HasCloudInitDrive) return;
        string[] storages;
        try { storages = [.. (await Proxmox.Client(s).StoragesAsync(r.Node!, CancellationToken.None, "images")).Select(x => x.Storage)]; }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex))
        {
            _ = Ui.AlertAsync("Add cloud-init drive", ex.Message);
            return;
        }
        var slot = PveCloudInit.FreeDriveSlot(config.All);
        var form = new BrokerFormViewModel($"Add a cloud-init drive to {row.Name}", "Add", $"A small drive ({slot}) the guest's cloud-init reads its settings from at boot.")
        {
            BrokerField.Choice("Storage", storages),
        };
        form.Validate = f => f.Value("Storage").Length == 0 ? "Pick a storage." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var value = $"{form.Value("Storage")}:cloudinit";
        ConfigChanged();
        await RunAsync(row, "Adding the drive…", $"Add cloud-init drive to {row.Name}", async (client, ct) =>
        {
            await client.UpdateConfigAsync(row.Guest, new() { Other = new Dictionary<string, string> { [slot] = value }, Digest = config.Digest }, ct);
            return null;
        });
    }

    [RelayCommand]
    async Task RemoveCloudInitDrive()
    {
        if (Row is not { } row || Config is not { } config || CloudInit?.Drive is not { } drive) return;
        if (!await Ui.ConfirmAsync("Remove cloud-init drive", $"Remove the cloud-init drive ({drive}) of {row.Name}? Its settings stay in the config.", "Remove", danger: true)) return;
        ConfigChanged();
        await RunAsync(row, "Removing the drive…", $"Remove cloud-init drive of {row.Name}", async (client, ct) =>
        {
            await client.UpdateConfigAsync(row.Guest, new() { Delete = [drive], Digest = config.Digest }, ct);
            return null;
        });
    }

    public bool HasProfile => PveCloudConfig.UserOf(Config?.All.GetValueOrDefault("cicustom")) is not null;

    partial void OnConfigChanged(PveGuestConfig? value) => OnPropertyChanged(nameof(HasProfile));

    /// <summary>A cloud-init builder profile as the VM's user-data (or a new profile, when there is none yet).</summary>
    [RelayCommand]
    async Task ApplyProfile()
    {
        if (Row is not { } row || Session is not { } s) return;
        var profiles = Proxmox.Profiles;
        if (profiles.Count == 0)
        {
            if (await Ui.ConfirmAsync("Apply a profile", "No cloud-init profile yet. Make one in the builder: user, keys, packages, files, commands.", "New profile…"))
                await Proxmox.NewCloudProfileCommand.ExecuteAsync(null);
            return;
        }
        var form = new BrokerFormViewModel($"Apply a profile to {row.Name}", "Next") { BrokerField.Choice("Profile", [.. profiles.Select(p => p.Name)]) };
        if (await Ui.ShowDialogAsync(form) != true) return;
        ConfigChanged();
        if (await Proxmox.ApplyProfileAsync(profiles.First(p => p.Name == form.Value("Profile")), s, row)) await RefreshCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    async Task DetachProfile()
    {
        if (Row is not { } row || Session is not { } s || Config is not { } c) return;
        ConfigChanged();
        if (await Proxmox.DetachProfileAsync(s, row, c)) await RefreshCommand.ExecuteAsync(null);
    }

    /// <summary>The user-data and network config Proxmox generates from the settings, as the guest will read them.</summary>
    [RelayCommand]
    async Task PreviewCloudInit()
    {
        if (Row is not { } row || Session is not { } s || !HasCloudInitDrive) return;
        try
        {
            var client = Proxmox.Client(s);
            var user = client.CloudInitDumpAsync(row.Guest, "user", CancellationToken.None);
            var network = client.CloudInitDumpAsync(row.Guest, "network", CancellationToken.None);
            await Ui.AlertAsync($"Cloud-init of {row.Name}", $"# user-data\n{(await user).TrimEnd()}\n\n# network-config\n{(await network).TrimEnd()}");
        }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex)) { _ = Ui.AlertAsync("Cloud-init preview", ex.Message); }
    }
}
