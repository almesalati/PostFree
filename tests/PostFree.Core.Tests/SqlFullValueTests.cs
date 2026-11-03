using System.Data.Common;
using Microsoft.Data.Sqlite;
using PostFree.Core.Model;
using PostFree.Core.Sql;

namespace PostFree.Core.Tests;

/// <summary>"Load full value" in query results: where a result column comes from (the driver's metadata) and the keyed re-read of a capped value.</summary>
public sealed class SqlFullValueTests : IAsyncLifetime
{
    readonly string _file = Path.Combine(Path.GetTempPath(), "pf-full-" + Guid.NewGuid().ToString("N") + ".db");
    DbConnection _c = null!;
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly ISqlEngine Lite = SqlEngines.Sqlite;
    static readonly string Big = new string('x', SqlTypes.CellCap) + "the end";
    static readonly byte[] BigBlob = [.. Enumerable.Range(0, SqlTypes.CellCap + 10).Select(i => (byte)i)];
    static readonly Guid Id = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    public async ValueTask InitializeAsync()
    {
        SqliteEngine.CreateFile(_file);
        _c = await Lite.OpenAsync(new SqlTarget(DbEngine.Sqlite, null, null, null, null, null, null, _file, null, false), null, Ct);
        await using var cmd = _c.CreateCommand();
        cmd.CommandText = """
            create table doc (id integer primary key, body text, data blob);
            create table pair (a text, b integer, body text, primary key (a, b));
            create table loose (body text);
            create table guid_text (id text primary key, body text);
            create table guid_blob (id blob primary key, body text);
            insert into doc values (1, $big, $blob), (2, 'small', null);
            insert into pair values ('k', 7, $big);
            insert into loose values ($big);
            insert into guid_text values ($gt, $big);
            insert into guid_blob values ($gb, $big);
            """;
        cmd.Parameters.Add(new SqliteParameter("$big", Big));
        cmd.Parameters.Add(new SqliteParameter("$blob", BigBlob));
        cmd.Parameters.Add(new SqliteParameter("$gt", Id.ToString()));
        cmd.Parameters.Add(new SqliteParameter("$gb", Id.ToByteArray()));
        await cmd.ExecuteNonQueryAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _c.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    internal static async Task<SqlResultSet> Run(ISqlEngine engine, DbConnection c, string sql)
    {
        SqlResultSet? set = null;
        await using var run = new SqlRun(c, engine, [sql]);
        await run.ContinueAsync(100, e =>
        {
            if (e is SqlResultStarted s) set = s.Result;
            else if (e is SqlRowsRead r) r.Result.Rows.AddRange(r.Rows);
            else if (e is SqlMessage { Kind: SqlMessageKind.Error } m) throw new InvalidOperationException(m.Text);
        }, Ct);
        return set!;
    }

    [Fact]
    public async Task Result_columns_know_their_table_column()
    {
        var set = await Run(Lite, _c, "select d.id, d.body, length(d.body) as n, 1 from doc d");
        Assert.Equal([("doc", "id"), ("doc", "body"), (null, null), (null, null)], set.Columns.Select(c => (c.Source?.Table, c.Source?.Column)));
        Assert.Null(set.Columns[1].Source!.Schema); // the main database
    }

    [Fact]
    public async Task A_capped_value_is_read_again_by_its_rows_key()
    {
        var set = await Run(Lite, _c, "select id, body, data from doc order by id");
        Assert.IsType<SqlTruncated>(set.Rows[0][1]);
        var keyed = await SqlFullValues.ResolveAsync(Lite, _c, set.Columns, Ct);
        Assert.Null(keyed[1].Reason);
        Assert.Equal(Big, await SqlFullValues.ReadAsync(Lite, _c, keyed[1], set.Rows[0], set.Rows[0][1], Ct));
        Assert.Equal(BigBlob, await SqlFullValues.ReadAsync(Lite, _c, keyed[2], set.Rows[0], set.Rows[0][2], Ct));

        // A composite key in any order; the rowid of a table without a key.
        set = await Run(Lite, _c, "select body, b, a from pair");
        keyed = await SqlFullValues.ResolveAsync(Lite, _c, set.Columns, Ct);
        Assert.Equal(Big, await SqlFullValues.ReadAsync(Lite, _c, keyed[0], set.Rows[0], set.Rows[0][0], Ct));
        set = await Run(Lite, _c, "select rowid, body from loose");
        keyed = await SqlFullValues.ResolveAsync(Lite, _c, set.Columns, Ct);
        Assert.Equal(Big, await SqlFullValues.ReadAsync(Lite, _c, keyed[1], set.Rows[0], set.Rows[0][1], Ct));
    }

    [Fact]
    public async Task Guid_keys_text_or_blob_find_the_row()
    {
        foreach (var table in new[] { "guid_text", "guid_blob" })
        {
            var set = await Run(Lite, _c, $"select id, body from {table}");
            var keyed = await SqlFullValues.ResolveAsync(Lite, _c, set.Columns, Ct);
            Assert.Equal(Big, await SqlFullValues.ReadAsync(Lite, _c, keyed[1], set.Rows[0], set.Rows[0][1], Ct));
        }
    }

    [Fact]
    public async Task Says_why_a_value_cant_be_read_again()
    {
        var set = await Run(Lite, _c, "select body, body || '!' as shout from doc");
        var keyed = await SqlFullValues.ResolveAsync(Lite, _c, set.Columns, Ct);
        Assert.Contains("add it to the SELECT", keyed[0].Reason);
        Assert.Contains("(id)", keyed[0].Reason);
        Assert.Equal(SqlFullValues.ComputedReason, keyed[1].Reason);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SqlFullValues.ReadAsync(Lite, _c, keyed[1], set.Rows[0], set.Rows[0][1], Ct));
        Assert.Equal(SqlFullValues.ComputedReason, error.Message);

        keyed = await SqlFullValues.ResolveAsync(Lite, _c, (await Run(Lite, _c, "select body from loose")).Columns, Ct);
        Assert.Contains("add rowid", keyed[0].Reason);

        // The row changed since the run: nothing loads rather than a different value.
        set = await Run(Lite, _c, "select id, body from doc where id = 1");
        keyed = await SqlFullValues.ResolveAsync(Lite, _c, set.Columns, Ct);
        await using (var cmd = _c.CreateCommand())
        {
            cmd.CommandText = "update doc set body = 'changed' where id = 1";
            await cmd.ExecuteNonQueryAsync(Ct);
        }
        error = await Assert.ThrowsAsync<InvalidOperationException>(() => SqlFullValues.ReadAsync(Lite, _c, keyed[1], set.Rows[0], set.Rows[0][1], Ct));
        Assert.Contains("doesn't match", error.Message);
    }
}

/// <summary>The same against PostgreSQL: oid and column number named from the catalog; keys sent back as text and cast to their types (uuid too).</summary>
public sealed class PostgresFullValueTests(PostgresFixture db) : IClassFixture<PostgresFixture>
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly ISqlEngine Pg = SqlEngines.Postgres;

    [Fact]
    public async Task Capped_values_are_read_again_by_integer_and_uuid_keys()
    {
        Assert.SkipWhen(db.Unavailable is not null, db.Unavailable ?? "");
        await using var c = await Pg.OpenAsync(db.Target, null, Ct);
        await using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                create schema if not exists full_values;
                create table full_values.doc (id int primary key, body text, data bytea);
                create table full_values.gdoc (id uuid primary key, body text);
                create table full_values.loose (body text);
                insert into full_values.doc values (1, repeat('x', 300000) || 'end', decode(repeat('ab', 300000), 'hex'));
                insert into full_values.gdoc values ('0f8fad5b-d9cb-469f-a165-70867728950e', repeat('y', 300000) || 'end');
                insert into full_values.loose values (repeat('z', 300000));
                """;
            await cmd.ExecuteNonQueryAsync(Ct);
        }

        var set = await SqlFullValueTests.Run(Pg, c, "select d.body, d.id, d.data, length(d.body) from full_values.doc d");
        Assert.True(set.Columns[0].Source!.TableOid > 0);
        var keyed = await SqlFullValues.ResolveAsync(Pg, c, set.Columns, Ct);
        Assert.Equal(("full_values", "doc", "body"), (keyed[0].Table!.Schema, keyed[0].Table!.Name, keyed[0].Column!.Name));
        var body = Assert.IsType<string>(await SqlFullValues.ReadAsync(Pg, c, keyed[0], set.Rows[0], set.Rows[0][0], Ct));
        Assert.Equal(300003, body.Length);
        Assert.EndsWith("end", body);
        Assert.StartsWith("\\xabab", Assert.IsType<string>(await SqlFullValues.ReadAsync(Pg, c, keyed[2], set.Rows[0], set.Rows[0][2], Ct)));
        Assert.Equal(SqlFullValues.ComputedReason, keyed[3].Reason);

        set = await SqlFullValueTests.Run(Pg, c, "select id, body from full_values.gdoc");
        keyed = await SqlFullValues.ResolveAsync(Pg, c, set.Columns, Ct);
        Assert.EndsWith("end", Assert.IsType<string>(await SqlFullValues.ReadAsync(Pg, c, keyed[1], set.Rows[0], set.Rows[0][1], Ct)));

        keyed = await SqlFullValues.ResolveAsync(Pg, c, (await SqlFullValueTests.Run(Pg, c, "select body from full_values.loose")).Columns, Ct);
        Assert.Contains("no primary key", keyed[0].Reason);
        keyed = await SqlFullValues.ResolveAsync(Pg, c, (await SqlFullValueTests.Run(Pg, c, "select body from full_values.doc")).Columns, Ct);
        Assert.Contains("add it to the SELECT", keyed[0].Reason);
    }
}
