using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

public sealed record PbsDatastoreRow(PbsDatastore Store)
{
    public string Name => Store.Store;
    public double Percent => Store.Total is > 0 ? 100d * (Store.Used ?? 0) / Store.Total.Value : 0;
    public string Usage => Store.Error is { } e ? e : Store.Total is > 0 ? $"{RabbitTables.Size(Store.Used ?? 0)} of {RabbitTables.Size(Store.Total.Value)} ({Percent:0}%)" : "";
    public string Detail => string.Join(" · ", new[]
    {
        Store.Comment, Store.Maintenance is { } m ? $"maintenance: {m}" : null,
        Store.EstimatedFull is { } f ? $"full around {f.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)}" : null,
    }.Where(x => !string.IsNullOrEmpty(x)));
}

public sealed record PbsSnapshotRow(PbsSnapshot Snapshot)
{
    public string Group => Snapshot.Group;
    public string When => Snapshot.Time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
    public string Size => Snapshot.Size is { } s ? RabbitTables.Size(s) : "";
    public string Verified => Snapshot.Verified switch { "ok" => "verified", "failed" => "verify failed", null => "not verified", var v => v };
    public bool IsVerifyFailed => Snapshot.Verified == "failed";
    public bool IsProtected => Snapshot.Protected;
    public string? Comment => Snapshot.Comment;
}

public sealed record PbsJobRow(PbsJob Job)
{
    public string Name => Job.Id;
    public string Kind => Job.Kind switch { "sync" => "Sync", "verify" => "Verify", _ => "Prune" };
    public string Detail => string.Join(" · ", new[]
    {
        $"store {Job.Store}", Job.Get("remote") is { } r ? $"from {r}/{Job.Get("remote-store")}" : null, Job.Schedule is { Length: > 0 } s ? $"at {s}" : null,
        Job.LastState is { } l ? $"last {l}" : null, Job.NextRun is { } n ? $"next {n.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}" : null, Job.Get("comment"),
    }.Where(x => !string.IsNullOrEmpty(x)));
    public bool IsDisabled => Job.Disabled;
}

/// <summary>
/// A Proxmox Backup Server connection's tab: Summary (version, datastores' use, the server's charts), Datastores (use; the selected
/// one's snapshots by namespace: protect, notes, verify, delete; garbage collection, verify, prune; add or remove a datastore; add
/// it as a storage of a Proxmox VE connection), Jobs (sync, verify and prune: run now, add verify and prune jobs, remove) and Tasks.
/// </summary>
public sealed partial class PbsTabViewModel : PveTabBase
{
    public const int SummaryTab = 0, DatastoresTab = 1, JobsTab = 2, PbsTasksTab = 3;
    readonly HashSet<int> _loaded = [];

    public PbsTabViewModel(WorkspaceViewModel owner, Guid connectionId) : base(owner, connectionId) =>
        Title = $"{Session?.Connection.Name ?? "Backup Server"} (backup server)";

    protected override int TasksTab => PbsTasksTab;
    protected override int ChartsTab => SummaryTab;
    protected override bool Mine(PveTask task) => true;

    [ObservableProperty] public partial IReadOnlyList<NetworkField> Facts { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<PbsDatastoreRow> Datastores { get; private set; } = [];
    [ObservableProperty] public partial PbsDatastoreRow? SelectedDatastore { get; set; }
    [ObservableProperty] public partial IReadOnlyList<string> Namespaces { get; private set; } = [];
    [ObservableProperty] public partial string? Namespace { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PbsSnapshotRow> Snapshots { get; private set; } = [];
    [ObservableProperty] public partial PbsSnapshotRow? SelectedSnapshot { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PbsJobRow> Jobs { get; private set; } = [];
    [ObservableProperty] public partial PbsJobRow? SelectedJob { get; set; }

    string? Store => SelectedDatastore?.Name;
    string? Ns => string.IsNullOrEmpty(Namespace) || Namespace == RootNamespace ? null : Namespace;
    const string RootNamespace = "(root)";

    partial void OnSelectedDatastoreChanged(PbsDatastoreRow? value)
    {
        (Namespaces, Namespace, Snapshots) = ([], null, []);
        _loaded.Remove(-1);
        if (value is not null) Soon();
    }

    partial void OnNamespaceChanged(string? value)
    {
        _loaded.Remove(-2);
        Soon();
    }

    protected override async Task RefreshCoreAsync(PveClient client, PveSession s, bool all, bool charts)
    {
        if (all) _loaded.Clear();
        if (charts) ShowCharts(await client.NodeMetricsAsync("localhost", Timeframe, CancellationToken.None), node: true);
        if (SubTab is SummaryTab or DatastoresTab && _loaded.Add(SubTab))
        {
            var version = client.VersionAsync(CancellationToken.None);
            var keep = Store;
            Datastores = [.. (await client.DatastoresAsync(CancellationToken.None)).Select(d => new PbsDatastoreRow(d))];
            SelectedDatastore = Datastores.FirstOrDefault(d => d.Name == keep) ?? SelectedDatastore;
            var v = await version;
            Facts = [new("Version", $"Proxmox Backup Server {v.Version}"), new("Datastores", Datastores.Count.ToString(CultureInfo.CurrentCulture)),
                .. Datastores.Select(d => new NetworkField(d.Name, d.Usage))];
        }
        if (SubTab == DatastoresTab && Store is { } store)
        {
            if (_loaded.Add(-1))
            {
                Namespaces = [.. (await client.NamespacesAsync(store, CancellationToken.None)).Select(n => n.Length == 0 ? RootNamespace : n)];
                Namespace ??= Namespaces.FirstOrDefault();
                _loaded.Remove(-2);
            }
            if (_loaded.Add(-2))
            {
                var keep = SelectedSnapshot?.Snapshot.Path;
                Snapshots = [.. (await client.SnapshotsAsync(store, Ns, CancellationToken.None)).Select(x => new PbsSnapshotRow(x))];
                SelectedSnapshot = Snapshots.FirstOrDefault(x => x.Snapshot.Path == keep);
            }
        }
        if (SubTab == JobsTab && _loaded.Add(JobsTab))
        {
            var lists = await Task.WhenAll(((string[])["sync", "verify", "prune"]).Select(k => client.BackupJobsAsync(k, CancellationToken.None)));
            Jobs = [.. lists.SelectMany(l => l).Select(j => new PbsJobRow(j))];
        }
    }

    Task<bool> Call(string what, Func<PveClient, CancellationToken, Task> call) => RunAsync(null, "", what, async (client, ct) =>
    {
        await call(client, ct);
        return null;
    });

    // ---- Datastores ----

    [RelayCommand]
    Task GarbageCollect() => Store is { } s ? RunAsync(null, "", $"Garbage collection of {s}", (c, ct) => c.GarbageCollectAsync(s, ct)!) : Task.CompletedTask;

    [RelayCommand]
    async Task Verify()
    {
        if (Store is not { } s) return;
        var form = new BrokerFormViewModel($"Verify {s}", "Verify", "Reads every chunk of the snapshots and checks it; a snapshot that fails is marked.")
        {
            BrokerField.Check("Skip verified snapshots", true),
            BrokerField.Check("Only the selected snapshot", false),
        };
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (skip, only) = (form.Checked("Skip verified snapshots"), form.Checked("Only the selected snapshot") ? SelectedSnapshot?.Snapshot : null);
        await RunAsync(null, "", $"Verify {s}", (c, ct) => c.VerifyAsync(s, Ns, skip, ct, only)!);
    }

    [RelayCommand]
    async Task Prune()
    {
        if (Store is not { } s) return;
        var form = new BrokerFormViewModel($"Prune {s}", "Prune", "Removes the snapshots the retention doesn't keep (garbage collection frees their space later). Protected snapshots stay.")
        {
            BrokerField.Text("Keep", "keep-last=3,keep-daily=7,keep-weekly=4,keep-monthly=6", mono: true, help: "keep-last, keep-hourly, keep-daily, keep-weekly, keep-monthly, keep-yearly"),
            BrokerField.Check("Dry run", true, "Only log what would go"),
        };
        form.Validate = f => PveOptions.Parse(f.Value("Keep")).Any(p => p.Key.StartsWith("keep-", StringComparison.Ordinal) && int.TryParse(p.Value, out _)) ? null : "Keep at least something: keep-last=3.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (keep, dry) = (form.Value("Keep").Trim(), form.Checked("Dry run"));
        _loaded.Remove(-2);
        await RunAsync(null, "", $"Prune {s}{(dry ? " (dry run)" : "")}", (c, ct) => c.PruneDatastoreAsync(s, Ns, keep, dry, ct)!);
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{2,31}$")]
    private static partial Regex StoreName();

    [RelayCommand]
    async Task AddDatastore()
    {
        var form = new BrokerFormViewModel("Add datastore", "Add", "A directory of the server holds it (a mounted disk or ZFS dataset); Proxmox Backup Server fills it with its chunk store.")
        {
            BrokerField.Text("Name", "", "store1"),
            BrokerField.Text("Directory", "", "/mnt/datastore/store1"),
            BrokerField.Text("Garbage collection", "daily", "daily", "When to free unused chunks (a calendar event)"),
            BrokerField.Text("Comment", ""),
        };
        form.Validate = f => !StoreName().IsMatch(f.Value("Name").Trim()) ? "Name: 3 to 32 letters, digits, - and _."
            : !f.Value("Directory").Trim().StartsWith('/') ? "The directory's full path." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (name, path, gc, comment) = (form.Value("Name").Trim(), form.Value("Directory").Trim(), form.Value("Garbage collection").Trim(), form.Value("Comment").Trim());
        await RunAsync(null, "", $"Add datastore {name}", (c, ct) => c.CreateDatastoreAsync(name, path, gc, comment, ct)!);
    }

    [RelayCommand]
    async Task RemoveDatastore()
    {
        if (Store is not { } s) return;
        var form = new BrokerFormViewModel($"Remove datastore {s}", "Remove", "Takes it out of the configuration; its backups stay in the directory unless you destroy them too.")
        {
            BrokerField.Text("Type the datastore's name", "", s),
            BrokerField.Check("Destroy its backups", false),
        };
        form.Validate = f => f.Value("Type the datastore's name").Trim() == s ? null : $"Type {s} to confirm.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var destroy = form.Checked("Destroy its backups");
        await RunAsync(null, "", $"Remove datastore {s}", (c, ct) => c.RemoveDatastoreAsync(s, destroy, ct));
    }

    /// <summary>The datastore as a "pbs" storage of a Proxmox VE connection of the workspace, with this connection's user, secret and certificate.</summary>
    [RelayCommand]
    async Task AddToProxmoxVe()
    {
        if (Store is not { } store || Session is not { } s) return;
        var targets = Proxmox.Connections.Where(c => !c.IsBackupServer).ToList();
        if (targets.Count == 0)
        {
            _ = Ui.AlertAsync("Add to Proxmox VE", "No Proxmox VE connection in the workspace yet.");
            return;
        }
        var me = s.Connection;
        // The connection as reached now: variables resolved, the secret saved or typed.
        PveTarget pbs;
        try { pbs = Proxmox.Client(s).Target; }
        catch (ArgumentException ex)
        {
            _ = Ui.AlertAsync("Add to Proxmox VE", ex.Message);
            return;
        }
        var secret = pbs.Secret;
        var form = new BrokerFormViewModel($"Add {store} to Proxmox VE", "Add", "Proxmox VE backs guests up to it (Backups, Backup jobs). It signs in with this connection's user and secret.")
        {
            BrokerField.Choice("Proxmox VE connection", [.. targets.Select(c => c.Name)]),
            BrokerField.Text("Storage ID", store, "pbs"),
        };
        form.Validate = f => string.IsNullOrEmpty(secret) ? "This connection has no secret yet: connect to it (or Edit it and save the password or token secret) first."
            : f.Value("Storage ID").Trim().Length == 0 ? "Give the storage an ID." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var target = targets.First(c => c.Name == form.Value("Proxmox VE connection"));
        if (Proxmox.Session(target.Id) is not { } ve) return;
        Dictionary<string, string> values = new()
        {
            ["storage"] = form.Value("Storage ID").Trim(), ["type"] = "pbs", ["server"] = pbs.Url.Host, ["datastore"] = store, ["content"] = "backup",
            ["username"] = me.Auth == PveAuthKind.ApiToken ? $"{pbs.User}!{pbs.TokenId}" : pbs.User, ["password"] = secret!,
        };
        if (pbs.Url.Port != PveTarget.DefaultPort(PveProduct.BackupServer)) values["port"] = pbs.Url.Port.ToString(CultureInfo.InvariantCulture);
        if (pbs.Fingerprint is { Length: > 0 } fp) values["fingerprint"] = fp;
        await Proxmox.RunTaskAsync(ve, null, "", $"Add {store} to {target.Name}", async (c, ct) =>
        {
            await c.CreateStorageAsync(values, ct);
            return null;
        });
    }

    // ---- Snapshots ----

    [RelayCommand]
    Task ToggleProtected(PbsSnapshotRow? row) => (row ?? SelectedSnapshot) is { } x && Store is { } s
        ? Call($"{(x.IsProtected ? "Unprotect" : "Protect")} {x.Snapshot.Path}", (c, ct) => c.SetSnapshotProtectedAsync(s, x.Snapshot, Ns, !x.IsProtected, ct))
        : Task.CompletedTask;

    [RelayCommand]
    async Task SnapshotNotes(PbsSnapshotRow? row)
    {
        if ((row ?? SelectedSnapshot) is not { } x || Store is not { } s) return;
        if (await Ui.TextAsync($"Notes of {x.Snapshot.Path}", "Shown with the snapshot.", x.Comment ?? "") is not { } text) return;
        _loaded.Remove(-2);
        await Call($"Notes of {x.Snapshot.Path}", (c, ct) => c.SetSnapshotNotesAsync(s, x.Snapshot, Ns, text, ct));
    }

    [RelayCommand]
    async Task DeleteSnapshot(PbsSnapshotRow? row)
    {
        if ((row ?? SelectedSnapshot) is not { } x || Store is not { } s) return;
        if (x.IsProtected)
        {
            _ = Ui.AlertAsync("Delete snapshot", $"{x.Snapshot.Path} is protected: unprotect it first.");
            return;
        }
        if (!await Ui.ConfirmAsync("Delete snapshot", $"Delete {x.Snapshot.Path} from {s}? Garbage collection frees its space later.", "Delete", danger: true)) return;
        _loaded.Remove(-2);
        await Call($"Delete {x.Snapshot.Path}", (c, ct) => c.DeleteSnapshotAsync(s, x.Snapshot, Ns, ct));
    }

    // ---- Jobs ----

    [RelayCommand]
    Task RunJob(PbsJobRow? row) => (row ?? SelectedJob) is { } j
        ? RunAsync(null, "", $"Run {j.Kind.ToLowerInvariant()} job {j.Name}", (c, ct) => c.RunBackupJobAsync(j.Job.Kind, j.Name, ct)!)
        : Task.CompletedTask;

    // NOTE: sync jobs need a remote (another Backup Server and its credentials); they are listed, run and removed here, and made in
    // the server's own interface (Remotes, Sync Jobs). A Remotes section is the upgrade path.
    [RelayCommand]
    async Task AddJob(string? kind)
    {
        if (kind is not ("verify" or "prune") || Datastores.Count == 0) return;
        var form = new BrokerFormViewModel($"Add {kind} job", "Add", kind == "verify" ? "Verifies the datastore's snapshots on a schedule." : "Prunes the datastore on a schedule (Backup Server 2.2 on).")
        {
            BrokerField.Text("ID", "", $"{kind}-daily"),
            BrokerField.Choice("Datastore", [.. Datastores.Select(d => d.Name)], Store),
            BrokerField.Text("Schedule", "daily", "daily", "A calendar event: daily, sat 03:00, mon..fri 01:30"),
        };
        if (kind == "verify")
        {
            form.Add(BrokerField.Check("Skip verified snapshots", true));
            form.Add(BrokerField.Text("Verify again after (days)", "30", help: "Blank: never again"));
        }
        else form.Add(BrokerField.Text("Keep", "keep-last=3,keep-daily=7,keep-weekly=4,keep-monthly=6", mono: true));
        form.Validate = f => !StoreName().IsMatch(f.Value("ID").Trim()) ? "ID: 3 to 32 letters, digits, - and _." : f.Value("Schedule").Trim().Length == 0 ? "Give it a schedule." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        Dictionary<string, string> values = new() { ["store"] = form.Value("Datastore"), ["schedule"] = form.Value("Schedule").Trim() };
        if (kind == "verify")
        {
            values["ignore-verified"] = form.Checked("Skip verified snapshots") ? "1" : "0";
            if (form.Value("Verify again after (days)").Trim() is { Length: > 0 } days) values["outdated-after"] = days;
        }
        else foreach (var (k, v) in PveOptions.Parse(form.Value("Keep")).Where(p => p.Key.Length > 0)) values[k] = v;
        var id = form.Value("ID").Trim();
        _loaded.Remove(JobsTab);
        await Call($"Add {kind} job {id}", (c, ct) => c.CreateBackupJobAsync(kind, id, values, ct));
    }

    [RelayCommand]
    async Task RemoveJob(PbsJobRow? row)
    {
        if ((row ?? SelectedJob) is not { } j) return;
        if (!await Ui.ConfirmAsync("Remove job", $"Remove the {j.Kind.ToLowerInvariant()} job {j.Name}?", "Remove", danger: true)) return;
        _loaded.Remove(JobsTab);
        await Call($"Remove {j.Kind.ToLowerInvariant()} job {j.Name}", (c, ct) => c.DeleteBackupJobAsync(j.Job.Kind, j.Name, ct));
    }
}
