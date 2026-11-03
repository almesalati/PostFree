using PostFree.Core.Sql;

namespace PostFree.Core.Tests;

/// <summary>EXPLAIN parsing: PostgreSQL JSON plans (exclusive time per loop, heat, misestimates) and SQLite query-plan rows.</summary>
public sealed class ExplainPlanTests
{
    const string Analyzed = """
        [{"Plan": {"Node Type": "Hash Join", "Join Type": "Inner", "Startup Cost": 1.5, "Total Cost": 120.0, "Plan Rows": 10, "Plan Width": 8,
                   "Actual Startup Time": 0.1, "Actual Total Time": 9.0, "Actual Rows": 1000, "Actual Loops": 1, "Hash Cond": "(o.user_id = u.id)",
          "Plans": [
            {"Node Type": "Seq Scan", "Relation Name": "orders", "Schema": "public", "Alias": "o", "Total Cost": 80.0, "Plan Rows": 5000,
             "Actual Total Time": 6.0, "Actual Rows": 5000, "Actual Loops": 1, "Filter": "(total > 10)", "Rows Removed by Filter": 12},
            {"Node Type": "Hash", "Total Cost": 20.0, "Plan Rows": 100, "Actual Total Time": 0.5, "Actual Rows": 100, "Actual Loops": 2,
             "Plans": [{"Node Type": "Index Scan", "Relation Name": "users", "Alias": "u", "Index Name": "users_pkey", "Total Cost": 18.0,
                        "Plan Rows": 100, "Actual Total Time": 0.2, "Actual Rows": 100, "Actual Loops": 2}]}
          ]},
          "Planning Time": 0.3, "Execution Time": 9.5}]
        """;

    [Fact]
    public void Postgres_json_with_analyze_gives_exclusive_times_and_heat()
    {
        var plan = ExplainPlan.FromPostgresJson(Analyzed);
        Assert.True(plan.Analyzed);
        Assert.Equal((0.3, 9.5), (plan.PlanningMs, plan.ExecutionMs));
        var root = plan.Root;
        Assert.Equal("Hash Join (Inner)", root.Title);
        Assert.Contains("Hash Cond: (o.user_id = u.id)", root.Details);
        var scan = root.Children[0];
        Assert.Equal("Seq Scan on public.orders o", scan.Title);
        Assert.Contains("Filter: (total > 10)", scan.Details);
        Assert.Equal("Index Scan on users u", root.Children[1].Children[0].Title);
        // Times are per loop: Hash ran twice (1.0 ms), its index scan twice (0.4 ms) → Hash's own 0.6; the join's own 9 - 6 - 1 = 2.
        Assert.Equal(6.0, scan.ExclusiveMs, 3);
        Assert.Equal(0.6, root.Children[1].ExclusiveMs, 3);
        Assert.Equal(2.0, root.ExclusiveMs, 3);
        Assert.Same(scan, plan.Root.DepthFirst().MaxBy(n => n.Heat)); // the hot spot
        Assert.Equal(6.0 / 9.0, scan.Heat, 3);
        Assert.True(root.Misestimate > 50); // 1000 rows where 10 were expected
    }

    [Fact]
    public void Postgres_json_without_analyze_heats_by_exclusive_cost()
    {
        var plan = ExplainPlan.FromPostgresJson("""[{"Plan": {"Node Type": "Limit", "Total Cost": 10, "Plan Rows": 5, "Plans": [{"Node Type": "Seq Scan", "Relation Name": "t", "Total Cost": 8, "Plan Rows": 100}]}}]""");
        Assert.False(plan.Analyzed);
        Assert.Null(plan.Root.Misestimate);
        Assert.Equal(0.8, plan.Root.Children[0].Heat, 3);
        Assert.Equal(0.2, plan.Root.Heat, 3);
    }

    [Fact]
    public void Sqlite_rows_become_a_tree_with_full_scans_hot()
    {
        var plan = ExplainPlan.FromSqliteRows([(2, 0, "SCAN t"), (5, 0, "SEARCH u USING INTEGER PRIMARY KEY (rowid=?)"), (7, 5, "USE TEMP B-TREE FOR ORDER BY")]);
        Assert.Equal(["SCAN t", "SEARCH u USING INTEGER PRIMARY KEY (rowid=?)"], plan.Root.Children.Select(c => c.Title));
        Assert.Equal("USE TEMP B-TREE FOR ORDER BY", plan.Root.Children[1].Children.Single().Title);
        Assert.Equal(1, plan.Root.Children[0].Heat);
        Assert.Equal(0, plan.Root.Children[1].Heat);
    }
}
