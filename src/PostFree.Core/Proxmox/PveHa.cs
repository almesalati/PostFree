using System.Globalization;
using System.Text.Json;

namespace PostFree.Core.Proxmox;

/// <summary>A guest under HA ("vm:100", "ct:101"): the state HA keeps it in, its group, restart and relocate tries.</summary>
public sealed record PveHaResource(string Sid, IReadOnlyDictionary<string, string> All)
{
    public string? Get(string key) => All.GetValueOrDefault(key) is { Length: > 0 } v ? v : null;
    public string State => Get("state") ?? "started";
    public int VmId => int.TryParse(Sid.AsSpan(Sid.IndexOf(':') + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0;
}

/// <summary>An HA group: the nodes (with priorities, "pve1:2,pve2") its guests may run on.</summary>
public sealed record PveHaGroup(string Group, string Nodes, bool Restricted, bool NoFailback, string? Comment);

/// <summary>
/// An HA rule (Proxmox 9, in place of groups): "node-affinity" keeps its resources on (strict: only on) its nodes, by priority;
/// "resource-affinity" keeps its resources together (positive) or apart (negative).
/// </summary>
public sealed record PveHaRule(string Rule, string Type, IReadOnlyDictionary<string, string> All)
{
    public string? Get(string key) => All.GetValueOrDefault(key) is { Length: > 0 } v ? v : null;
    public string Resources => Get("resources") ?? "";
    public bool Disabled => Get("disable") == "1";
}

/// <summary>A line of HA's live status: the quorum, the manager, a node's local resource manager, or a service with its state.</summary>
public sealed record PveHaStatus(string Id, string Type, string? Status, string? Node, string? Sid, string? CrmState, string? RequestState);

/// <summary>A storage replication job ("100-0": guest 100's first) to <see cref="Target"/>, with its last run when the source node reported it.</summary>
public sealed record PveReplication(string Id, int Guest, string Target, string Schedule, string? Rate, string? Comment, bool Disabled, string? Source)
{
    public DateTimeOffset? LastSync { get; init; }
    public DateTimeOffset? NextSync { get; init; }
    public double? Duration { get; init; }
    public int FailCount { get; init; }
    public string? Error { get; init; }
}

public static class PveHa
{
    public static IReadOnlyList<string> States { get; } = ["started", "stopped", "disabled", "ignored"];

    /// <summary>HA's id of a guest: "vm:100" or "ct:101".</summary>
    public static string Sid(PveGuest guest) => $"{(guest.Kind == PveGuestKind.Qemu ? "vm" : "ct")}:{guest.VmId}";
}

public sealed partial class PveClient
{
    static DateTimeOffset? Unix(string? s) => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) && t > 0 ? DateTimeOffset.FromUnixTimeSeconds(t) : null;

    // ---- HA ----

    public async Task<PveHaResource[]> HaResourcesAsync(CancellationToken ct)
    {
        var data = await GetAsync("cluster/ha/resources", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(Flat).Select(a => new PveHaResource(a.GetValueOrDefault("sid", ""), a)).Where(r => r.Sid.Length > 0).OrderBy(r => r.VmId)];
    }

    public async Task<PveHaStatus[]> HaStatusAsync(CancellationToken ct)
    {
        var data = await GetAsync("cluster/ha/status/current", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveHaStatus(Str(e, "id") ?? "", Str(e, "type") ?? "", Str(e, "status"), Str(e, "node"), Str(e, "sid"), Str(e, "crm_state"), Str(e, "request_state")))];
    }

    /// <summary>Puts a guest under HA (<paramref name="values"/>: sid, state, group, max_restart, max_relocate, comment).</summary>
    public async Task CreateHaResourceAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, "cluster/ha/resources", values, ct).ConfigureAwait(false);

    public async Task UpdateHaResourceAsync(string sid, IReadOnlyDictionary<string, string> values, IReadOnlyList<string> delete, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [.. values];
        if (delete.Count > 0) form.Add(P("delete", string.Join(',', delete)));
        await CallAsync(HttpMethod.Put, $"cluster/ha/resources/{E(sid)}", form, ct).ConfigureAwait(false);
    }

    /// <summary>Takes a guest out of HA (the guest stays as it is).</summary>
    public async Task DeleteHaResourceAsync(string sid, CancellationToken ct) => await CallAsync(HttpMethod.Delete, $"cluster/ha/resources/{E(sid)}", null, ct).ConfigureAwait(false);

    /// <summary>Asks HA to move a guest to <paramref name="node"/>: live (migrate) or by restarting it there (<paramref name="relocate"/>).</summary>
    public async Task HaMoveAsync(string sid, string node, bool relocate, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, $"cluster/ha/resources/{E(sid)}/{(relocate ? "relocate" : "migrate")}", [P("node", node)], ct).ConfigureAwait(false);

    public async Task<PveHaGroup[]> HaGroupsAsync(CancellationToken ct)
    {
        var data = await GetAsync("cluster/ha/groups", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveHaGroup(Str(e, "group") ?? "", Str(e, "nodes") ?? "", Str(e, "restricted") == "1", Str(e, "nofailback") == "1", Str(e, "comment")))
            .Where(g => g.Group.Length > 0).OrderBy(g => g.Group, StringComparer.Ordinal)];
    }

    /// <summary>Adds or (<paramref name="create"/> false) changes an HA group.</summary>
    public async Task SaveHaGroupAsync(string group, string nodes, bool restricted, bool noFailback, string? comment, bool create, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [P("nodes", nodes), P("restricted", restricted), P("nofailback", noFailback), P("comment", comment ?? "")];
        if (create) await CallAsync(HttpMethod.Post, "cluster/ha/groups", [P("group", group), P("type", "group"), .. form], ct).ConfigureAwait(false);
        else await CallAsync(HttpMethod.Put, $"cluster/ha/groups/{E(group)}", form, ct).ConfigureAwait(false);
    }

    public async Task DeleteHaGroupAsync(string group, CancellationToken ct) => await CallAsync(HttpMethod.Delete, $"cluster/ha/groups/{E(group)}", null, ct).ConfigureAwait(false);

    // ---- HA rules (Proxmox 9) ----

    public async Task<PveHaRule[]> HaRulesAsync(CancellationToken ct)
    {
        var data = await GetAsync("cluster/ha/rules", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(Flat).Select(a => new PveHaRule(a.GetValueOrDefault("rule", ""), a.GetValueOrDefault("type", ""), a))
            .Where(r => r.Rule.Length > 0).OrderBy(r => r.Rule, StringComparer.Ordinal)];
    }

    /// <summary>Adds a rule (<paramref name="values"/>: type, resources, and nodes and strict, or affinity; comment, disable).</summary>
    public async Task CreateHaRuleAsync(string rule, IReadOnlyDictionary<string, string> values, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, "cluster/ha/rules", [P("rule", rule), .. values], ct).ConfigureAwait(false);

    /// <summary>Changes a rule (<paramref name="values"/> holds its type, which Proxmox asks for) and deletes <paramref name="delete"/>.</summary>
    public async Task UpdateHaRuleAsync(string rule, IReadOnlyDictionary<string, string> values, IReadOnlyList<string> delete, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [.. values];
        if (delete.Count > 0) form.Add(P("delete", string.Join(',', delete)));
        await CallAsync(HttpMethod.Put, $"cluster/ha/rules/{E(rule)}", form, ct).ConfigureAwait(false);
    }

    public async Task DeleteHaRuleAsync(string rule, CancellationToken ct) => await CallAsync(HttpMethod.Delete, $"cluster/ha/rules/{E(rule)}", null, ct).ConfigureAwait(false);

    // ---- Replication ----

    /// <summary>The replication jobs, with the last and next run each source node in <paramref name="nodes"/> reports.</summary>
    public async Task<PveReplication[]> ReplicationsAsync(IEnumerable<string> nodes, CancellationToken ct)
    {
        var data = await GetAsync("cluster/replication", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        var states = await Task.WhenAll(nodes.Select(async n =>
        {
            try { return Items(await GetAsync($"nodes/{E(n)}/replication", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false)).ToArray(); }
            catch (PveApiException) { return []; } // an offline node
        })).ConfigureAwait(false);
        var byId = states.SelectMany(s => s).Where(e => Str(e, "id") is not null).GroupBy(e => Str(e, "id")!).ToDictionary(g => g.Key, g => g.First());
        return [.. Items(data).Select(e =>
        {
            var id = Str(e, "id") ?? "";
            var job = new PveReplication(id, int.TryParse(Str(e, "guest"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var g) ? g : 0, Str(e, "target") ?? "",
                Str(e, "schedule") ?? "*/15", Str(e, "rate"), Str(e, "comment"), Str(e, "disable") == "1", Str(e, "source"));
            return byId.TryGetValue(id, out var s)
                ? job with
                {
                    LastSync = Unix(Str(s, "last_sync")), NextSync = Unix(Str(s, "next_sync")),
                    Duration = double.TryParse(Str(s, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null,
                    FailCount = int.TryParse(Str(s, "fail_count"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var f) ? f : 0, Error = Str(s, "error"),
                }
                : job;
        }).Where(j => j.Id.Length > 0).OrderBy(j => j.Guest).ThenBy(j => j.Id, StringComparer.Ordinal)];
    }

    /// <summary>Adds a job (id "&lt;vmid&gt;-&lt;n&gt;"; <paramref name="values"/>: target, schedule, rate, comment).</summary>
    public async Task CreateReplicationAsync(string id, IReadOnlyDictionary<string, string> values, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, "cluster/replication", [P("id", id), P("type", "local"), .. values], ct).ConfigureAwait(false);

    public async Task UpdateReplicationAsync(string id, IReadOnlyDictionary<string, string> values, IReadOnlyList<string> delete, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [.. values];
        if (delete.Count > 0) form.Add(P("delete", string.Join(',', delete)));
        await CallAsync(HttpMethod.Put, $"cluster/replication/{E(id)}", form, ct).ConfigureAwait(false);
    }

    /// <summary>Removes a job; Proxmox then cleans the replicated volumes up on the target.</summary>
    public async Task DeleteReplicationAsync(string id, CancellationToken ct) => await CallAsync(HttpMethod.Delete, $"cluster/replication/{E(id)}", null, ct).ConfigureAwait(false);

    /// <summary>Runs a job at once, on its source node.</summary>
    public async Task RunReplicationAsync(string node, string id, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, $"nodes/{E(node)}/replication/{E(id)}/schedule_now", null, ct).ConfigureAwait(false);
}
