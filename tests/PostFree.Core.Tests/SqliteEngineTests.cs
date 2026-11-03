using Microsoft.Data.Sqlite;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Sql;

namespace PostFree.Core.Tests;

/// <summary>The SQLite engine in-process: metadata, DDL, runs (result sets, row cap, errors), EXPLAIN, and read-only <c>pm.sql.query</c>.</summary>
public sealed class SqliteEngineTests : IAsyncLifetime
{
    readonly string _file = Path.Combine(Path.GetTempPath(), "pf-sqlite-" + Guid.NewGuid().ToString("N") + ".db");
    SqlTarget _target = null!;
    System.Data.Common.DbConnection _c = null!;
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        SqliteEngine.CreateFile(_file);
        _target = new SqlTarget(DbEngine.Sqlite, null, null, null, null, null, null, _file, null, false);
        _c = await SqlEngines.Sqlite.OpenAsync(_target, null, Ct);
        await using var cmd = _c.CreateCommand();
        cmd.CommandText = """
            create table artist (id integer primary key, name text not null);
            create table album (id integer primary key, artist_id integer references artist(id), title text, price real default 9.99);
            create index album_artist on album(artist_id);
            create view priced as select title, price from album where price > 5;
            create trigger album_touch after update on album begin select 1; end;
            insert into artist values (1, 'Miles'), (2, 'Coltrane');
            with recursive n(i) as (select 1 union all select i + 1 from n where i < 2500)
            insert into album (artist_id, title, price) select 1 + i % 2, 'Album ' || i, i % 20 from n;
            """;
        await cmd.ExecuteNonQueryAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _c.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    [Fact]
    public async Task Lists_objects_columns_and_the_autocomplete_schema()
    {
        var e = SqlEngines.Sqlite;
        Assert.Equal(["main"], await e.SchemasAsync(_c, Ct));
        Assert.Equal(["album", "artist"], (await e.ObjectsAsync(_c, "main", DbObjectKind.Table, Ct)).Select(o => o.Name));
        Assert.Equal(["priced"], (await e.ObjectsAsync(_c, "main", DbObjectKind.View, Ct)).Select(o => o.Name));
        var index = Assert.Single(await e.ObjectsAsync(_c, "main", DbObjectKind.Index, Ct));
        Assert.Equal(("album_artist", "album"), (index.Name, index.Table));
        Assert.Equal("album_touch", Assert.Single(await e.ObjectsAsync(_c, "main", DbObjectKind.Trigger, Ct)).Name);

        var cols = await e.ColumnsAsync(_c, new(DbObjectKind.Table, "album", "main"), Ct);
        Assert.Equal(["id", "artist_id", "title", "price"], cols.Select(c => c.Name));
        Assert.True(cols[0].PrimaryKey);
        Assert.Equal("9.99", cols[3].Default);

        var schema = await e.SchemaAsync(_c, Ct);
        Assert.Equal(["album", "artist", "priced"], schema.Tables.Select(t => t.Name));
        Assert.True(schema.Tables.Single(t => t.Name == "priced").IsView);
    }

    [Fact]
    public async Task Advanced_settings_set_the_pragmas()
    {
        var tuned = _target with { Settings = new DbConnectionSettings { ForeignKeys = false, BusyTimeoutMs = 1234, CacheSizeKb = 4096, JournalMode = SqliteJournalMode.Wal } };
        await using var c = await SqlEngines.Sqlite.OpenAsync(tuned, null, Ct);
        Assert.Equal(0L, await SqlEngines.ScalarAsync(c, "PRAGMA foreign_keys", Ct));
        Assert.Equal(1234L, await SqlEngines.ScalarAsync(c, "PRAGMA busy_timeout", Ct));
        Assert.Equal(-4096L, await SqlEngines.ScalarAsync(c, "PRAGMA cache_size", Ct));
        Assert.Equal("wal", await SqlEngines.ScalarAsync(c, "PRAGMA journal_mode", Ct));
        await using var d = await SqlEngines.Sqlite.OpenAsync(_target, null, Ct);
        Assert.Equal(1L, await SqlEngines.ScalarAsync(d, "PRAGMA foreign_keys", Ct)); // the default: enforced
    }

    [Fact]
    public async Task Describes_and_scripts_objects()
    {
        var album = new DbObject(DbObjectKind.Table, "album", "main");
        var details = await SqlEngines.Sqlite.DescribeAsync(_c, album, Ct);
        Assert.Contains(details.Facts, f => f.Label == "Rows" && f.Value.Replace(",", "").Replace(" ", "").Replace(" ", "") == "2500");
        Assert.Contains(details.Constraints, c => c.Kind == "Foreign key" && c.Definition.Contains("REFERENCES artist (id)"));
        Assert.Equal("album_artist", Assert.Single(details.Indexes).Name);
        Assert.StartsWith("CREATE TABLE album", await SqlEngines.Sqlite.DdlAsync(_c, album, Ct));
        Assert.Contains("CREATE VIEW priced", await SqlEngines.Sqlite.DdlAsync(_c, new(DbObjectKind.Schema, "main"), Ct));
        Assert.Equal("DROP TRIGGER album_touch;", SqlEngines.Sqlite.DropSql(new(DbObjectKind.Trigger, "album_touch", "main", "album")));
    }

    [Fact]
    public async Task Runs_statements_with_a_row_cap_that_fetch_more_continues()
    {
        List<SqlRunEvent> events = [];
        await using var run = new SqlRun(_c, SqlEngines.Sqlite,
            ["select * from album", "update artist set name = name", "select count(*) from artist", "select id, title, price, null as empty from album order by id"]);
        await run.ContinueAsync(1000, events.Add, Ct);
        Assert.True(run.IsPaused, string.Join(" | ", events));
        // An earlier statement's big result is cut (counted, not kept) so the script goes on.
        var cut = events.OfType<SqlRowsRead>().First();
        Assert.Equal((1000, false), (cut.Rows.Count, cut.HasMore));
        var messages = events.OfType<SqlMessage>().Select(m => m.Text.Replace("\u00a0", ",").Replace("\u202f", ",")).ToList();
        Assert.Contains(messages, m => m.Contains("1,500 more not kept"));
        Assert.Contains(messages, m => m.StartsWith("SELECT: 2,500 rows in", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.StartsWith("UPDATE: 2 rows affected", StringComparison.Ordinal));
        Assert.Equal(2L, events.OfType<SqlRowsRead>().ElementAt(1).Rows.Single()[0]);
        // The last statement's result pauses at the cap.
        var started = events.OfType<SqlResultStarted>().Last();
        Assert.Equal(["id", "title", "price", "empty"], started.Result.Columns.Select(c => c.Name));
        var first = events.OfType<SqlRowsRead>().Last();
        Assert.Equal((1000, true), (first.Rows.Count, first.HasMore));
        Assert.Equal(1L, first.Rows[0][0]);
        Assert.Null(first.Rows[0][3]);

        events.Clear();
        await run.ContinueAsync(1000, events.Add, Ct);
        Assert.Equal(1001L, Assert.IsType<SqlRowsRead>(events[0]).Rows[0][0]); // the row read ahead comes first, none skipped
        events.Clear();
        await run.ContinueAsync(5000, events.Add, Ct);
        Assert.True(run.IsDone);
        var last = events.OfType<SqlRowsRead>().First();
        Assert.Equal((500, false, 2500L), (last.Rows.Count, last.HasMore, last.Rows[^1][0]));
        Assert.StartsWith("SELECT: 2,500 rows in", events.OfType<SqlMessage>().Single().Text.Replace("\u00a0", ",").Replace("\u202f", ","));
    }

    [Fact]
    public async Task An_error_stops_the_run_and_says_which_statement()
    {
        List<SqlRunEvent> events = [];
        await using var run = new SqlRun(_c, SqlEngines.Sqlite, ["select 1", "select * from nope", "select 3"]);
        await run.ContinueAsync(100, events.Add, Ct);
        var error = events.OfType<SqlMessage>().Single(m => m.Kind == SqlMessageKind.Error);
        Assert.Equal(1, error.Statement);
        Assert.Contains("no such table", error.Text);
        Assert.True(run.IsDone);
        Assert.Single(events.OfType<SqlResultStarted>());
    }

    [Fact]
    public async Task Explain_query_plan_is_a_tree()
    {
        var plan = await SqlEngines.Sqlite.ExplainAsync(_c, "select * from album a join artist r on r.id = a.artist_id where a.price > 3 order by a.title", false, Ct);
        Assert.NotEmpty(plan.Root.Children);
        Assert.Contains(plan.Root.DepthFirst(), n => n.Title.Contains("album") || n.Title.Contains(" a"));
    }

    // ---- pm.sql.query ----

    string? Script(string script, out ScriptContext ctx)
    {
        var http = new HttpEngine(new System.Net.CookieContainer()) { SqlConnections = (name, resolve) => name == "music" ? _target : null };
        ctx = new ScriptContext(new VariableContext(), new RequestItem());
        return new ScriptEngine(http).Run(script, ctx, Ct);
    }

    [Fact]
    public void Script_query_returns_rows_as_objects_with_positional_params()
    {
        var error = Script("""
            const rows = pm.sql.query('music', 'select id, name from artist where id >= $1 order by id', [1]);
            pm.test('rows', () => pm.expect(rows.length).to.eql(2));
            pm.test('shape', () => pm.expect(rows[1]).to.eql({ id: 2, name: 'Coltrane' }));
            pm.test('capped', () => pm.expect(pm.sql.query('music', 'select * from album').length).to.eql(1000));
            """, out var ctx);
        Assert.Null(error);
        Assert.All(ctx.Tests, t => Assert.True(t.Passed, t.Error));
        Assert.Equal(3, ctx.Tests.Count);
    }

    [Theory]
    [InlineData("delete from artist")]
    [InlineData("insert into artist values (3, 'x')")]
    [InlineData("select 1; delete from artist")]
    [InlineData("update artist set name = 'x'")]
    public void Script_query_is_read_only(string sql)
    {
        var error = Script($"pm.sql.query('music', {System.Text.Json.JsonSerializer.Serialize(sql)});", out _);
        Assert.NotNull(error);
        var count = Script("pm.test('n', () => pm.expect(pm.sql.query('music', 'select count(*) as n from artist')[0].n).to.eql(2));", out var ctx);
        Assert.Null(count);
        Assert.True(ctx.Tests.Single().Passed); // nothing was changed
    }

    [Fact]
    public void Script_query_unknown_connection_is_an_error()
    {
        Assert.Contains("no database connection named", Script("pm.sql.query('nope', 'select 1')", out _));
        var noResolver = new ScriptEngine(new HttpEngine(new System.Net.CookieContainer())).Run("pm.sql.query('music', 'select 1')", new ScriptContext(new VariableContext(), new RequestItem()), Ct);
        Assert.Contains("not available", noResolver);
    }
}
