using System.Diagnostics;
using System.Globalization;
using System.Text;
using PostFree.Core.Model;
using PostFree.Core.Sql;

namespace PostFree.Core.Tests;

/// <summary>
/// SQL client benchmarks, skipped by default (the PostgreSQL ones need Docker). Run in Release:
/// dotnet test --project tests/PostFree.Core.Tests -c Release -- --explicit only --filter-class *SqlPerfTests
/// Each line: the best of a few runs, and the bytes allocated by it.
/// </summary>
public sealed class SqlPerfTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static void Report(string name, double ms, long bytes, string extra = "")
    {
        var line = $"PERF {name,-44} {ms,9:0.0} ms  {bytes / 1048576.0,9:0.0} MB allocated{extra}";
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        Console.WriteLine(line);
    }

    static async Task Bench(string name, Func<Task<int>> action, int runs = 3)
    {
        await action(); // warm-up
        var (best, bytes, n) = (double.MaxValue, 0L, 0);
        for (var i = 0; i < runs; i++)
        {
            GC.Collect();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var t = Stopwatch.GetTimestamp();
            n = await action();
            var ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            if (ms < best) (best, bytes) = (ms, GC.GetTotalAllocatedBytes(precise: true) - before);
        }
        Report(name, best, bytes, $"  ({n.ToString("N0", CultureInfo.InvariantCulture)})");
    }

    static Task Bench(string name, Func<int> action, int runs = 5) => Bench(name, () => Task.FromResult(action()), runs);

    // ---- Streaming a result ----

    static async Task<int> Stream(DbEngine kind, SqlTarget target, string sql, int maxRows)
    {
        var engine = SqlEngines.For(kind);
        await using var c = await engine.OpenAsync(target, null, Ct);
        await using var run = new SqlRun(c, engine, [sql]);
        var rows = 0;
        await run.ContinueAsync(maxRows, e => { if (e is SqlRowsRead r) rows += r.Rows.Count; }, Ct);
        return rows;
    }

    [Fact(Explicit = true)]
    public async Task Postgres_streaming()
    {
        Assert.SkipWhen(db.Unavailable is not null, db.Unavailable ?? "");
        {
            await using var c = await SqlEngines.Postgres.OpenAsync(db.Target, null, Ct);
            await using var cmd = c.CreateCommand();
            cmd.CommandText = """
                drop table if exists perf_rows, perf_big, perf_mid, perf_bytea;
                create table perf_rows as select i as id, 'name ' || i as name, (i * 1.37)::numeric(12,2) as amount,
                    timestamptz '2026-01-01' - i * interval '1 minute' as created, i % 2 = 0 as flag,
                    jsonb_build_object('id', i, 'tags', jsonb_build_array('a', 'b', 'c'), 'note', repeat('x', 80)) as doc,
                    md5(i::text)::uuid as uid, repeat('lorem ipsum ', 8) as note
                    from generate_series(1, 100000) i;
                create table perf_big as select i as id, repeat('abcdefghij', 30000) as body from generate_series(1, 100) i;
                create table perf_mid as select i as id, repeat('abcdefghij', 1000) as body from generate_series(1, 5000) i;
                create table perf_bytea as select i as id, decode(repeat('ab', 4096), 'hex') as data from generate_series(1, 5000) i;
                """;
            await cmd.ExecuteNonQueryAsync(Ct);
        }
        await Bench("pg 100k rows x 8 columns", () => Stream(DbEngine.Postgres, db.Target, "select * from perf_rows", 200_000));
        await Bench("pg 100 rows of 300 KB text (cut at 256 KB)", () => Stream(DbEngine.Postgres, db.Target, "select * from perf_big", 1000));
        await Bench("pg 5k rows of 10 KB text", () => Stream(DbEngine.Postgres, db.Target, "select * from perf_mid", 10_000));
        await Bench("pg 5k rows of 4 KB bytea", () => Stream(DbEngine.Postgres, db.Target, "select * from perf_bytea", 10_000));
    }

    [Fact(Explicit = true)]
    public async Task Sqlite_streaming()
    {
        var file = Path.Combine(Path.GetTempPath(), "pf-sqlperf-" + Guid.NewGuid().ToString("N") + ".db");
        SqliteEngine.CreateFile(file);
        var target = new SqlTarget(DbEngine.Sqlite, null, null, null, null, null, null, file, null, false);
        try
        {
            {
                await using var c = await SqlEngines.Sqlite.OpenAsync(target, null, Ct);
                await using var cmd = c.CreateCommand();
                cmd.CommandText = """
                    create table rows (id integer primary key, name text, amount real, created text, flag integer, doc text, data blob, note text);
                    with recursive n(i) as (select 1 union all select i + 1 from n where i < 100000)
                    insert into rows select i, 'name ' || i, i * 1.37, '2026-01-01 10:00:00', i % 2, '{"id": ' || i || ', "tags": ["a", "b"]}',
                        randomblob(16), 'lorem ipsum lorem ipsum lorem ipsum' from n;
                    """;
                await cmd.ExecuteNonQueryAsync(Ct);
            }
            await Bench("sqlite 100k rows x 8 columns", () => Stream(DbEngine.Sqlite, target, "select * from rows", 200_000));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    // ---- Sort, filter, copy and export of fetched rows ----

    /// <summary>100k rows as PostgreSQL returns them (the server's text) and their column kinds.</summary>
    static (List<object?[]> Rows, SqlKind[] Kinds, string[] Headers) PgRows(int n = 100_000)
    {
        var rows = new List<object?[]>(n);
        var random = new Random(7);
        for (var i = 0; i < n; i++)
        {
            var id = random.Next(1, 1_000_000);
            rows.Add([id.ToString(CultureInfo.InvariantCulture), "name " + id, (id * 1.37).ToString("0.00", CultureInfo.InvariantCulture),
                $"2026-01-{1 + id % 28:00} 10:{id % 60:00}:00+00", id % 2 == 0 ? "t" : "f", $$"""{"id": {{id}}, "tags": ["a", "b", "c"]}""",
                new Guid(id, 0, 0, new byte[8]).ToString(), i % 10 == 0 ? null : "lorem ipsum lorem ipsum"]);
        }
        return (rows, [SqlKind.Number, SqlKind.Text, SqlKind.Number, SqlKind.TimestampTz, SqlKind.Bool, SqlKind.Json, SqlKind.Uuid, SqlKind.Text],
            ["id", "name", "amount", "created", "flag", "doc", "uid", "note"]);
    }

    [Fact(Explicit = true)]
    public async Task Sort_and_filter_100k()
    {
        var (rows, kinds, _) = PgRows();
        await Bench("sort 100k by a number column", () => SqlValues.View(rows, kinds, "", 2, false).Length);
        await Bench("sort 100k by a text column, descending", () => SqlValues.View(rows, kinds, "", 1, true).Length);
        await Bench("sort 100k by a timestamptz column", () => SqlValues.View(rows, kinds, "", 3, false).Length);
        await Bench("filter 100k (no match: every cell)", () => SqlValues.View(rows, kinds, "zzz", -1, false).Length);
        await Bench("filter 100k (1 in 10) then sort by number", () => SqlValues.View(rows, kinds, "name 9", 0, false).Length);
    }

    [Fact(Explicit = true)]
    public async Task Copy_and_export_100k()
    {
        var (rows, kinds, headers) = PgRows();
        await Bench("TSV 100k rows (copy with headers)", () => SqlValues.ToTsv(headers, rows, null, true, kinds).Length);
        await Bench("CSV 100k rows", () => SqlValues.ToCsv(headers, kinds, rows).Length);
        await Bench("JSON 100k rows", () => SqlValues.ToJson(headers, kinds, rows).Length);
    }

    // ---- The editor ----

    static string Script(int statements)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < statements; i++)
            sb.Append((i % 3) switch
            {
                0 => $"select o.id, o.total, c.name from orders o join customers c on c.id = o.customer_id where o.total > {i} and c.name like 'a%' order by o.id;\n",
                1 => $"update orders set total = total + 1 where id in (select id from orders where customer_id = {i});\n",
                _ => $"with recent as (select * from orders where created > now() - interval '{i} days') select count(*) from recent r join customers c on c.id = r.customer_id;\n",
            });
        return sb.ToString();
    }

    [Fact(Explicit = true)]
    public async Task Editor_on_a_big_script()
    {
        var sql = Script(3000); // ~350 KB
        List<SqlTable> tables = [];
        for (var t = 0; t < 2000; t++)
            tables.Add(new SqlTable("public", $"table_{t}", false, [.. Enumerable.Range(0, 12).Select(c => new DbColumn($"col_{c}", "integer", true, null, c == 0))]));
        tables.Add(new SqlTable("public", "orders", false, [new("id", "integer", false, null, true), new("total", "numeric", true, null, false), new("customer_id", "integer", true, null, false), new("created", "timestamptz", true, null, false)]));
        tables.Add(new SqlTable("public", "customers", false, [new("id", "integer", false, null, true), new("name", "text", true, null, false)]));
        var schema = new SqlSchema(DbEngine.Postgres, ["public"], tables, []);
        var middle = sql.IndexOf("join customers c on c.", sql.Length / 2, StringComparison.Ordinal) + "join customers c on c.".Length;
        await Bench("tokens of a 3,000-statement script", () => SqlText.Tokens(sql).Count);
        await Bench("split a 3,000-statement script", () => SqlText.Split(sql).Count);
        await Bench("statement at the caret (middle)", () => SqlText.StatementAt(sql, middle)?.Length ?? 0, runs: 20);
        await Bench("complete after 'c.' mid-script, 2k tables", () => SqlCompletions.Complete(schema, sql, middle).Items.Count, runs: 20);
        await Bench("complete a word at the end, 2k tables", () => SqlCompletions.Complete(schema, sql + "select * from ta", sql.Length + 16).Items.Count, runs: 20);
        await Bench("format a 3,000-statement script", () => SqlText.Format(sql).Length);
    }
}
