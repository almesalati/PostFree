using System.Globalization;
using System.Text.Json;

namespace PostFree.Core.Proxmox;

/// <summary>A scheduled backup job of the datacenter (<c>/cluster/backup</c>): its id and every key as text.</summary>
public sealed record PveBackupJob(string Id, IReadOnlyDictionary<string, string> All)
{
    public string? Get(string key) => All.GetValueOrDefault(key) is { Length: > 0 } v ? v : null;
    public bool Enabled => Get("enabled") != "0";
    public string Schedule => Get("schedule") ?? Get("starttime") ?? "";
    public bool AllGuests => Get("all") == "1";

    /// <summary>The guest ids it names ("vmid"), or those it leaves out ("exclude") when it backs up all.</summary>
    public IReadOnlyList<int> Ids => PveBackupJobs.ParseIds(AllGuests ? Get("exclude") : Get("vmid")) ?? [];

    public DateTimeOffset? NextRun => long.TryParse(Get("next-run"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? DateTimeOffset.FromUnixTimeSeconds(t) : null;

    /// <summary>"All guests", "All but 100, 101", "Guests 100, 101", "Pool web".</summary>
    public string Selection => Get("pool") is { } pool ? $"Pool {pool}"
        : AllGuests ? Ids.Count > 0 ? $"All but {string.Join(", ", Ids)}" : "All guests"
        : $"Guests {string.Join(", ", Ids)}";
}

public static class PveBackupJobs
{
    /// <summary>The keys the job form sets: an edit sends those that changed and deletes those emptied.</summary>
    public static IReadOnlyList<string> FormKeys { get; } =
        ["schedule", "storage", "mode", "compress", "enabled", "all", "vmid", "exclude", "pool", "node", "prune-backups", "notes-template", "mailto", "comment"];

    /// <summary>A job's keys that aren't vzdump's (Run now leaves them out).</summary>
    static readonly HashSet<string> JobOnly = ["id", "type", "schedule", "starttime", "dow", "enabled", "comment", "next-run", "repeat-missed", "node"];

    /// <summary>"100 101,102" as ids; null when a part isn't a guest id (a number from 100).</summary>
    public static IReadOnlyList<int>? ParseIds(string? text)
    {
        List<int> ids = [];
        foreach (var part in (text ?? "").Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id < 100) return null;
            if (!ids.Contains(id)) ids.Add(id);
        }
        return ids;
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

    /// <summary>
    /// Run now, as the Proxmox UI does it: vzdump on each node with the job's settings. A job naming guests runs on the nodes they are
    /// on (with their ids there); one for all guests or a pool runs on every node given (the job's own node only, when it has one).
    /// </summary>
    public static IReadOnlyList<(string Node, Dictionary<string, string> Args)> RunNow(PveBackupJob job, IReadOnlyList<string> onlineNodes, IReadOnlyDictionary<int, string> guestNodes)
    {
        Dictionary<string, string> args = job.All.Where(kv => !JobOnly.Contains(kv.Key) && kv.Value.Length > 0).ToDictionary(kv => kv.Key, kv => kv.Value);
        var nodes = job.Get("node") is { } only ? onlineNodes.Where(n => n == only).ToList() : [.. onlineNodes];
        if (job.AllGuests || job.Get("pool") is not null) return [.. nodes.Select(n => (n, new Dictionary<string, string>(args)))];
        return [.. job.Ids.Where(guestNodes.ContainsKey).GroupBy(id => guestNodes[id]).Where(g => nodes.Contains(g.Key)).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (g.Key, new Dictionary<string, string>(args) { ["vmid"] = string.Join(',', g) }))];
    }
}

public sealed partial class PveClient
{
    /// <summary>A job's value as text: an option object ("prune-backups": {"keep-last": 3}) as Proxmox writes it, "keep-last=3".</summary>
    static string JobValue(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString()!,
        JsonValueKind.Object => string.Join(',', v.EnumerateObject().Select(p => $"{p.Name}={(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText())}")),
        _ => v.GetRawText(),
    };

    public async Task<PveBackupJob[]> BackupJobsAsync(CancellationToken ct)
    {
        var data = await GetAsync("cluster/backup", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Where(e => e.ValueKind == JsonValueKind.Object)
            .Select(e => e.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).ToDictionary(p => p.Name, p => JobValue(p.Value), StringComparer.Ordinal))
            .Select(all => new PveBackupJob(all.GetValueOrDefault("id", ""), all))
            .OrderBy(j => j.Schedule, StringComparer.Ordinal).ThenBy(j => j.Id, StringComparer.Ordinal)];
    }

    public async Task CreateBackupJobAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, "cluster/backup", values, ct).ConfigureAwait(false);

    public async Task UpdateBackupJobAsync(string id, IReadOnlyDictionary<string, string> values, IReadOnlyList<string> delete, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [.. values];
        if (delete.Count > 0) form.Add(P("delete", string.Join(',', delete)));
        await CallAsync(HttpMethod.Put, $"cluster/backup/{E(id)}", form, ct).ConfigureAwait(false);
    }

    public async Task DeleteBackupJobAsync(string id, CancellationToken ct) => await CallAsync(HttpMethod.Delete, $"cluster/backup/{E(id)}", null, ct).ConfigureAwait(false);

    /// <summary>The guests no backup job covers: "name (vmid)".</summary>
    public async Task<IReadOnlyList<string>> NotBackedUpAsync(CancellationToken ct)
    {
        var data = await GetAsync("cluster/backup-info/not-backed-up", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => (Id: int.TryParse(Str(e, "vmid"), out var id) ? id : 0, Name: Str(e, "name"))).OrderBy(g => g.Id).Select(g => g.Name is { Length: > 0 } n ? $"{n} ({g.Id})" : $"{g.Id}")];
    }

    /// <summary>vzdump on a node with <paramref name="args"/> (vmid or all, storage, mode, compress…); the task's UPID.</summary>
    public Task<string> VzdumpAsync(string node, IReadOnlyDictionary<string, string> args, CancellationToken ct) =>
        TaskAsync(HttpMethod.Post, $"nodes/{E(node)}/vzdump", args, ct);
}
