using System.Globalization;
using System.Text.Json;

namespace PostFree.Core.Proxmox;

/// <summary>A Backup Server datastore with its usage (<c>/status/datastore-usage</c>); Total null when it couldn't be read (<see cref="Error"/>).</summary>
public sealed record PbsDatastore(string Store, long? Total, long? Used, long? Available, DateTimeOffset? EstimatedFull, string? Error, string? Comment = null, string? Maintenance = null);

/// <summary>A backup snapshot: "vm/100/2026-11-12T02:00:00Z", its size, verification, protection, comment and owner.</summary>
public sealed record PbsSnapshot(string Type, string Id, DateTimeOffset Time, long? Size, string? Verified, bool Protected, string? Comment, string? Owner)
{
    public string Group => $"{Type}/{Id}";
    public string Path => $"{Type}/{Id}/{Time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)}";
}

/// <summary>A scheduled Backup Server job (sync, verify or prune): its id, datastore, schedule, last run and next.</summary>
public sealed record PbsJob(string Kind, string Id, IReadOnlyDictionary<string, string> All)
{
    public string? Get(string key) => All.GetValueOrDefault(key) is { Length: > 0 } v ? v : null;
    public string Store => Get("store") ?? "";
    public string Schedule => Get("schedule") ?? "";
    public DateTimeOffset? NextRun => long.TryParse(Get("next-run"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? DateTimeOffset.FromUnixTimeSeconds(t) : null;
    public string? LastState => Get("last-run-state");
    public bool Disabled => Get("disable") == "1";
}

/// <summary>The Proxmox Backup Server API (<see cref="PveTarget.IsBackupServer"/>): datastores, their snapshots, garbage collection, verify, prune, jobs, tasks.</summary>
public sealed partial class PveClient
{
    static long? Long(JsonElement e, string key) => long.TryParse(Str(e, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    static (string Key, string? Value)[] Ns(string? ns) => [("ns", string.IsNullOrEmpty(ns) ? null : ns)];

    /// <summary>The Backup Server's tasks (its own fields mapped onto <see cref="PveTask"/>), newest first.</summary>
    async Task<PveTask[]> BackupServerTasksAsync(CancellationToken ct)
    {
        var data = await GetAsync("nodes/localhost/tasks?limit=200", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveTask
        {
            Upid = Str(e, "upid") ?? "", Node = Str(e, "node") ?? "localhost", Type = Str(e, "worker_type"), Id = Str(e, "worker_id"), User = Str(e, "user"),
            StartTime = Long(e, "starttime"), EndTime = Long(e, "endtime"), Status = Str(e, "status"),
        }).Where(t => t.Upid.Length > 0).OrderByDescending(t => t.StartTime)];
    }

    /// <summary>Every datastore with its usage and comment.</summary>
    public async Task<PbsDatastore[]> DatastoresAsync(CancellationToken ct)
    {
        var usage = GetAsync("status/datastore-usage", PveJsonContext.Default.PveDataJsonElement, ct);
        var list = GetAsync("admin/datastore", PveJsonContext.Default.PveDataJsonElement, ct);
        var info = Items(await list.ConfigureAwait(false)).ToDictionary(e => Str(e, "store") ?? "", e => (Comment: Str(e, "comment"), Maintenance: Str(e, "maintenance")));
        return [.. Items(await usage.ConfigureAwait(false)).Select(e =>
        {
            var store = Str(e, "store") ?? "";
            var (comment, maintenance) = info.GetValueOrDefault(store);
            return new PbsDatastore(store, Long(e, "total"), Long(e, "used"), Long(e, "avail"),
                Long(e, "estimated-full-date") is { } full and > 0 ? DateTimeOffset.FromUnixTimeSeconds(full) : null, Str(e, "error"), comment, maintenance);
        }).Where(d => d.Store.Length > 0).OrderBy(d => d.Store, StringComparer.Ordinal)];
    }

    /// <summary>A datastore's namespaces ("" is the root), Backup Server 2.2 on.</summary>
    public async Task<IReadOnlyList<string>> NamespacesAsync(string store, CancellationToken ct)
    {
        try
        {
            var data = await GetAsync($"admin/datastore/{E(store)}/namespace", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
            return [.. Items(data).Select(e => Str(e, "ns") ?? "").Distinct().Order(StringComparer.Ordinal)];
        }
        catch (PveApiException ex) when ((int)ex.Status is 400 or 404 or 501) { return [""]; }
    }

    /// <summary>The snapshots in a datastore's namespace, newest first.</summary>
    public async Task<PbsSnapshot[]> SnapshotsAsync(string store, string? ns, CancellationToken ct)
    {
        var data = await GetAsync(Query($"admin/datastore/{E(store)}/snapshots", Ns(ns)), PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PbsSnapshot(Str(e, "backup-type") ?? "", Str(e, "backup-id") ?? "", DateTimeOffset.FromUnixTimeSeconds(Long(e, "backup-time") ?? 0),
            Long(e, "size"), e.TryGetProperty("verification", out var v) ? Str(v, "state") : null, Str(e, "protected") is "1" or "true", Str(e, "comment"), Str(e, "owner")))
            .OrderByDescending(s => s.Time)];
    }

    static List<KeyValuePair<string, string>> SnapshotForm(PbsSnapshot s, string? ns)
    {
        List<KeyValuePair<string, string>> form = [P("backup-type", s.Type), P("backup-id", s.Id), P("backup-time", s.Time.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture))];
        if (!string.IsNullOrEmpty(ns)) form.Add(P("ns", ns));
        return form;
    }

    public async Task DeleteSnapshotAsync(string store, PbsSnapshot s, string? ns, CancellationToken ct) =>
        await CallAsync(HttpMethod.Delete, Query($"admin/datastore/{E(store)}/snapshots", [.. SnapshotForm(s, ns).Select(p => (p.Key, (string?)p.Value))]), null, ct).ConfigureAwait(false);

    public async Task SetSnapshotProtectedAsync(string store, PbsSnapshot s, string? ns, bool isProtected, CancellationToken ct) =>
        await CallAsync(HttpMethod.Put, $"admin/datastore/{E(store)}/protected", [.. SnapshotForm(s, ns), P("protected", isProtected)], ct).ConfigureAwait(false);

    public async Task SetSnapshotNotesAsync(string store, PbsSnapshot s, string? ns, string notes, CancellationToken ct) =>
        await CallAsync(HttpMethod.Put, $"admin/datastore/{E(store)}/notes", [.. SnapshotForm(s, ns), P("notes", notes)], ct).ConfigureAwait(false);

    /// <summary>Garbage collection: frees the chunks no snapshot uses any more. The task's UPID.</summary>
    public Task<string> GarbageCollectAsync(string store, CancellationToken ct) => TaskAsync(HttpMethod.Post, $"admin/datastore/{E(store)}/gc", null, ct);

    /// <summary>Verifies a datastore's snapshots (or one); <paramref name="skipVerified"/> leaves those verified already. The task's UPID.</summary>
    public Task<string> VerifyAsync(string store, string? ns, bool skipVerified, CancellationToken ct, PbsSnapshot? only = null)
    {
        List<KeyValuePair<string, string>> form = [P("ignore-verified", skipVerified)];
        if (!string.IsNullOrEmpty(ns)) form.Add(P("ns", ns));
        if (only is not null) form.AddRange(SnapshotForm(only, null));
        return TaskAsync(HttpMethod.Post, $"admin/datastore/{E(store)}/verify", form, ct);
    }

    /// <summary>Prunes a datastore (Backup Server 2.2 on) with <paramref name="keep"/> ("keep-last=3,keep-daily=7"); <paramref name="dryRun"/> only logs. The task's UPID.</summary>
    public Task<string> PruneDatastoreAsync(string store, string? ns, string keep, bool dryRun, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [.. PveOptions.Parse(keep).Where(p => p.Key.Length > 0), P("dry-run", dryRun)];
        if (!string.IsNullOrEmpty(ns)) form.Add(P("ns", ns));
        return TaskAsync(HttpMethod.Post, $"admin/datastore/{E(store)}/prune-datastore", form, ct);
    }

    /// <summary>Makes a datastore in a directory of the server (with its garbage collection schedule); the task's UPID.</summary>
    public Task<string> CreateDatastoreAsync(string name, string path, string? gcSchedule, string? comment, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [P("name", name), P("path", path)];
        if (gcSchedule is { Length: > 0 }) form.Add(P("gc-schedule", gcSchedule));
        if (comment is { Length: > 0 }) form.Add(P("comment", comment));
        return TaskAsync(HttpMethod.Post, "config/datastore", form, ct);
    }

    /// <summary>Removes a datastore from the configuration (<paramref name="destroyData"/>: its backups too); a UPID when it runs as a task.</summary>
    public Task<string?> RemoveDatastoreAsync(string name, bool destroyData, CancellationToken ct) =>
        CallAsync(HttpMethod.Delete, $"config/datastore/{E(name)}?destroy-data={(destroyData ? 1 : 0)}", null, ct);

    // ---- Jobs ----

    /// <summary>The jobs of a kind ("sync", "verify", "prune"), with their last and next run; prune jobs come with Backup Server 2.2.</summary>
    public async Task<PbsJob[]> BackupJobsAsync(string kind, CancellationToken ct)
    {
        try
        {
            var data = await GetAsync($"admin/{kind}", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
            return [.. Items(data).Select(e => e.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).ToDictionary(p => p.Name, p => JobValue(p.Value), StringComparer.Ordinal))
                .Select(a => new PbsJob(kind, a.GetValueOrDefault("id", ""), a)).Where(j => j.Id.Length > 0).OrderBy(j => j.Id, StringComparer.Ordinal)];
        }
        catch (PveApiException ex) when ((int)ex.Status is 404 or 501) { return []; }
    }

    public Task<string> RunBackupJobAsync(string kind, string id, CancellationToken ct) => TaskAsync(HttpMethod.Post, $"admin/{kind}/{E(id)}/run", null, ct);

    /// <summary>Adds a verify or prune job (<paramref name="values"/>: store, schedule, and the kind's keys).</summary>
    public async Task CreateBackupJobAsync(string kind, string id, IReadOnlyDictionary<string, string> values, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, $"config/{kind}", [P("id", id), .. values], ct).ConfigureAwait(false);

    public async Task DeleteBackupJobAsync(string kind, string id, CancellationToken ct) => await CallAsync(HttpMethod.Delete, $"config/{kind}/{E(id)}", null, ct).ConfigureAwait(false);
}
