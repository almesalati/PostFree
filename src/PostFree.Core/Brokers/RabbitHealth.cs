using System.Globalization;
using System.Text.Json;

namespace PostFree.Core.Brokers;

public enum RabbitSeverity { Ok, Warning, Critical }

/// <summary>Where a health item leads: the list that shows what it is about.</summary>
public enum RabbitHealthLink { None, Queues, Connections, Exchanges, DeprecatedFeatures }

/// <summary>One of the broker's own health checks (<c>/api/health/checks/…</c>): passed, or failed with the broker's reason.</summary>
public sealed record RabbitCheck(string Path, bool Passed, string? Reason);

/// <summary>The health panel's own reads (<see cref="RabbitApi.HealthReadsAsync"/>); dispose after <see cref="Assess"/>.</summary>
public sealed record RabbitHealthReads(IReadOnlyList<RabbitCheck> Checks, JsonDocument Queues, JsonDocument Connections) : IDisposable
{
    public List<RabbitHealthItem> Assess(JsonElement overview, JsonElement nodes, IReadOnlyList<string> deprecated) =>
        RabbitHealth.Assess(overview, nodes, Queues.RootElement, Connections.RootElement, Checks, deprecated);

    public void Dispose()
    {
        Queues.Dispose();
        Connections.Dispose();
    }
}

/// <summary>A line of the overview's health panel: how bad, what, why and what to do, and the list to look at.</summary>
public sealed record RabbitHealthItem(RabbitSeverity Severity, string Title, string Detail, RabbitHealthLink Link = RabbitHealthLink.None);

/// <summary>
/// The broker's health at a glance (any thread): its health checks, plus what the overview, the nodes, the deepest queues and the
/// connections say — nodes down or partitioned, resource alarms and how close they are, queues crashed or piling up with no
/// consumer, blocked publishers, unroutable messages, deprecated features in use.
/// </summary>
public static class RabbitHealth
{
    /// <summary>The checks read (paths under <c>health/checks/</c>), how bad a failure is, and what it means. Unknown to an older broker: skipped.</summary>
    public static readonly (string Path, RabbitSeverity Severity, string Title)[] Checks =
    [
        ("virtual-hosts", RabbitSeverity.Critical, "A virtual host is down"),
        ("node-is-quorum-critical", RabbitSeverity.Warning, "Quorum queues depend on this node"),
        ("certificate-expiration/1/months", RabbitSeverity.Warning, "A TLS certificate expires within a month"),
        ("ready-to-serve-clients", RabbitSeverity.Critical, "The node isn't ready to serve clients"),
        ("below-node-connection-limit", RabbitSeverity.Critical, "The node is at its connection limit"),
        ("metadata-store/initialized", RabbitSeverity.Critical, "The metadata store isn't initialised"),
    ];

    /// <summary>
    /// Every queue, five fields each, unpaged and unsorted: 5,000 queues cost the broker about 170 ms, read every 15 s beside the
    /// overview (a sorted page of the deepest 500 cost 115 ms but missed the rest).
    /// </summary>
    public const string QueuesPath = "queues?columns=name,vhost,type,state,messages,consumers";

    /// <summary>Connections sorted by state: "blocked" and "blocking" sort first, so one page finds them (and says when there are more).</summary>
    public const string ConnectionsPath = "connections?page=1&page_size=500&sort=state&columns=name,state";
    const int ConnectionsPage = 500;

    static readonly HashSet<string> BrokenQueue = new(StringComparer.Ordinal) { "crashed", "down", "minority", "stopped", "terminated" };

    /// <summary>The panel's items, worst first; one "healthy" item when nothing is wrong.</summary>
    public static List<RabbitHealthItem> Assess(JsonElement overview, JsonElement nodes, JsonElement queues, JsonElement connections,
        IReadOnlyList<RabbitCheck> checks, IReadOnlyList<string> deprecated)
    {
        List<RabbitHealthItem> items = [];
        var node = Text(overview, "node");

        foreach (var c in checks.Where(c => !c.Passed))
        {
            var def = Array.Find(Checks, d => d.Path == c.Path);
            items.Add(new(def.Title is null ? RabbitSeverity.Critical : def.Severity, def.Title ?? $"Health check {c.Path} failed",
                $"{c.Reason ?? "The check failed."} (checked on {node})"));
        }

        if (nodes.ValueKind == JsonValueKind.Array)
            foreach (var n in nodes.EnumerateArray())
                Node(items, n);

        if (Items(queues) is { } qs)
        {
            List<string> broken = [];
            List<(string Name, double Messages)> unread = [];
            foreach (var q in qs.EnumerateArray())
            {
                var state = Text(q, "state");
                if (BrokenQueue.Contains(state)) broken.Add($"{Text(q, "name")} ({state})");
                else if (Number(q, "messages") is > 0 and var m && Number(q, "consumers") == 0 && Text(q, "type") != "stream")
                    unread.Add((Text(q, "name"), m));
            }
            var idle = unread.OrderByDescending(q => q.Messages).Select(q => $"{q.Name} ({q.Messages.ToString("N0", CultureInfo.CurrentCulture)})").ToList(); // deepest first
            if (broken.Count > 0)
                items.Add(new(RabbitSeverity.Critical, $"{Count(broken.Count, "queue is", "queues are")} not running", Names(broken)
                    + ". Clients can't use them until they recover: check the nodes their replicas are on.", RabbitHealthLink.Queues));
            if (idle.Count > 0)
                items.Add(new(RabbitSeverity.Warning, $"{Count(idle.Count, "queue holds", "queues hold")} messages with no consumer", Names(idle)
                    + ". Nothing reads them, so they keep growing: start a consumer, or purge or expire them.", RabbitHealthLink.Queues));
        }

        if (Items(connections) is { } cs)
        {
            var (blocked, flow, last) = (0, 0, "");
            foreach (var c in cs.EnumerateArray())
                switch (last = Text(c, "state"))
                {
                    case "blocked" or "blocking": blocked++; break;
                    case "flow": flow++; break;
                }
            // One page sorted by state: when it is full and ends on a state, more may follow on the next page.
            var full = cs.GetArrayLength() >= ConnectionsPage;
            string Connections(int n, bool more) => more ? $"{n:N0} or more connections are" : Count(n, "connection is", "connections are");
            if (blocked > 0)
                items.Add(new(RabbitSeverity.Critical, $"{Connections(blocked, full && last is "blocked" or "blocking")} blocked",
                    "A resource alarm pauses their publishing until memory or disk space recovers.", RabbitHealthLink.Connections));
            if (flow > 0)
                items.Add(new(RabbitSeverity.Warning, $"{Connections(flow, full && last == "flow")} in flow control",
                    "The broker slows their publishing to keep up: consumers or disks are behind.", RabbitHealthLink.Connections));
        }

        var returned = Number(overview, "message_stats.return_unroutable_details.rate") ?? 0;
        var dropped = Number(overview, "message_stats.drop_unroutable_details.rate") ?? 0;
        if (returned + dropped > 0)
            items.Add(new(RabbitSeverity.Warning, "Messages are unroutable",
                $"{Rate(returned)} returned and {Rate(dropped)} dropped: no binding matches them. Check the exchanges' bindings, or give the exchange an alternate exchange.",
                RabbitHealthLink.Exchanges));

        if (deprecated.Count > 0)
            items.Add(new(RabbitSeverity.Warning, "Deprecated features in use", $"{string.Join(", ", deprecated)}: a future RabbitMQ version removes them.",
                RabbitHealthLink.DeprecatedFeatures));

        if (items.Count == 0)
            items.Add(new(RabbitSeverity.Ok, "Healthy", $"{checks.Count} health checks pass; no alarms, partitions, stuck queues or blocked connections."));
        return [.. items.OrderByDescending(i => i.Severity)];
    }

    static void Node(List<RabbitHealthItem> items, JsonElement n)
    {
        var name = Text(n, "name");
        if (RabbitTables.Get(n, "running") is { ValueKind: JsonValueKind.False })
        {
            items.Add(new(RabbitSeverity.Critical, $"Node {name} is down", "The cluster can't reach it: queue replicas and connections on it are unavailable."));
            return;
        }
        if (RabbitTables.Get(n, "partitions") is { ValueKind: JsonValueKind.Array } parts && parts.GetArrayLength() > 0)
            items.Add(new(RabbitSeverity.Critical, $"Network partition on {name}",
                $"It can't see {string.Join(", ", parts.EnumerateArray())}. Restart the nodes on the minority side once the network is back."));

        if (Number(n, "mem_used") is { } used && Number(n, "mem_limit") is > 0 and var limit)
        {
            if (RabbitTables.Get(n, "mem_alarm") is { ValueKind: JsonValueKind.True })
                items.Add(new(RabbitSeverity.Critical, $"Memory alarm on {name}",
                    $"Publishers are blocked until memory use ({RabbitTables.Size((long)used)}) falls below the high watermark ({RabbitTables.Size((long)limit)})."));
            else if (used / limit >= 0.8)
                items.Add(new(RabbitSeverity.Warning, $"Memory on {name} is at {used / limit:P0} of its limit", "At 100% the memory alarm blocks every publisher."));
        }
        if (Number(n, "disk_free") is { } free && Number(n, "disk_free_limit") is > 0 and var floor)
        {
            if (RabbitTables.Get(n, "disk_free_alarm") is { ValueKind: JsonValueKind.True })
                items.Add(new(RabbitSeverity.Critical, $"Disk alarm on {name}",
                    $"Publishers are blocked until free disk space ({RabbitTables.Size((long)free)}) rises above {RabbitTables.Size((long)floor)}."));
            else if (free < floor * 2)
                items.Add(new(RabbitSeverity.Warning, $"Disk space on {name} is low", $"{RabbitTables.Size((long)free)} free; below {RabbitTables.Size((long)floor)} the disk alarm blocks every publisher."));
        }
        foreach (var (title, u, t) in new[] { ("File descriptors", "fd_used", "fd_total"), ("Sockets", "sockets_used", "sockets_total"), ("Erlang processes", "proc_used", "proc_total") })
            if (Number(n, u) is { } a && Number(n, t) is > 0 and var b && a / b >= 0.9)
                items.Add(new(RabbitSeverity.Warning, $"{title} on {name} at {a / b:P0}", "When they run out, the node refuses new connections."));
    }

    static JsonElement? Items(JsonElement page) =>
        page.ValueKind == JsonValueKind.Object && page.TryGetProperty("items", out var i) && i.ValueKind == JsonValueKind.Array ? i : page.ValueKind == JsonValueKind.Array ? page : null;

    static string Text(JsonElement e, string path) => RabbitTables.Get(e, path)?.ToString() ?? "";

    static double? Number(JsonElement e, string path) => RabbitTables.Get(e, path) is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;

    static string Count(int n, string one, string many) => $"{n.ToString("N0", CultureInfo.CurrentCulture)} {(n == 1 ? one : many)}";

    static string Rate(double r) => RabbitCharts.Format(RabbitUnit.Rate, r);

    /// <summary>The first few names, and how many more.</summary>
    static string Names(List<string> names) => names.Count <= 5 ? string.Join(", ", names) : $"{string.Join(", ", names.Take(5))} and {names.Count - 5:N0} more";
}
