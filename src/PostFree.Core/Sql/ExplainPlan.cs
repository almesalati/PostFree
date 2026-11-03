using System.Globalization;
using System.Text.Json;

namespace PostFree.Core.Sql;

/// <summary>
/// One node of a query plan. Times are milliseconds per loop as PostgreSQL reports them; <see cref="ExclusiveMs"/> and
/// <see cref="ExclusiveCost"/> are this node's own share (its children's subtracted). <see cref="Heat"/> (0–1) is that share of the
/// whole plan: of the time with ANALYZE, else of the cost.
/// </summary>
public sealed class PlanNode
{
    public string Title { get; init; } = "";
    /// <summary>Relation, index, join condition, filter... one line each.</summary>
    public List<string> Details { get; } = [];
    public double? StartupCost { get; init; }
    public double? TotalCost { get; init; }
    public double? PlanRows { get; init; }
    public double? ActualRows { get; init; }
    public double? ActualTotalMs { get; init; }
    public double? Loops { get; init; }
    public List<PlanNode> Children { get; } = [];

    public double ExclusiveMs { get; internal set; }
    public double ExclusiveCost { get; internal set; }
    public double Heat { get; internal set; }

    /// <summary>Actual rows over estimated rows (both per loop), when both are known: &gt; 1 underestimated, &lt; 1 overestimated.</summary>
    public double? Misestimate => ActualRows is { } a && PlanRows is { } p ? (a + 1) / (p + 1) : null;

    public IEnumerable<PlanNode> DepthFirst() => Children.SelectMany(c => c.DepthFirst()).Prepend(this);
}

/// <summary>A parsed plan: the root node, planning / execution time (ANALYZE), and the raw text the engine returned.</summary>
public sealed record ExplainPlan(PlanNode Root, bool Analyzed, double? PlanningMs, double? ExecutionMs, string Raw)
{
    /// <summary>
    /// PostgreSQL's <c>EXPLAIN (FORMAT JSON)</c> output: <c>[{"Plan": {...}, "Planning Time": ..., "Execution Time": ...}]</c>.
    /// </summary>
    public static ExplainPlan FromPostgresJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var top = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement[0] : doc.RootElement;
        var root = PgNode(top.GetProperty("Plan"));
        var analyzed = root.ActualTotalMs is not null;
        var plan = new ExplainPlan(root, analyzed, Num(top, "Planning Time"), Num(top, "Execution Time"), json);
        plan.Measure();
        return plan;
    }

    static PlanNode PgNode(JsonElement e)
    {
        var type = Str(e, "Node Type") ?? "?";
        var title = Str(e, "Join Type") is { } join ? $"{type} ({join})" : type;
        if (Str(e, "Relation Name") is { } rel)
            title += $" on {(Str(e, "Schema") is { } s ? s + "." : "")}{rel}{(Str(e, "Alias") is { } alias && alias != rel ? " " + alias : "")}";
        var node = new PlanNode
        {
            Title = title,
            StartupCost = Num(e, "Startup Cost"),
            TotalCost = Num(e, "Total Cost"),
            PlanRows = Num(e, "Plan Rows"),
            ActualRows = Num(e, "Actual Rows"),
            ActualTotalMs = Num(e, "Actual Total Time"),
            Loops = Num(e, "Actual Loops"),
        };
        foreach (var key in DetailKeys)
            if (e.TryGetProperty(key, out var v))
                node.Details.Add($"{key}: {(v.ValueKind == JsonValueKind.Array ? string.Join(", ", v.EnumerateArray().Select(x => x.ToString())) : v.ToString())}");
        if (e.TryGetProperty("Plans", out var plans))
            foreach (var child in plans.EnumerateArray()) node.Children.Add(PgNode(child));
        return node;
    }

    static readonly string[] DetailKeys =
    [
        "Index Name", "Index Cond", "Recheck Cond", "Hash Cond", "Merge Cond", "Join Filter", "Filter", "Rows Removed by Filter",
        "Sort Key", "Sort Method", "Group Key", "Strategy", "Output", "Shared Hit Blocks", "Shared Read Blocks", "CTE Name", "Function Name",
    ];

    static string? Str(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static double? Num(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    /// <summary>SQLite's <c>EXPLAIN QUERY PLAN</c> rows: (id, parent, notused, detail), parents before children.</summary>
    public static ExplainPlan FromSqliteRows(IEnumerable<(long Id, long Parent, string Detail)> rows)
    {
        var root = new PlanNode { Title = "Query plan" };
        Dictionary<long, PlanNode> byId = [];
        List<string> raw = [];
        foreach (var (id, parent, detail) in rows)
        {
            var node = new PlanNode { Title = detail };
            byId[id] = node;
            (byId.GetValueOrDefault(parent) ?? root).Children.Add(node);
            raw.Add($"{id}|{parent}|{detail}");
        }
        var plan = new ExplainPlan(root, false, null, null, string.Join("\n", raw));
        // No costs: a full scan is the hot spot.
        foreach (var n in root.DepthFirst())
            n.Heat = n.Title.StartsWith("SCAN", StringComparison.Ordinal) && !n.Title.Contains("USING", StringComparison.Ordinal) ? 1 : 0;
        return plan;
    }

    /// <summary>Exclusive time and cost per node, and its heat.</summary>
    void Measure()
    {
        foreach (var n in Root.DepthFirst())
        {
            // Actual Total Time is per loop: the node's whole time is that times its loops.
            static double Time(PlanNode p) => (p.ActualTotalMs ?? 0) * (p.Loops ?? 1);
            n.ExclusiveMs = Math.Max(0, Time(n) - n.Children.Sum(Time));
            n.ExclusiveCost = Math.Max(0, (n.TotalCost ?? 0) - n.Children.Sum(c => c.TotalCost ?? 0));
        }
        var total = Analyzed ? Math.Max(Root.DepthFirst().Sum(n => n.ExclusiveMs), 1e-9) : Math.Max(Root.TotalCost ?? 0, 1e-9);
        foreach (var n in Root.DepthFirst()) n.Heat = Math.Clamp((Analyzed ? n.ExclusiveMs : n.ExclusiveCost) / total, 0, 1);
    }

    public static string Ms(double ms) => ms < 10 ? ms.ToString("0.###", CultureInfo.CurrentCulture) + " ms" : ms.ToString("0.#", CultureInfo.CurrentCulture) + " ms";
}
