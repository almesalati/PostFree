using System.Globalization;
using System.Text.Json;

namespace PostFree.Core.Brokers;

/// <summary>
/// An exchange or a queue on the topology map, where the layout put it: <see cref="Column"/> (exchanges by how many exchange-to-exchange
/// hops feed them, queues in the last column) and <see cref="Y"/> (in rows, fractional: a node sits level with what feeds it).
/// </summary>
public sealed record TopologyNode(string Name, bool IsQueue, string Type, string Detail, double Load, int Column, double Y)
{
    /// <summary>Identity across refreshes: "q:orders", "e:amq.topic".</summary>
    public string Key => (IsQueue ? "q:" : "e:") + Name;
}

/// <summary>A binding, or several between the same two nodes: their routing keys joined (empty keys left out).</summary>
public sealed record TopologyEdge(int From, int To, string Keys);

/// <summary>
/// A virtual host's routing as a map: exchanges on the left, the exchanges they feed next, queues on the right, bindings between.
/// <see cref="Hidden"/> counts the exchanges left out (built-in or unbound ones, unless asked for; past <see cref="MaxNodes"/>).
/// </summary>
public sealed record RabbitTopology(IReadOnlyList<TopologyNode> Nodes, IReadOnlyList<TopologyEdge> Edges, int Columns, double Rows, int Hidden, int Cut)
{
    /// <summary>The map draws at most this many nodes.</summary>
    // NOTE: a vhost with thousands of queues is drawn cut; a filter by name (or one exchange's neighbourhood) would lift the cap.
    public const int MaxNodes = 400;

    public static RabbitTopology Empty { get; } = new([], [], 0, 0, 0, 0);

    public const string ExchangeColumns = "name,type,internal,message_stats.publish_in_details.rate,message_stats.publish_out_details.rate";
    public const string QueueColumns = "name,type,messages,consumers,message_stats.publish_details.rate,message_stats.deliver_get_details.rate";
    public const string BindingColumns = "source,destination,destination_type,routing_key";

    /// <summary>
    /// Builds the map from the <c>exchanges</c>, <c>queues</c> and <c>bindings</c> arrays of one virtual host. The default exchange and
    /// its implicit bindings are left out (every queue has one). Exchanges no binding touches (most built-in amq.* ones) show only
    /// with <paramref name="all"/>.
    /// </summary>
    public static RabbitTopology Build(JsonElement exchanges, JsonElement queues, JsonElement bindings, bool all)
    {
        static string S(JsonElement e, string p) => RabbitTables.Get(e, p) is { ValueKind: JsonValueKind.String } s ? s.GetString()! : "";
        static double N(JsonElement e, string p) => RabbitTables.Get(e, p) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : 0;
        static string Rate(double r) => r.ToString(r >= 100 ? "N0" : "0.#", CultureInfo.CurrentCulture) + "/s";

        // Bindings, merged per (source, destination)
        Dictionary<(string From, string To), List<string>> links = [];
        HashSet<string> boundExchanges = new(StringComparer.Ordinal);
        if (bindings.ValueKind == JsonValueKind.Array)
            foreach (var b in bindings.EnumerateArray())
            {
                var source = S(b, "source");
                if (source.Length == 0) continue; // the default exchange
                var toQueue = S(b, "destination_type") == "queue";
                var key = (source, (toQueue ? "q:" : "e:") + S(b, "destination"));
                if (!links.TryGetValue(key, out var keys)) links[key] = keys = [];
                var routing = S(b, "routing_key");
                if (!keys.Contains(routing)) keys.Add(routing);
                boundExchanges.Add(source);
                if (!toQueue) boundExchanges.Add(S(b, "destination"));
            }

        List<TopologyNode> nodes = [];
        var hidden = 0;
        if (exchanges.ValueKind == JsonValueKind.Array)
            foreach (var x in exchanges.EnumerateArray())
            {
                var name = S(x, "name");
                if (name.Length == 0) continue;
                if (!all && !boundExchanges.Contains(name)) { hidden++; continue; }
                var (rin, rout) = (N(x, "message_stats.publish_in_details.rate"), N(x, "message_stats.publish_out_details.rate"));
                var type = S(x, "type") + (RabbitTables.Get(x, "internal") is { ValueKind: JsonValueKind.True } ? " · internal" : "");
                nodes.Add(new(name, false, type, $"{Rate(rin)} in · {Rate(rout)} out", 0, 0, 0));
            }
        if (queues.ValueKind == JsonValueKind.Array)
            foreach (var q in queues.EnumerateArray())
            {
                var messages = N(q, "messages");
                var consumers = (long)N(q, "consumers");
                var detail = $"{messages.ToString("N0", CultureInfo.CurrentCulture)} msg · {Rate(N(q, "message_stats.publish_details.rate"))} in · {consumers} consumer{(consumers == 1 ? "" : "s")}";
                nodes.Add(new(S(q, "name"), true, S(q, "type"), detail, messages, 0, 0));
            }
        var cut = Math.Max(0, nodes.Count - MaxNodes);
        if (cut > 0) nodes.RemoveRange(MaxNodes, cut);

        var index = new Dictionary<string, int>(nodes.Count, StringComparer.Ordinal);
        for (var i = 0; i < nodes.Count; i++) index[nodes[i].Key] = i;
        List<TopologyEdge> edges = [];
        foreach (var ((from, to), keys) in links)
            if (index.TryGetValue("e:" + from, out var f) && index.TryGetValue(to, out var t) && f != t)
                edges.Add(new(f, t, string.Join(", ", keys.Where(k => k.Length > 0)))); // fanout and headers bindings: no key to show

        // Columns: an exchange one past the deepest exchange feeding it (bounded passes: exchange bindings may loop), queues last.
        var column = new int[nodes.Count];
        for (var pass = 0; pass < nodes.Count; pass++)
        {
            var moved = false;
            foreach (var e in edges)
                if (!nodes[e.To].IsQueue && column[e.To] < column[e.From] + 1 && column[e.From] + 1 < nodes.Count)
                    (column[e.To], moved) = (column[e.From] + 1, true);
            if (!moved) break;
        }
        var exchangeColumns = nodes.Count == 0 ? 0 : Enumerable.Range(0, nodes.Count).Where(i => !nodes[i].IsQueue).Select(i => column[i] + 1).DefaultIfEmpty(0).Max();
        for (var i = 0; i < nodes.Count; i++) if (nodes[i].IsQueue) column[i] = exchangeColumns;
        var columns = nodes.Count == 0 ? 0 : exchangeColumns + 1;

        // Rows: column by column, each node level with the mean of what feeds it, pushed down to keep one row apart.
        var y = new double[nodes.Count];
        var parents = edges.GroupBy(e => e.To).ToDictionary(g => g.Key, g => g.Select(e => e.From).ToArray());
        double rows = 0;
        for (var c = 0; c < columns; c++)
        {
            var members = Enumerable.Range(0, nodes.Count).Where(i => column[i] == c)
                .Select(i => (i, want: parents.TryGetValue(i, out var p) ? p.Average(j => y[j]) : double.MaxValue))
                .OrderBy(m => m.want).ThenBy(m => nodes[m.i].Name, StringComparer.Ordinal).ToList();
            var next = 0d;
            foreach (var (i, want) in members)
            {
                y[i] = want == double.MaxValue ? next : Math.Max(next, want);
                next = y[i] + 1;
            }
            rows = Math.Max(rows, next);
        }
        var placed = nodes.Select((n, i) => n with { Column = column[i], Y = y[i] }).ToList();
        return new(placed, edges, columns, rows, hidden, cut);
    }
}
