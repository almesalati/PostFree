using System.Globalization;
using System.Text.Json;

namespace PostFree.Core.Proxmox;

/// <summary>Ceph's health and use: HEALTH_OK / WARN / ERR with its checks, space, OSDs up and in, placement groups by state.</summary>
public sealed record PveCephStatus(string Health, IReadOnlyList<string> Checks, long? Used, long? Total, int? Osds, int? OsdsUp, int? OsdsIn, int? Pgs, string? PgStates);

/// <summary>An OSD (a disk in Ceph): its id, host, up or down, in or out, device class and use.</summary>
public sealed record PveCephOsd(int Id, string Name, string? Host, bool Up, bool In, string? DeviceClass, double? UsedPercent, long? Size);

/// <summary>A Ceph pool: replicas, placement groups and autoscaling, CRUSH rule, use and application.</summary>
public sealed record PveCephPool(string Name, int? Size, int? MinSize, int? PgNum, string? Autoscale, string? CrushRule, long? Used, double? UsedPercent, string? Application);

/// <summary>A monitor, manager or metadata server: its name, host and state (quorum, active or standby).</summary>
public sealed record PveCephDaemon(string Kind, string Name, string? Host, string? State, string? Address);

/// <summary>A CephFS file system with its pools.</summary>
public sealed record PveCephFs(string Name, string? DataPool, string? MetadataPool);

/// <summary>A cluster-wide Ceph flag (noout, noscrub…), set or not.</summary>
public sealed record PveCephFlag(string Name, bool Set, string? Description);

/// <summary>Ceph, through the node it runs on (<c>/nodes/{n}/ceph</c>) and the cluster's flags.</summary>
public sealed partial class PveClient
{
    string Ceph(string node) => $"nodes/{E(node)}/ceph";

    static int? Int(JsonElement e, string key) => int.TryParse(Str(e, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>Ceph's status; null when Ceph isn't installed or set up on the node (Proxmox answers an error).</summary>
    public async Task<PveCephStatus?> CephStatusAsync(string node, CancellationToken ct)
    {
        JsonElement d;
        try { d = await GetAsync($"{Ceph(node)}/status", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false); }
        catch (PveApiException ex) when ((int)ex.Status is 400 or 500 or 501) { return null; }
        var health = d.TryGetProperty("health", out var h) ? h : default;
        List<string> checks = [];
        if (health.ValueKind == JsonValueKind.Object && health.TryGetProperty("checks", out var c) && c.ValueKind == JsonValueKind.Object)
            foreach (var check in c.EnumerateObject())
                checks.Add($"{Str(check.Value, "severity") ?? ""} {check.Name}: {(check.Value.TryGetProperty("summary", out var s) ? Str(s, "message") : null) ?? ""}".Trim());
        var pg = d.TryGetProperty("pgmap", out var p) ? p : default;
        // osdmap is flat in recent Ceph, nested ("osdmap": {"osdmap": …}) in older.
        var osd = d.TryGetProperty("osdmap", out var o) ? o.ValueKind == JsonValueKind.Object && o.TryGetProperty("osdmap", out var inner) ? inner : o : default;
        var states = pg.ValueKind == JsonValueKind.Object && pg.TryGetProperty("pgs_by_state", out var by)
            ? string.Join(", ", Items(by).Select(x => $"{Str(x, "count")} {Str(x, "state_name")}")) : null;
        return new(Str(health, "status") ?? "unknown", checks, Long(pg, "bytes_used"), Long(pg, "bytes_total"), Int(osd, "num_osds"), Int(osd, "num_up_osds"), Int(osd, "num_in_osds"),
            Int(pg, "num_pgs"), states);
    }

    /// <summary>Installs Ceph's packages on a node in a terminal (Proxmox's own installer); <see cref="PveTermTarget"/> with this command.</summary>
    public static PveTermTarget CephInstall(string node) => new(node) { Command = "ceph_install" };

    /// <summary>Writes the first Ceph configuration (the public network, optionally a separate cluster network, pool defaults).</summary>
    public async Task CephInitAsync(string node, string network, string? clusterNetwork, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [P("network", network)];
        if (clusterNetwork is { Length: > 0 }) form.Add(P("cluster-network", clusterNetwork));
        await CallAsync(HttpMethod.Post, $"{Ceph(node)}/init", form, ct).ConfigureAwait(false);
    }

    // ---- OSDs ----

    public async Task<PveCephOsd[]> CephOsdsAsync(string node, CancellationToken ct)
    {
        var d = await GetAsync($"{Ceph(node)}/osd", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        List<PveCephOsd> osds = [];
        void Walk(JsonElement e, string? host)
        {
            if (e.ValueKind != JsonValueKind.Object) return;
            var type = Str(e, "type");
            if (type == "host") host = Str(e, "name");
            if (type == "osd" && Int(e, "id") is { } id)
                osds.Add(new(id, Str(e, "name") ?? $"osd.{id}", Str(e, "host") ?? host, Str(e, "status") == "up", Str(e, "in") is "1" or "true", Str(e, "device_class"),
                    double.TryParse(Str(e, "percent_used"), NumberStyles.Float, CultureInfo.InvariantCulture, out var pct) ? pct : null, Long(e, "total_space")));
            if (e.TryGetProperty("children", out var children)) foreach (var child in Items(children)) Walk(child, host);
        }
        Walk(d.ValueKind == JsonValueKind.Object && d.TryGetProperty("root", out var root) ? root : d, null);
        return [.. osds.OrderBy(x => x.Id)];
    }

    /// <summary>Makes an OSD on a free disk (<paramref name="dbDevice"/> / <paramref name="walDevice"/> on a faster one); the task's UPID.</summary>
    public Task<string> CreateCephOsdAsync(string node, string device, CancellationToken ct, string? dbDevice = null, string? walDevice = null, bool encrypted = false, string? deviceClass = null)
    {
        List<KeyValuePair<string, string>> form = [P("dev", device), P("encrypted", encrypted)];
        if (dbDevice is { Length: > 0 }) form.Add(P("db_dev", dbDevice));
        if (walDevice is { Length: > 0 }) form.Add(P("wal_dev", walDevice));
        if (deviceClass is { Length: > 0 }) form.Add(P("crush-device-class", deviceClass));
        return TaskAsync(HttpMethod.Post, $"{Ceph(node)}/osd", form, ct);
    }

    /// <summary>Destroys an OSD (it must be out and down); <paramref name="cleanup"/> wipes its disk. The task's UPID.</summary>
    public Task<string> DestroyCephOsdAsync(string node, int id, bool cleanup, CancellationToken ct) =>
        TaskAsync(HttpMethod.Delete, $"{Ceph(node)}/osd/{id}?cleanup={(cleanup ? 1 : 0)}", null, ct);

    /// <summary>Marks an OSD in (data goes to it) or out (Ceph moves its data away).</summary>
    public async Task SetCephOsdInAsync(string node, int id, bool isIn, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, $"{Ceph(node)}/osd/{id}/{(isIn ? "in" : "out")}", null, ct).ConfigureAwait(false);

    public async Task ScrubCephOsdAsync(string node, int id, bool deep, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, $"{Ceph(node)}/osd/{id}/scrub", [P("deep", deep)], ct).ConfigureAwait(false);

    // ---- Pools ----

    public async Task<PveCephPool[]> CephPoolsAsync(string node, CancellationToken ct)
    {
        var d = await GetAsync($"{Ceph(node)}/pool", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(d).Select(e => new PveCephPool(Str(e, "pool_name") ?? Str(e, "name") ?? "", Int(e, "size"), Int(e, "min_size"), Int(e, "pg_num"), Str(e, "pg_autoscale_mode"),
            Str(e, "crush_rule_name"), Long(e, "bytes_used"),
            double.TryParse(Str(e, "percent_used"), NumberStyles.Float, CultureInfo.InvariantCulture, out var pct) ? pct * (pct <= 1 ? 100 : 1) : null,
            e.TryGetProperty("application_metadata", out var app) && app.ValueKind == JsonValueKind.Object ? string.Join(", ", app.EnumerateObject().Select(x => x.Name)) : null))
            .Where(x => x.Name.Length > 0).OrderBy(x => x.Name, StringComparer.Ordinal)];
    }

    /// <summary>Makes a pool (3 copies, 2 to keep serving by default); <paramref name="addStorage"/> adds an RBD storage of it. The task's UPID.</summary>
    public Task<string> CreateCephPoolAsync(string node, string name, int size, int minSize, string autoscale, string application, bool addStorage, CancellationToken ct, int? pgNum = null)
    {
        List<KeyValuePair<string, string>> form = [P("name", name), P("size", size), P("min_size", minSize), P("pg_autoscale_mode", autoscale), P("application", application), P("add_storages", addStorage)];
        if (pgNum is { } pg) form.Add(P("pg_num", pg));
        return TaskAsync(HttpMethod.Post, $"{Ceph(node)}/pool", form, ct);
    }

    /// <summary>Changes a pool (size, min_size, pg_num, pg_autoscale_mode…); a UPID when it runs as a task.</summary>
    public Task<string?> UpdateCephPoolAsync(string node, string name, IReadOnlyDictionary<string, string> values, CancellationToken ct) =>
        CallAsync(HttpMethod.Put, $"{Ceph(node)}/pool/{E(name)}", values, ct);

    /// <summary>Destroys a pool and its data (<paramref name="removeStorages"/>: the storages of it too); the task's UPID.</summary>
    public Task<string> DestroyCephPoolAsync(string node, string name, bool removeStorages, CancellationToken ct) =>
        TaskAsync(HttpMethod.Delete, $"{Ceph(node)}/pool/{E(name)}?remove_storages={(removeStorages ? 1 : 0)}", null, ct);

    // ---- Monitors, managers, metadata servers, CephFS ----

    /// <summary>The monitors ("mon"), managers ("mgr") or metadata servers ("mds") of the cluster.</summary>
    public async Task<PveCephDaemon[]> CephDaemonsAsync(string node, string kind, CancellationToken ct)
    {
        var d = await GetAsync($"{Ceph(node)}/{kind}", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(d).Select(e => new PveCephDaemon(kind, Str(e, "name") ?? "", Str(e, "host"),
            kind == "mon" ? Str(e, "quorum") is "1" or "true" ? "in quorum" : Str(e, "state") ?? "out of quorum" : Str(e, "state"), Str(e, "addr")))
            .Where(x => x.Name.Length > 0).OrderBy(x => x.Name, StringComparer.Ordinal)];
    }

    /// <summary>Adds a monitor, manager or metadata server on <paramref name="node"/> (named after it); the task's UPID.</summary>
    public Task<string> CreateCephDaemonAsync(string node, string kind, CancellationToken ct) => TaskAsync(HttpMethod.Post, $"{Ceph(node)}/{kind}/{E(node)}", null, ct);

    public Task<string> DestroyCephDaemonAsync(string node, string kind, string name, CancellationToken ct) => TaskAsync(HttpMethod.Delete, $"{Ceph(node)}/{kind}/{E(name)}", null, ct);

    public async Task<PveCephFs[]> CephFileSystemsAsync(string node, CancellationToken ct)
    {
        var d = await GetAsync($"{Ceph(node)}/fs", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(d).Select(e => new PveCephFs(Str(e, "name") ?? "", Str(e, "data_pool"), Str(e, "metadata_pool"))).Where(f => f.Name.Length > 0)];
    }

    /// <summary>Makes a CephFS (it needs a metadata server) and, with <paramref name="addStorage"/>, a storage of it; the task's UPID.</summary>
    public Task<string> CreateCephFsAsync(string node, string name, bool addStorage, CancellationToken ct) =>
        TaskAsync(HttpMethod.Post, $"{Ceph(node)}/fs/{E(name)}", [P("add-storage", addStorage)], ct);

    // ---- Flags ----

    public async Task<PveCephFlag[]> CephFlagsAsync(CancellationToken ct)
    {
        var d = await GetAsync("cluster/ceph/flags", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(d).Select(e => new PveCephFlag(Str(e, "name") ?? "", Str(e, "value") is "1" or "true", Str(e, "description"))).Where(f => f.Name.Length > 0)];
    }

    public async Task SetCephFlagAsync(string flag, bool set, CancellationToken ct) =>
        await CallAsync(HttpMethod.Put, $"cluster/ceph/flags/{E(flag)}", [P("value", set)], ct).ConfigureAwait(false);
}
