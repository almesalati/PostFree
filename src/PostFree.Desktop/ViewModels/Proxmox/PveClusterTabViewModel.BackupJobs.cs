using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>A scheduled backup job in the Datacenter tab.</summary>
public sealed record PveBackupJobRow(PveBackupJob Job)
{
    public string Name => Job.Get("comment") ?? Job.Id;
    public string Schedule => Job.Schedule;
    public string Selection => Job.Selection;
    public string Detail => string.Join(" · ", new[]
    {
        $"to {Job.Get("storage") ?? "?"}", Job.Get("mode") ?? "snapshot", Job.Get("compress") is { } c && c != "0" ? c : "uncompressed",
        Job.Get("prune-backups") is { } keep ? $"keep {keep}" : null, Job.Get("node") is { } node ? $"on {node}" : null,
    }.Where(x => x is not null));
    public string NextRun => Job.Enabled && Job.NextRun is { } t ? $"next {t.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}" : "";
    public bool IsDisabled => !Job.Enabled;
}

/// <summary>The Datacenter tab's Backup jobs: the cluster's scheduled vzdump jobs (add, edit, enable or disable, run now, remove) and the guests no job covers.</summary>
public sealed partial class PveClusterTabViewModel
{
    [ObservableProperty] public partial IReadOnlyList<PveBackupJobRow> BackupJobs { get; private set; } = [];
    [ObservableProperty] public partial PveBackupJobRow? SelectedJob { get; set; }
    [ObservableProperty] public partial string? NotBackedUp { get; private set; }

    async Task RefreshJobsAsync(PveClient client)
    {
        var jobs = client.BackupJobsAsync(CancellationToken.None);
        var missing = client.NotBackedUpAsync(CancellationToken.None);
        var keep = SelectedJob?.Job.Id;
        BackupJobs = [.. (await jobs).Select(j => new PveBackupJobRow(j))];
        SelectedJob = BackupJobs.FirstOrDefault(j => j.Job.Id == keep);
        var m = await missing;
        NotBackedUp = m.Count == 0 ? "Every guest is in a backup job." : $"In no backup job: {string.Join(", ", m)}";
    }

    Task<bool> SaveJobAsync(string what, Func<PveClient, CancellationToken, Task> save)
    {
        _jobsStale = true;
        return RunAsync(null, "", what, async (client, ct) =>
        {
            await save(client, ct);
            return null;
        });
    }

    const string JobSchedule = "Schedule", JobStorage = "Storage", Guests = "Guests", Ids = "Guest ids", Pool = "Pool", JobNode = "Node", Mode = "Mode",
        Compression = "Compression", JobKeep = "Keep", Notes = "Notes", Mail = "Email to", Comment = "Comment", JobEnabled = "Enabled";
    const string AllGuests = "All guests", TheseGuests = "These guests", AllBut = "All but these guests", PoolGuests = "A pool's guests", AnyNode = "(every node)";
    static readonly string[] Selections = [AllGuests, TheseGuests, AllBut, PoolGuests], Modes = ["snapshot", "suspend", "stop"], Compressions = ["zstd", "lzo", "gzip", "none"];

    /// <summary>The job form, filled from <paramref name="job"/>; the keys it asks for (<see cref="PveBackupJobs.FormKeys"/>), or null when cancelled.</summary>
    async Task<Dictionary<string, string>?> JobFormAsync(PveBackupJob? job)
    {
        if (Session is not { } s) return null;
        string[] storages;
        try
        {
            var configs = StorageConfigs.Count > 0 ? StorageConfigs.Select(r => r.Config) : await Proxmox.Client(s).StorageConfigsAsync(CancellationToken.None);
            storages = [.. configs.Where(c => c.Content.Split(',').Contains("backup")).Select(c => c.Storage)];
        }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex))
        {
            _ = Ui.AlertAsync("Backup job", ex.Message);
            return null;
        }
        if (storages.Length == 0)
        {
            _ = Ui.AlertAsync("Backup job", "No storage holds backups yet: add one in Storage (or edit one's content: add backup).");
            return null;
        }
        var selection = job is null ? AllGuests : job.Get("pool") is not null ? PoolGuests : job.AllGuests ? job.Ids.Count > 0 ? AllBut : AllGuests : TheseGuests;
        var storage = job?.Get("storage") ?? storages[0];
        var compress = job?.Get("compress") is { } c ? c == "0" ? "none" : c : "zstd";
        string[] nodes = [AnyNode, .. s.Nodes];
        var form = new BrokerFormViewModel(job is null ? "Add backup job" : $"Backup job {job.Id}", job is null ? "Add" : "Save",
            "Runs on Proxmox's schedule (a calendar event): 21:00 every day, sat 02:00, mon..fri 22:30, *-*-1 03:00 on the 1st.")
        {
            BrokerField.Text(JobSchedule, job?.Schedule ?? "21:00", "21:00", mono: true),
            BrokerField.Choice(JobStorage, storages.Contains(storage) ? storages : [.. storages, storage], storage),
            BrokerField.Choice(Guests, Selections, selection),
            BrokerField.Text(Ids, string.Join(' ', job?.Ids ?? []), "100 101", "For these guests, or all but them"),
            BrokerField.Text(Pool, job?.Get("pool") ?? "", "web", "For a pool's guests"),
            BrokerField.Choice(JobNode, nodes.Contains(job?.Get("node") ?? AnyNode) ? nodes : [.. nodes, job!.Get("node")!], job?.Get("node") ?? AnyNode, "Only the guests on this node"),
            BrokerField.Choice(Mode, Modes, job?.Get("mode") ?? "snapshot", "snapshot: while it runs; suspend: pauses it briefly; stop: shuts it down for the backup"),
            BrokerField.Choice(Compression, Compressions, Compressions.Contains(compress) ? compress : "zstd"),
            BrokerField.Text(JobKeep, job?.Get("prune-backups") ?? "", "keep-last=3,keep-daily=7,keep-weekly=4", "Blank: the storage's retention"),
            BrokerField.Text(Notes, job?.Get("notes-template") ?? "{{guestname}}", help: "Shown with each backup; {{guestname}}, {{node}}, {{vmid}}, {{cluster}} are filled in"),
            BrokerField.Text(Mail, job?.Get("mailto") ?? "", "ops@example.com", "Optional: who hears about it"),
            BrokerField.Text(Comment, job?.Get("comment") ?? "", help: "Optional: what the job is for (its name in the list)"),
            BrokerField.Check(JobEnabled, job?.Enabled ?? true),
        };
        form.Validate = f => f.Value(JobSchedule).Trim().Length == 0 ? "Give it a schedule, such as 21:00."
            : f.Value(Guests) is TheseGuests or AllBut && PveBackupJobs.ParseIds(f.Value(Ids)) is not { Count: > 0 } ? "Guest ids: numbers from 100, separated by spaces."
            : f.Value(Guests) == PoolGuests && f.Value(Pool).Trim().Length == 0 ? "Name the pool."
            : null;
        if (await Ui.ShowDialogAsync(form) != true) return null;
        var ids = string.Join(',', PveBackupJobs.ParseIds(form.Value(Ids)) ?? []);
        var guests = form.Value(Guests);
        return new()
        {
            ["schedule"] = form.Value(JobSchedule).Trim(),
            ["storage"] = form.Value(JobStorage),
            ["mode"] = form.Value(Mode),
            ["compress"] = form.Value(Compression) == "none" ? "0" : form.Value(Compression),
            ["enabled"] = form.Checked(JobEnabled) ? "1" : "0",
            ["all"] = guests is AllGuests or AllBut ? "1" : "",
            ["vmid"] = guests == TheseGuests ? ids : "",
            ["exclude"] = guests == AllBut ? ids : "",
            ["pool"] = guests == PoolGuests ? form.Value(Pool).Trim() : "",
            ["node"] = form.Value(JobNode) is var n && n != AnyNode ? n : "",
            ["prune-backups"] = form.Value(JobKeep).Trim(),
            ["notes-template"] = form.Value(Notes).Trim(),
            ["mailto"] = form.Value(Mail).Trim(),
            ["comment"] = form.Value(Comment).Trim(),
        };
    }

    [RelayCommand]
    async Task AddJob()
    {
        if (await JobFormAsync(null) is not { } want) return;
        var (set, _) = PveBackupJobs.Changes(null, want, PveBackupJobs.FormKeys);
        await SaveJobAsync("Add backup job", (client, ct) => client.CreateBackupJobAsync(set, ct));
    }

    [RelayCommand]
    async Task EditJob(PveBackupJobRow? row)
    {
        if ((row ?? SelectedJob) is not { } r || await JobFormAsync(r.Job) is not { } want) return;
        var (set, delete) = PveBackupJobs.Changes(r.Job.All, want, PveBackupJobs.FormKeys);
        if (set.Count + delete.Count == 0) return;
        await SaveJobAsync($"Backup job {r.Job.Id}", (client, ct) => client.UpdateBackupJobAsync(r.Job.Id, set, delete, ct));
    }

    [RelayCommand]
    Task ToggleJob(PveBackupJobRow? row) => (row ?? SelectedJob) is { } r
        ? SaveJobAsync($"{(r.IsDisabled ? "Enable" : "Disable")} backup job {r.Name}", (client, ct) =>
            client.UpdateBackupJobAsync(r.Job.Id, new Dictionary<string, string> { ["enabled"] = r.IsDisabled ? "1" : "0" }, [], ct))
        : Task.CompletedTask;

    [RelayCommand]
    async Task RemoveJob(PveBackupJobRow? row)
    {
        if ((row ?? SelectedJob) is not { } r) return;
        if (!await Ui.ConfirmAsync("Remove backup job", $"Remove the backup job \"{r.Name}\" ({r.Schedule}, {r.Selection})? The backups it made stay.", "Remove", danger: true)) return;
        await SaveJobAsync($"Remove backup job {r.Name}", (client, ct) => client.DeleteBackupJobAsync(r.Job.Id, ct));
    }

    /// <summary>Runs the job now on the nodes it covers (vzdump on each, as the Proxmox UI does); each node's backup is a task.</summary>
    [RelayCommand]
    async Task RunJob(PveBackupJobRow? row)
    {
        if ((row ?? SelectedJob) is not { } r || Session is not { } s) return;
        string[] online = [.. s.Resources.Where(x => x.Type == "node" && x.Status == "online" && x.Node is not null).Select(x => x.Node!)];
        var guests = s.Guests.Where(g => g is { Node: not null, VmId: not null }).GroupBy(g => g.VmId!.Value).ToDictionary(g => g.Key, g => g.First().Node!);
        var plan = PveBackupJobs.RunNow(r.Job, online, guests);
        if (plan.Count == 0)
        {
            _ = Ui.AlertAsync("Run backup job", "None of the job's guests is on an online node.");
            return;
        }
        if (!await Ui.ConfirmAsync("Run backup job", $"Back up {char.ToLowerInvariant(r.Selection[0])}{r.Selection[1..]} now to {r.Job.Get("storage")}, on {string.Join(", ", plan.Select(p => p.Node))}?", "Run now")) return;
        _jobsStale = true;
        var runs = plan.Select(p => Proxmox.RunTaskAsync(s, null, "", $"Back up ({r.Name}) on {p.Node}", (client, ct) => client.VzdumpAsync(p.Node, p.Args, ct)!));
        await Task.WhenAll(runs);
        await RefreshCommand.ExecuteAsync(null);
    }
}
