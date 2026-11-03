using System.Globalization;
using System.Text.Json;

namespace PostFree.Core.Brokers;

/// <summary>What a chart's axis counts: messages, messages per second, bytes per second, bytes.</summary>
public enum RabbitUnit { Count, Rate, ByteRate, Bytes }

/// <summary>A series on a chart and its colour slot (fixed per statistic, so a series keeps its colour when others come and go).</summary>
public sealed record RabbitChartLine(RabbitSeries Series, int Slot);

/// <summary>Related series that share one axis, as the management UI groups them: queued messages, message rates, data rates…</summary>
public sealed record RabbitChartGroup(string Title, RabbitUnit Unit, IReadOnlyList<RabbitChartLine> Lines);

/// <summary>One usage bar of a node: used of a limit (disk: the free-space limit of what is free), and whether its alarm is on.</summary>
public sealed record RabbitGauge(string Title, double Fraction, string Text, bool Alarm);

/// <summary>A node's usage at a glance: the overview's node cards.</summary>
public sealed record RabbitNodeUsage(string Name, string Type, bool Running, string Uptime, IReadOnlyList<RabbitGauge> Gauges);

/// <summary>A part of a node's memory: what uses it, how much, its share of the total, its colour slot (-1: allocated but unused).</summary>
public sealed record RabbitMemoryPart(string Title, long Bytes, double Fraction, int Slot)
{
    public string Text => RabbitTables.Size(Bytes);
}

/// <summary>Where a node's memory goes (<c>/api/nodes/{node}/memory</c>): the total as the node counts it, and its parts, largest first.</summary>
public sealed record RabbitMemory(string Total, IReadOnlyList<RabbitMemoryPart> Parts)
{
    public static readonly RabbitMemory Empty = new("", []);
}

/// <summary>Charts from <see cref="RabbitTables.Series"/>, node gauges, and the numbers both show (any thread).</summary>
public static class RabbitCharts
{
    /// <summary>A group: its members in colour-slot order. Optional groups are left out while all their series are zero.</summary>
    sealed record Def(string Title, RabbitUnit Unit, string[] Members, bool Optional = false);

    // Slots: a statistic keeps its slot in its group; members that never show together may share one (publish on queues and
    // the overview, publish_in / publish_out on exchanges). The four parts of deliver_get have their own optional chart.
    static readonly Def[] Defs =
    [
        new("Queued messages", RabbitUnit.Count, ["messages_ready", "messages_unacknowledged", "messages"]),
        new("Message rates", RabbitUnit.Rate, ["publish|publish_in", "confirm|publish_out", "deliver_get", "ack", "redeliver", "return_unroutable", "get_empty", "drop_unroutable"]),
        new("Deliveries", RabbitUnit.Rate, ["deliver", "deliver_no_ack", "get", "get_no_ack"], Optional: true),
        new("Data rates", RabbitUnit.ByteRate, ["recv_oct", "send_oct"]),
        new("Packets", RabbitUnit.Rate, ["recv_cnt", "send_cnt"], Optional: true),
        new("Disk I/O", RabbitUnit.Rate, ["disk_reads", "disk_writes"], Optional: true),
    ];

    /// <summary>
    /// Groups an object's series into charts: the known groups in order, then every other series on a chart of its own (a node's
    /// memory, file descriptors…). Rate series that stay at zero are left off their chart (a chart keeps at least one).
    /// </summary>
    public static List<RabbitChartGroup> Group(IReadOnlyList<RabbitSeries> series)
    {
        List<RabbitChartGroup> groups = [];
        var used = new bool[series.Count];
        foreach (var def in Defs)
        {
            List<RabbitChartLine> lines = [];
            for (var i = 0; i < series.Count; i++)
            {
                var slot = Array.FindIndex(def.Members, m => m.Split('|').Contains(series[i].Name));
                if (slot < 0) continue;
                used[i] = true;
                lines.Add(new(series[i], slot));
            }
            if (lines.Count == 0) continue;
            var live = def.Unit == RabbitUnit.Count ? lines : lines.Where(l => !IsZero(l.Series)).ToList();
            if (live.Count == 0 && def.Optional) continue;
            groups.Add(new(def.Title, def.Unit, live.Count > 0 ? [.. live.OrderBy(l => l.Slot)] : [lines.MinBy(l => l.Slot)!]));
        }
        for (var i = 0; i < series.Count; i++)
        {
            if (used[i]) continue;
            var s = series[i];
            var unit = s.Name is "mem_used" or "disk_free" || s.Name.EndsWith("_bytes", StringComparison.Ordinal) ? RabbitUnit.Bytes
                : s.Name.EndsWith("_oct", StringComparison.Ordinal) ? RabbitUnit.ByteRate : s.IsRate ? RabbitUnit.Rate : RabbitUnit.Count;
            groups.Add(new(RabbitTables.Title(s.Name), unit, [new(s, 0)]));
        }
        return groups;
    }

    static bool IsZero(RabbitSeries s) => s.Current == 0 && Array.TrueForAll(s.History, v => v == 0);

    /// <summary>A value as the legend shows it: "1,234", "12.5/s", "3.2 MiB/s".</summary>
    public static string Format(RabbitUnit unit, double value) => unit switch
    {
        RabbitUnit.Bytes => RabbitTables.Size((long)value),
        RabbitUnit.ByteRate => RabbitTables.Size((long)value) + "/s",
        RabbitUnit.Rate => value.ToString(value >= 100 ? "N0" : "0.#", CultureInfo.CurrentCulture) + "/s",
        _ => value.ToString("N0", CultureInfo.CurrentCulture),
    };

    /// <summary>An axis label: short ("1.2k", "40", "3 MiB").</summary>
    public static string Axis(RabbitUnit unit, double value)
    {
        if (unit is RabbitUnit.Bytes or RabbitUnit.ByteRate) return value < 1024 ? value.ToString("0", CultureInfo.CurrentCulture) + " B" : RabbitTables.Size((long)value).Replace(".0 ", " ", StringComparison.Ordinal);
        return Math.Abs(value) switch
        {
            >= 1e9 => (value / 1e9).ToString("0.#", CultureInfo.CurrentCulture) + "G",
            >= 1e6 => (value / 1e6).ToString("0.#", CultureInfo.CurrentCulture) + "M",
            >= 1e3 => (value / 1e3).ToString("0.#", CultureInfo.CurrentCulture) + "k",
            _ => value.ToString("0.##", CultureInfo.CurrentCulture),
        };
    }

    /// <summary>
    /// A "nice" axis top and step at or above <paramref name="max"/> with at most <paramref name="ticks"/> + 1 steps: 1, 2, 2.5 or 5
    /// times a power of ten (bytes: of KiB, MiB… once past 1024).
    /// </summary>
    public static (double Top, double Step) NiceScale(double max, int ticks, bool bytes)
    {
        if (!(max > 0) || double.IsInfinity(max)) return (1, 1d / ticks);
        var scale = bytes && max >= 1024 ? Math.Pow(1024, Math.Floor(Math.Log(max, 1024))) : 1;
        var m = max / scale;
        var unit = Math.Pow(10, Math.Floor(Math.Log10(m / ticks)));
        foreach (var f in (ReadOnlySpan<double>)[1, 2, 2.5, 5, 10])
        {
            var steps = Math.Ceiling(m / (unit * f) - 1e-9);
            if (steps <= ticks + 1) return (steps * unit * f * scale, unit * f * scale);
        }
        return (m * scale, m * scale / ticks); // not reached: 10 units always fit
    }

    // ---- Nodes ----

    /// <summary>A node's gauges from the <c>nodes</c> endpoint: memory, disk, file descriptors, sockets, Erlang processes.</summary>
    public static RabbitNodeUsage NodeUsage(JsonElement node)
    {
        double? N(string path) => RabbitTables.Get(node, path) is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;
        bool B(string path) => RabbitTables.Get(node, path) is { ValueKind: JsonValueKind.True };
        string Count(double v) => v.ToString("N0", CultureInfo.CurrentCulture);
        List<RabbitGauge> gauges = [];
        void Used(string title, string used, string limit, bool bytes, string? alarm = null)
        {
            if (N(used) is not { } u || N(limit) is not { } l || l <= 0) return;
            var text = bytes ? $"{RabbitTables.Size((long)u)} of {RabbitTables.Size((long)l)}" : $"{Count(u)} of {Count(l)}";
            gauges.Add(new(title, Math.Clamp(u / l, 0, 1), text, alarm is not null && B(alarm)));
        }
        Used("Memory", "mem_used", "mem_limit", bytes: true, "mem_alarm");
        if (N("disk_free") is { } free && N("disk_free_limit") is { } floor)
            gauges.Add(new("Disk free", free <= 0 ? 1 : Math.Clamp(floor / free, 0, 1), $"{RabbitTables.Size((long)free)}, alarm below {RabbitTables.Size((long)floor)}", B("disk_free_alarm")));
        Used("File descriptors", "fd_used", "fd_total", bytes: false);
        Used("Sockets", "sockets_used", "sockets_total", bytes: false);
        Used("Erlang processes", "proc_used", "proc_total", bytes: false);
        var uptime = N("uptime") is { } ms ? RabbitTables.Uptime((long)ms) : "";
        return new(RabbitTables.Get(node, "name")?.ToString() ?? "", RabbitTables.Get(node, "type")?.ToString() ?? "", B("running"), uptime, gauges);
    }

    // ---- Memory ----

    /// <summary>The breakdown's fields grouped as the management UI groups them; each group keeps its colour slot.</summary>
    static readonly (string Title, int Slot, string[] Fields)[] MemoryGroups =
    [
        ("Connections", 0, ["connection_readers", "connection_writers", "connection_channels", "connection_other"]),
        ("Queues", 1, ["queue_procs", "queue_slave_procs", "quorum_queue_procs", "quorum_queue_dlx_procs", "stream_queue_procs", "stream_queue_replica_reader_procs", "stream_queue_coordinator_procs"]),
        ("Binaries", 2, ["binary"]),
        ("Message index", 3, ["msg_index"]),
        ("Tables", 4, ["quorum_ets", "other_ets", "metadata_store_ets", "mnesia", "metadata_store"]),
        ("Metrics and plugins", 5, ["metrics", "mgmt_db", "plugins"]),
        ("Code and atoms", 6, ["code", "atom"]),
        ("Other", 7, ["other_proc", "other_system"]),
        ("Allocated, unused", -1, ["allocated_unused", "reserved_unallocated"]),
    ];

    /// <summary>A node's memory breakdown (the <c>memory</c> object of the endpoint) as parts, largest first; empty when the node didn't say.</summary>
    public static RabbitMemory Memory(JsonElement root)
    {
        if (RabbitTables.Get(root, "memory") is not { ValueKind: JsonValueKind.Object } m) return RabbitMemory.Empty;
        long N(string f) => m.TryGetProperty(f, out var v) && v.TryGetInt64(out var n) ? n : 0;
        var parts = MemoryGroups.Select(g => (g.Title, g.Slot, Bytes: g.Fields.Sum(N))).Where(p => p.Bytes > 0).ToList();
        var sum = (double)parts.Sum(p => p.Bytes);
        var strategy = RabbitTables.Get(m, "strategy")?.ToString() ?? "";
        var total = RabbitTables.Get(m, "total." + (strategy is { Length: > 0 } ? strategy : "rss")) is { ValueKind: JsonValueKind.Number } t ? t.GetInt64() : (long)sum;
        return new($"{RabbitTables.Size(total)}{(strategy.Length > 0 ? $" ({strategy})" : "")}",
            [.. parts.OrderBy(p => p.Slot < 0).ThenByDescending(p => p.Bytes).Select(p => new RabbitMemoryPart(p.Title, p.Bytes, sum > 0 ? p.Bytes / sum : 0, p.Slot))]);
    }
}
