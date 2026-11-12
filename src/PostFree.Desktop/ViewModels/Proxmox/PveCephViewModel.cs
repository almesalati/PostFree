using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

public sealed record PveCephOsdRow(PveCephOsd Osd)
{
    public string Name => Osd.Name;
    public string Host => Osd.Host ?? "";
    public bool IsUp => Osd.Up;
    public string State => $"{(Osd.Up ? "up" : "down")} · {(Osd.In ? "in" : "out")}";
    public string Detail => string.Join(" · ", new[] { Osd.DeviceClass, Osd.Size is { } s ? RabbitTables.Size(s) : null, Osd.UsedPercent is { } p ? $"{p:0.#}% used" : null }.Where(x => x is not null));
}

public sealed record PveCephPoolRow(PveCephPool Pool)
{
    public string Name => Pool.Name;
    public string Replicas => $"{Pool.Size}/{Pool.MinSize}";
    public string Detail => string.Join(" · ", new[]
    {
        Pool.PgNum is { } pg ? $"{pg} PGs" : null, Pool.Autoscale is { } a ? $"autoscale {a}" : null, Pool.CrushRule, Pool.Application,
    }.Where(x => !string.IsNullOrEmpty(x)));
    public string Usage => Pool.Used is { } u ? $"{RabbitTables.Size(u)}{(Pool.UsedPercent is { } p ? $" ({p:0.#}%)" : "")}" : "";
}

public sealed record PveCephDaemonRow(PveCephDaemon Daemon)
{
    public string Kind => Daemon.Kind switch { "mon" => "Monitor", "mgr" => "Manager", _ => "Metadata server" };
    public string Name => Daemon.Name;
    public string Detail => string.Join(" · ", new[] { Daemon.Host, Daemon.State, Daemon.Address }.Where(x => !string.IsNullOrEmpty(x)));
}

public sealed record PveCephFlagRow(PveCephFlag Flag)
{
    public string Name => Flag.Name;
    public bool IsSet => Flag.Set;
    public string Description => Flag.Description ?? "";
}

/// <summary>
/// A node's Ceph section: Status (health and its checks, space, OSDs, placement groups; the cluster's flags; install and set up
/// when there is no Ceph yet), OSDs (create on a free disk, in or out, scrub, destroy), Pools (create with an RBD storage, edit,
/// destroy), Monitors, managers and metadata servers (add on this node, destroy) and CephFS (create with its storage).
/// </summary>
public sealed partial class PveCephViewModel(ProxmoxViewModel proxmox, Func<PveSession?> session, string node) : PvePanelViewModel(proxmox, session)
{
    public const int StatusSection = 0, OsdsSection = 1, PoolsSection = 2, DaemonsSection = 3, FsSection = 4;

    public string Node { get; } = node;

    [ObservableProperty] public partial IReadOnlyList<NetworkField> Facts { get; private set; } = [];
    [ObservableProperty] public partial string Health { get; private set; } = "";
    [ObservableProperty] public partial bool IsSetUp { get; private set; } = true;
    [ObservableProperty] public partial IReadOnlyList<PveCephFlagRow> Flags { get; private set; } = [];
    [ObservableProperty] public partial PveCephFlagRow? SelectedFlag { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveCephOsdRow> Osds { get; private set; } = [];
    [ObservableProperty] public partial PveCephOsdRow? SelectedOsd { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveCephPoolRow> Pools { get; private set; } = [];
    [ObservableProperty] public partial PveCephPoolRow? SelectedPool { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveCephDaemonRow> Daemons { get; private set; } = [];
    [ObservableProperty] public partial PveCephDaemonRow? SelectedDaemon { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveCephFs> FileSystems { get; private set; } = [];

    public bool IsHealthy => Health == "HEALTH_OK";
    public bool IsWarning => Health == "HEALTH_WARN";
    public bool IsFailing => Health == "HEALTH_ERR";
    public bool NotSetUp => !IsSetUp;

    partial void OnHealthChanged(string value)
    {
        OnPropertyChanged(nameof(IsHealthy));
        OnPropertyChanged(nameof(IsWarning));
        OnPropertyChanged(nameof(IsFailing));
    }

    partial void OnIsSetUpChanged(bool value) => OnPropertyChanged(nameof(NotSetUp));

    protected override async Task LoadAsync(PveClient c, int section)
    {
        switch (section)
        {
            case StatusSection:
                var status = await c.CephStatusAsync(Node, CancellationToken.None);
                IsSetUp = status is not null;
                if (status is null)
                {
                    (Health, Facts, Flags) = ("", [new("Ceph", $"not set up on {Node}: Install Ceph, then Set up")], []);
                    return;
                }
                Health = status.Health;
                List<NetworkField> facts =
                [
                    new("Health", status.Health),
                    new("Space", status.Total is > 0 ? $"{RabbitTables.Size(status.Used ?? 0)} of {RabbitTables.Size(status.Total.Value)} ({100d * (status.Used ?? 0) / status.Total.Value:0.#}%)" : "–"),
                    new("OSDs", $"{status.OsdsUp ?? 0} up, {status.OsdsIn ?? 0} in, of {status.Osds ?? 0}"),
                    new("Placement groups", $"{status.Pgs ?? 0}{(status.PgStates is { Length: > 0 } st ? $": {st}" : "")}"),
                ];
                if (status.Checks.Count > 0) facts.Add(new("Checks", string.Join("\n", status.Checks)));
                Facts = facts;
                Flags = [.. (await c.CephFlagsAsync(CancellationToken.None)).Select(f => new PveCephFlagRow(f))];
                break;
            case OsdsSection:
                var osd = SelectedOsd?.Osd.Id;
                Osds = [.. (await c.CephOsdsAsync(Node, CancellationToken.None)).Select(o => new PveCephOsdRow(o))];
                SelectedOsd = Osds.FirstOrDefault(o => o.Osd.Id == osd);
                break;
            case PoolsSection:
                Pools = [.. (await c.CephPoolsAsync(Node, CancellationToken.None)).Select(p => new PveCephPoolRow(p))];
                break;
            case DaemonsSection:
                var lists = await Task.WhenAll(((string[])["mon", "mgr", "mds"]).Select(k => c.CephDaemonsAsync(Node, k, CancellationToken.None)));
                Daemons = [.. lists.SelectMany(l => l).Select(d => new PveCephDaemonRow(d))];
                break;
            case FsSection:
                FileSystems = await c.CephFileSystemsAsync(Node, CancellationToken.None);
                break;
        }
    }

    // ---- Set up ----

    /// <summary>Proxmox's Ceph installer in the built-in terminal (it asks which version and repository).</summary>
    [RelayCommand]
    void InstallCeph()
    {
        if (Client() is not { } client) return;
        var target = PveClient.CephInstall(Node);
        Proxmox.Owner.OpenTerminal($"{Node} · install Ceph", size => client.OpenTerminalAsync(target, size, CancellationToken.None).GetAwaiter().GetResult());
    }

    [RelayCommand]
    async Task SetUpCeph()
    {
        var form = new BrokerFormViewModel("Set up Ceph", "Set up", "Writes the cluster's first Ceph configuration. Then add a monitor and a manager on three nodes, and OSDs on each.")
        {
            BrokerField.Text("Public network", "", "10.10.10.0/24", "The network Ceph's clients and monitors use"),
            BrokerField.Text("Cluster network", "", "10.10.20.0/24", "Optional: a separate network for replication between OSDs"),
        };
        form.Validate = f => !PveIpConfig.IsValid(f.Value("Public network"), f.Value("Public network").Contains(':', StringComparison.Ordinal)) || f.Value("Public network").Trim().Length == 0
            ? "The public network with its prefix (10.10.10.0/24)." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (network, cluster) = (form.Value("Public network").Trim(), form.Value("Cluster network").Trim());
        await CallAsync("Set up Ceph", (c, ct) => c.CephInitAsync(Node, network, cluster.Length > 0 ? cluster : null, ct));
    }

    [RelayCommand]
    Task ToggleFlag(PveCephFlagRow? row) => (row ?? SelectedFlag) is { } f
        ? CallAsync($"{(f.IsSet ? "Clear" : "Set")} Ceph flag {f.Name}", (c, ct) => c.SetCephFlagAsync(f.Name, !f.IsSet, ct))
        : Task.CompletedTask;

    // ---- OSDs ----

    const string NoDevice = "(on the same disk)";

    [RelayCommand]
    async Task CreateOsd()
    {
        if (await ReadForAsync("Create OSD", c => c.DisksAsync(Node, CancellationToken.None)) is not { } disks) return;
        var free = disks.Where(d => d.IsFree).Select(d => $"{d.DevPath} ({(d.Size is { } s ? RabbitTables.Size(s) : "?")} {d.Model})").ToArray();
        if (free.Length == 0)
        {
            _ = Ui.AlertAsync("Create OSD", $"{Node} has no free disk: wipe one first (Disks).");
            return;
        }
        var all = disks.Select(d => $"{d.DevPath} ({d.Model})").ToArray();
        var form = new BrokerFormViewModel($"Create an OSD on {Node}", "Create", "Ceph takes the whole disk.")
        {
            BrokerField.Choice("Disk", free),
            BrokerField.Choice("DB disk", [NoDevice, .. all], NoDevice, "Optional: an SSD or NVMe for the OSD's database (faster with HDDs)"),
            BrokerField.Choice("WAL disk", [NoDevice, .. all], NoDevice),
            BrokerField.Choice("Device class", ["(detect)", "hdd", "ssd", "nvme"]),
            BrokerField.Check("Encrypt", false),
        };
        if (await Ui.ShowDialogAsync(form) != true) return;
        static string? Dev(string v) => v == NoDevice || v.StartsWith('(') ? null : v.Split(' ')[0];
        var (dev, db, wal, cls, enc) = (Dev(form.Value("Disk"))!, Dev(form.Value("DB disk")), Dev(form.Value("WAL disk")), Dev(form.Value("Device class")), form.Checked("Encrypt"));
        await RunTaskAsync($"Create OSD on {dev}", (c, ct) => c.CreateCephOsdAsync(Node, dev, ct, db, wal, enc, cls)!);
    }

    [RelayCommand]
    Task ToggleOsdIn(PveCephOsdRow? row) => (row ?? SelectedOsd) is { } o
        ? CallAsync($"Mark {o.Name} {(o.Osd.In ? "out" : "in")}", (c, ct) => c.SetCephOsdInAsync(Node, o.Osd.Id, !o.Osd.In, ct))
        : Task.CompletedTask;

    [RelayCommand]
    Task ScrubOsd(string? deep) => SelectedOsd is { } o
        ? CallAsync($"{(deep == "deep" ? "Deep scrub" : "Scrub")} {o.Name}", (c, ct) => c.ScrubCephOsdAsync(Node, o.Osd.Id, deep == "deep", ct))
        : Task.CompletedTask;

    [RelayCommand]
    async Task DestroyOsd(PveCephOsdRow? row)
    {
        if ((row ?? SelectedOsd) is not { } o) return;
        if (o.Osd.Up || o.Osd.In)
        {
            _ = Ui.AlertAsync("Destroy OSD", $"{o.Name} is {o.State}: mark it out, wait until Ceph has moved its data (health OK), stop it (its service on the node), then destroy it.");
            return;
        }
        var form = new BrokerFormViewModel($"Destroy {o.Name}", "Destroy", "Its data is gone; Ceph's other copies are the ones left.")
        {
            BrokerField.Text("Type the OSD's name", "", o.Name),
            BrokerField.Check("Wipe the disk", true, "So it is free for something else"),
        };
        form.Validate = f => f.Value("Type the OSD's name").Trim() == o.Name ? null : $"Type {o.Name} to confirm.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var cleanup = form.Checked("Wipe the disk");
        await RunTaskAsync($"Destroy {o.Name}", (c, ct) => c.DestroyCephOsdAsync(Node, o.Osd.Id, cleanup, ct)!);
    }

    // ---- Pools ----

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$")]
    private static partial Regex PoolName();

    [RelayCommand]
    async Task CreatePool()
    {
        var form = new BrokerFormViewModel($"Create a Ceph pool", "Create", "3 copies, serving while 2 are there, is the safe default.")
        {
            BrokerField.Text("Name", "", "vm-pool"),
            BrokerField.Text("Size", "3", help: "Copies of each object"),
            BrokerField.Text("Min. size", "2", help: "Copies needed to keep serving"),
            BrokerField.Choice("Autoscale", ["on", "warn", "off"]),
            BrokerField.Choice("Application", ["rbd", "cephfs", "rgw"], help: "rbd: disks of guests"),
            BrokerField.Check("Add as storage", true, "An RBD storage of it, for guests' disks"),
        };
        form.Validate = f => !PoolName().IsMatch(f.Value("Name").Trim()) ? "Name: letters, digits, - . and _."
            : !int.TryParse(f.Value("Size"), out var size) || size is < 1 or > 7 ? "Size: 1 to 7."
            : !int.TryParse(f.Value("Min. size"), out var min) || min < 1 || min > size ? "Min. size: 1 up to the size." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (name, size, min) = (form.Value("Name").Trim(), int.Parse(form.Value("Size"), CultureInfo.InvariantCulture), int.Parse(form.Value("Min. size"), CultureInfo.InvariantCulture));
        var (auto, app, storage) = (form.Value("Autoscale"), form.Value("Application"), form.Checked("Add as storage"));
        await RunTaskAsync($"Create Ceph pool {name}", (c, ct) => c.CreateCephPoolAsync(Node, name, size, min, auto, app, storage, ct)!);
    }

    [RelayCommand]
    async Task EditPool(PveCephPoolRow? row)
    {
        if ((row ?? SelectedPool) is not { } p) return;
        var form = new BrokerFormViewModel($"Ceph pool {p.Name}", "Save")
        {
            BrokerField.Text("Size", p.Pool.Size?.ToString(CultureInfo.InvariantCulture) ?? "3"),
            BrokerField.Text("Min. size", p.Pool.MinSize?.ToString(CultureInfo.InvariantCulture) ?? "2"),
            BrokerField.Choice("Autoscale", ["on", "warn", "off"], p.Pool.Autoscale ?? "on"),
            BrokerField.Text("Placement groups", p.Pool.PgNum?.ToString(CultureInfo.InvariantCulture) ?? "", help: "With autoscale off: a power of two"),
        };
        form.Validate = f => !int.TryParse(f.Value("Size"), out var size) || size is < 1 or > 7 ? "Size: 1 to 7."
            : !int.TryParse(f.Value("Min. size"), out var min) || min < 1 || min > size ? "Min. size: 1 up to the size."
            : f.Value("Placement groups").Trim() is { Length: > 0 } pg && !int.TryParse(pg, out _) ? "Placement groups: a number." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        Dictionary<string, string> want = new() { ["size"] = form.Value("Size").Trim(), ["min_size"] = form.Value("Min. size").Trim(), ["pg_autoscale_mode"] = form.Value("Autoscale") };
        if (form.Value("Placement groups").Trim() is { Length: > 0 } pgNum) want["pg_num"] = pgNum;
        Dictionary<string, string> was = new()
        {
            ["size"] = p.Pool.Size?.ToString(CultureInfo.InvariantCulture) ?? "", ["min_size"] = p.Pool.MinSize?.ToString(CultureInfo.InvariantCulture) ?? "",
            ["pg_autoscale_mode"] = p.Pool.Autoscale ?? "", ["pg_num"] = p.Pool.PgNum?.ToString(CultureInfo.InvariantCulture) ?? "",
        };
        var set = want.Where(kv => kv.Value != was.GetValueOrDefault(kv.Key)).ToDictionary();
        if (set.Count > 0) await RunTaskAsync($"Ceph pool {p.Name}", (c, ct) => c.UpdateCephPoolAsync(Node, p.Name, set, ct));
    }

    [RelayCommand]
    async Task DestroyPool(PveCephPoolRow? row)
    {
        if ((row ?? SelectedPool) is not { } p) return;
        var form = new BrokerFormViewModel($"Destroy pool {p.Name}", "Destroy", $"Everything in it is gone ({p.Usage}).")
        {
            BrokerField.Text("Type the pool's name", "", p.Name),
            BrokerField.Check("Remove its storages", true),
        };
        form.Validate = f => f.Value("Type the pool's name").Trim() == p.Name ? null : $"Type {p.Name} to confirm.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var remove = form.Checked("Remove its storages");
        await RunTaskAsync($"Destroy Ceph pool {p.Name}", (c, ct) => c.DestroyCephPoolAsync(Node, p.Name, remove, ct)!);
    }

    // ---- Monitors, managers, metadata servers, CephFS ----

    /// <summary>A monitor ("mon"), manager ("mgr") or metadata server ("mds") on this node.</summary>
    [RelayCommand]
    Task AddDaemon(string? kind) => kind is "mon" or "mgr" or "mds"
        ? RunTaskAsync($"Add {kind} on {Node}", (c, ct) => c.CreateCephDaemonAsync(Node, kind, ct)!)
        : Task.CompletedTask;

    [RelayCommand]
    async Task DestroyDaemon(PveCephDaemonRow? row)
    {
        if ((row ?? SelectedDaemon) is not { } d) return;
        if (!await Ui.ConfirmAsync($"Destroy {d.Kind.ToLowerInvariant()}", $"Destroy the {d.Kind.ToLowerInvariant()} {d.Name}? Keep at least three monitors (an odd number) and a manager.", "Destroy", danger: true)) return;
        // A daemon is removed through the node it runs on.
        var node = d.Daemon.Host ?? Node;
        await RunTaskAsync($"Destroy {d.Daemon.Kind} {d.Name}", (c, ct) => c.DestroyCephDaemonAsync(node, d.Daemon.Kind, d.Name, ct)!);
    }

    [RelayCommand]
    async Task CreateFs()
    {
        var form = new BrokerFormViewModel("Create a CephFS", "Create", "A shared file system on Ceph (ISOs, templates, backups); it needs a metadata server (Monitors > Add MDS).")
        {
            BrokerField.Text("Name", FileSystems.Count == 0 ? "cephfs" : "", "cephfs"),
            BrokerField.Check("Add as storage", true),
        };
        form.Validate = f => PoolName().IsMatch(f.Value("Name").Trim()) ? null : "Name: letters, digits, - . and _.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (name, storage) = (form.Value("Name").Trim(), form.Checked("Add as storage"));
        await RunTaskAsync($"Create CephFS {name}", (c, ct) => c.CreateCephFsAsync(Node, name, storage, ct)!);
    }
}
