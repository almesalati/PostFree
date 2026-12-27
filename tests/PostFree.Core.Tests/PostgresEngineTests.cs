using System.Data.Common;
using Npgsql;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Sql;
using Testcontainers.PostgreSql;

namespace PostFree.Core.Tests;

/// <summary>One PostgreSQL container for the class; when Docker isn't available every test is skipped (with the reason).</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17").Build();

    public string? Unavailable { get; private set; }
    public SqlTarget Target { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        try
        {
            await _container.StartAsync();
            var b = new NpgsqlConnectionStringBuilder(_container.GetConnectionString());
            Target = new SqlTarget(DbEngine.Postgres, b.Host, b.Port, b.Database, b.Username, b.Password, DbSslMode.Disable, null, null, false);
            await using var c = await SqlEngines.Postgres.OpenAsync(Target, null, CancellationToken.None);
            await using var cmd = c.CreateCommand();
            cmd.CommandText = """
                create schema shop;
                create type shop.mood as enum ('happy', 'sad');
                create table shop.customer (id serial primary key, "Name" text not null, mood shop.mood, created timestamptz default now());
                comment on table shop.customer is 'People who buy';
                create table shop.purchase (id bigserial primary key, customer_id int references shop.customer(id), total numeric(10,2) check (total >= 0));
                create index purchase_customer on shop.purchase (customer_id);
                create view shop.big as select * from shop.purchase where total > 100;
                create materialized view shop.totals as select customer_id, sum(total) from shop.purchase group by 1;
                create function shop.twice(x int) returns int language sql as 'select x * 2';
                insert into shop.customer ("Name", mood) select 'c' || i, 'happy' from generate_series(1, 50) i;
                insert into shop.purchase (customer_id, total) select 1 + i % 50, i from generate_series(1, 500) i;
                analyze;
                """;
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Unavailable = $"PostgreSQL container unavailable (Docker needed): {ex.GetType().Name}: {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}

/// <summary>The PostgreSQL engine against a real server: metadata, DDL, runs with notices, EXPLAIN ANALYZE, the dashboard, read-only scripts.</summary>
public sealed class PostgresEngineTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly ISqlEngine Pg = SqlEngines.Postgres;

    async Task<DbConnection> Open()
    {
        Assert.SkipWhen(db.Unavailable is not null, db.Unavailable ?? "");
        return await Pg.OpenAsync(db.Target, null, Ct);
    }

    [Fact]
    public async Task A_batch_is_one_transaction_and_reading_or_explaining_never_writes()
    {
        await using var c = await Open();
        Task<SqlBatchResult> Batch(string sql) => SqlBatch.ExecuteAsync(db.Target, null, SqlBatch.Statements(sql), 5, Ct);
        async Task<string> Count() => (await SqlScript.ReadAsync(db.Target, null, "select count(*)::int as n from batch_t", [], 10, csv: true, Ct)).Text;

        // More rows come back than are kept: the insert must still be whole.
        var made = await Batch("create table batch_t (a int primary key, b jsonb); insert into batch_t select i, '{\"k\": 1}' from generate_series(1, 20) i returning a, b");
        Assert.Equal((5, true), (made.Results[0].Rows.Count, made.Results[0].HasMore));
        Assert.Equal("n\r\n20\r\n", await Count());

        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => Batch("delete from batch_t; insert into batch_t values (1), (1)"));
        Assert.StartsWith("Statement 2:", failed.Message);
        Assert.Equal("n\r\n20\r\n", await Count());

        await using (var readOnly = await Pg.OpenAsync(db.Target with { ReadOnly = true }, null, Ct))
        {
            Assert.True((await Pg.ExplainAsync(readOnly, "select * from batch_t", analyze: true, Ct)).Analyzed);
            Assert.False((await Pg.ExplainAsync(readOnly, "delete from batch_t", analyze: false, Ct)).Analyzed);
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Pg.ExplainAsync(readOnly, "delete from batch_t", analyze: true, Ct));
        }
        Assert.Equal("d\r\npostgres\r\n", (await SqlScript.ReadAsync(db.Target, "postgres", "select current_database() as d", [], 10, csv: true, Ct)).Text);
        await Batch("drop table batch_t");
    }

    [Fact]
    public async Task Lists_schemas_objects_and_columns()
    {
        await using var c = await Open();
        Assert.Contains("postgres", await Pg.DatabasesAsync(c, Ct));
        var schemas = await Pg.SchemasAsync(c, Ct);
        Assert.Equal(["public", "shop"], schemas.Where(s => s is "public" or "shop")); // the DDL test may add its own "copy" first
        Assert.Equal(["customer", "purchase"], (await Pg.ObjectsAsync(c, "shop", DbObjectKind.Table, Ct)).Select(o => o.Name));
        Assert.Equal(["big"], (await Pg.ObjectsAsync(c, "shop", DbObjectKind.View, Ct)).Select(o => o.Name));
        Assert.Equal(["totals"], (await Pg.ObjectsAsync(c, "shop", DbObjectKind.MaterializedView, Ct)).Select(o => o.Name));
        var fn = Assert.Single(await Pg.ObjectsAsync(c, "shop", DbObjectKind.Function, Ct));
        Assert.Equal(("twice", "x integer"), (fn.Name, fn.Detail));
        Assert.Contains("customer_id_seq", (await Pg.ObjectsAsync(c, "shop", DbObjectKind.Sequence, Ct)).Select(o => o.Name).First(n => n.StartsWith("customer")));
        Assert.Contains(await Pg.ObjectsAsync(c, "shop", DbObjectKind.Index, Ct), i => i is { Name: "purchase_customer", Table: "purchase" });
        Assert.Equal(("mood", "e"), (await Pg.ObjectsAsync(c, "shop", DbObjectKind.Type, Ct)).Select(t => (t.Name, t.Detail)).Single());

        var cols = await Pg.ColumnsAsync(c, new(DbObjectKind.Table, "customer", "shop"), Ct);
        Assert.Equal(["id", "Name", "mood", "created"], cols.Select(x => x.Name));
        Assert.True(cols[0].PrimaryKey);
        Assert.False(cols[1].Nullable);
        Assert.Equal("shop.mood", cols[2].Type);

        var schema = await Pg.SchemaAsync(c, Ct);
        Assert.Contains(schema.Tables, t => t is { Schema: "shop", Name: "big", IsView: true });
        Assert.Contains(schema.Functions, f => f.Name == "twice");
        var completion = SqlCompletions.Complete(schema, "select c. from shop.customer c", 9);
        Assert.Contains(completion.Items, i => i.Insert == "\"Name\"");
    }

    [Fact]
    public async Task Describes_and_rebuilds_ddl()
    {
        await using var c = await Open();
        var customer = new DbObject(DbObjectKind.Table, "customer", "shop");
        var d = await Pg.DescribeAsync(c, customer, Ct);
        Assert.Contains(d.Facts, f => f is { Label: "Comment", Value: "People who buy" });
        Assert.Contains(d.Facts, f => f.Label == "Total size");
        Assert.Contains(d.Constraints, x => x.Kind == "Primary key");
        var ddl = await Pg.DdlAsync(c, customer, Ct);
        Assert.Contains("CREATE TABLE shop.customer (", ddl);
        Assert.Contains("\"Name\" text NOT NULL", ddl);
        Assert.Contains("COMMENT ON TABLE shop.customer IS 'People who buy';", ddl);
        Assert.Contains("PRIMARY KEY (id)", ddl);
        Assert.Contains("CREATE INDEX purchase_customer", await Pg.DdlAsync(c, new(DbObjectKind.Table, "purchase", "shop"), Ct));
        Assert.Contains("total > 100", await Pg.DdlAsync(c, new(DbObjectKind.View, "big", "shop"), Ct));
        Assert.Contains("CREATE OR REPLACE FUNCTION shop.twice(x integer)", await Pg.DdlAsync(c, new(DbObjectKind.Function, "twice", "shop", null, "x integer"), Ct));
        Assert.Contains("'happy',\n    'sad'", await Pg.DdlAsync(c, new(DbObjectKind.Type, "mood", "shop", null, "e"), Ct));
        Assert.Equal("DROP FUNCTION shop.twice(x integer);", Pg.DropSql(new(DbObjectKind.Function, "twice", "shop", null, "x integer")));

        // The rebuilt table script creates the same table elsewhere.
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "create schema copy; " + ddl.Replace("CREATE TABLE shop.customer", "CREATE TABLE copy.customer").Replace("COMMENT ON", "-- ");
        await cmd.ExecuteNonQueryAsync(Ct);
        Assert.Equal(4, (await Pg.ColumnsAsync(c, new(DbObjectKind.Table, "customer", "copy"), Ct)).Count);
    }

    [Fact]
    public async Task Runs_with_notices_positions_and_cancel()
    {
        await using var c = await Open();
        List<SqlRunEvent> events = [];
        await using (var run = new SqlRun(c, Pg, ["do $$ begin raise notice 'hello %', 42; end $$", "select id, \"Name\", mood, created from shop.customer order by id", "select nope"]))
            await run.ContinueAsync(10, events.Add, Ct);
        Assert.Contains(events.OfType<SqlMessage>(), m => m is { Kind: SqlMessageKind.Notice } && m.Text.Contains("hello 42"));
        var rows = events.OfType<SqlRowsRead>().First();
        Assert.Equal((10, false), (rows.Rows.Count, rows.HasMore)); // a statement follows: the rest is counted, not kept
        Assert.Contains(events.OfType<SqlMessage>(), m => m.Text.Contains("40 more not kept"));
        Assert.Equal("happy", rows.Rows[0][2]); // an enum reads as text

        events.Clear();
        await using (var run = new SqlRun(c, Pg, ["select nope from shop.customer"]))
            await run.ContinueAsync(10, events.Add, Ct);
        var error = events.OfType<SqlMessage>().Single(m => m.Kind == SqlMessageKind.Error);
        Assert.Contains("42703", error.Text);
        Assert.Equal(7, error.Position); // "nope" in the statement

        events.Clear();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await using (var run = new SqlRun(c, Pg, ["select pg_sleep(30)"]))
            await run.ContinueAsync(10, events.Add, cts.Token);
        Assert.Contains(events.OfType<SqlMessage>(), m => m is { Kind: SqlMessageKind.Error, Text: "Cancelled." });
        Assert.Equal(1L, await SqlEngines.ScalarAsync(c, "select 1::bigint", Ct)); // the connection still works
    }

    [Fact]
    public async Task Values_arrive_as_text_with_types_and_large_ones_are_capped()
    {
        await using var c = await Open();
        List<SqlRunEvent> events = [];
        await using (var run = new SqlRun(c, Pg, ["""
            select '{"a": [1, 2]}'::jsonb as doc, '\x89504e470d0a1a0a'::bytea as img, array[1, null, 3] as ids, 12345678901234567890.123::numeric as n,
                   true as ok, '2026-11-03 10:00:00+00'::timestamptz as at, gen_random_uuid() as id, '1 day 02:00'::interval as span,
                   repeat('x', 300000) as big, decode(repeat('ab', 200000), 'hex') as blob
            """]))
            await run.ContinueAsync(10, events.Add, Ct);
        var result = events.OfType<SqlResultStarted>().Single().Result;
        var kinds = result.Columns.Select(col => SqlTypes.KindOf(col.Type)).ToList();
        Assert.Equal([SqlKind.Json, SqlKind.Binary, SqlKind.Array, SqlKind.Number, SqlKind.Bool, SqlKind.TimestampTz, SqlKind.Uuid, SqlKind.Interval, SqlKind.Text, SqlKind.Binary], kinds);
        var row = events.OfType<SqlRowsRead>().Single().Rows.Single();
        Assert.Equal("{\"a\": [1, 2]}", row[0]);
        Assert.Equal("PNG image · 8 bytes", SqlTypes.Display(row[1], kinds[1]));
        Assert.Equal("[1, NULL, 3]", SqlTypes.Display(row[2], kinds[2]));
        Assert.Equal("12345678901234567890.123", row[3]);
        Assert.Equal("✓ true", SqlTypes.Display(row[4], kinds[4]));
        Assert.EndsWith("+00", (string)row[5]!);
        var big = Assert.IsType<SqlTruncated>(row[8]);
        Assert.Equal(SqlTypes.CellCap, ((string)big.Preview).Length);
        Assert.IsType<SqlTruncated>(row[9]);
        Assert.StartsWith("Binary · more than", SqlTypes.Display(row[9], kinds[9]));
    }

    [Fact]
    public async Task Explain_analyze_rolls_back_and_parses()
    {
        await using var c = await Open();
        var plan = await Pg.ExplainAsync(c, "delete from shop.purchase where total < 10", analyze: true, Ct);
        Assert.True(plan.Analyzed);
        Assert.NotNull(plan.ExecutionMs);
        Assert.Contains(plan.Root.DepthFirst(), n => n.Title.Contains("purchase"));
        Assert.Equal(500L, await SqlEngines.ScalarAsync(c, "select count(*) from shop.purchase", Ct)); // nothing was deleted
        var estimate = await Pg.ExplainAsync(c, "select * from shop.purchase p join shop.customer c on c.id = p.customer_id", analyze: false, Ct);
        Assert.False(estimate.Analyzed);
        Assert.True(estimate.Root.TotalCost > 0);
    }

    [Fact]
    public async Task Dashboard_lists_sessions_locks_sizes_and_cancels_a_backend()
    {
        await using var c = await Open();
        await using var other = await Pg.OpenAsync(db.Target, null, Ct);
        var pid = ((NpgsqlConnection)other).ProcessID;
        var sleeping = Task.Run(async () =>
        {
            await using var cmd = other.CreateCommand();
            cmd.CommandText = "select pg_sleep(30)";
            try { await cmd.ExecuteNonQueryAsync(Ct); return null; }
            catch (PostgresException ex) { return ex.SqlState; }
        }, Ct);
        await Task.Delay(300, Ct);
        Assert.Contains(await PostgresEngine.SessionsAsync(c, Ct), r => r[0] is int p && p == pid && r[10] is string q && q.Contains("pg_sleep"));
        Assert.NotEmpty(await PostgresEngine.LocksAsync(c, Ct));
        Assert.Contains(await PostgresEngine.DatabaseSizesAsync(c, Ct), r => r[0] is "postgres" or "test");
        var (tx, conns) = await PostgresEngine.CountersAsync(c, Ct);
        Assert.True(tx > 0 && conns >= 2);
        Assert.True(await PostgresEngine.SignalBackendAsync(c, pid, terminate: false, Ct));
        Assert.Equal("57014", await sleeping); // query_canceled
    }

    [Fact]
    public async Task Script_queries_are_read_only_on_the_server()
    {
        await using var c = await Open();
        var http = new HttpEngine(new System.Net.CookieContainer()) { SqlConnections = (name, _) => name == "pg" ? db.Target : null };
        string? Run(string script, out ScriptContext ctx)
        {
            ctx = new ScriptContext(new VariableContext(), new RequestItem());
            return new ScriptEngine(http).Run(script, ctx, Ct);
        }
        Assert.Null(Run("pf.test('n', () => pf.expect(pf.sql.query('pg', 'select count(*)::int as n from shop.customer where id <= $1', [10])[0].n).to.eql(10));", out var ok));
        Assert.True(ok.Tests.Single().Passed, ok.Tests.Single().Error);
        Assert.Contains("read-only transaction", Run("pf.sql.query('pg', 'delete from shop.purchase')", out _));
        Assert.Contains("read-only transaction", Run("pf.sql.query('pg', 'with d as (delete from shop.purchase returning 1) select count(*) from d')", out _));
        Assert.Contains("one statement", Run("pf.sql.query('pg', 'commit; delete from shop.purchase')", out _));
        Assert.Equal(500L, await SqlEngines.ScalarAsync(c, "select count(*) from shop.purchase", Ct));
    }
}
