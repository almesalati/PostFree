using Microsoft.Data.Sqlite;
using PostFree.Core.Sql;

namespace PostFree.Core.Tests;

/// <summary>The data editor's SQL: by primary key, parameters (never spliced values), NULLs, quoting, PostgreSQL casts, one transaction.</summary>
public sealed class SqlEditsTests
{
    static readonly DbObject Table = new(DbObjectKind.Table, "Order Items", "shop");

    static readonly DbColumn[] Columns =
    [
        new("order_id", "integer", false, null, true),
        new("line", "integer", false, null, true),
        new("Note", "text", true, null, false),
        new("qty", "integer", true, "1", false),
    ];

    [Fact]
    public void Postgres_update_insert_delete_by_key_with_casts_for_typed_text()
    {
        var original = new object?[] { 7, 2, "old", 3 };
        var statements = SqlEdits.Build(SqlEngines.Postgres, Table, Columns,
        [
            new(SqlEditKind.Update, original, new Dictionary<int, object?> { [2] = null, [3] = "5" }),
            new(SqlEditKind.Insert, null, new Dictionary<int, object?> { [0] = "8", [1] = "1", [2] = "it's" }),
            new(SqlEditKind.Delete, original, new Dictionary<int, object?>()),
        ]);
        Assert.Equal(3, statements.Count);
        Assert.Equal("UPDATE shop.\"Order Items\" SET \"Note\" = NULL, qty = CAST(@p0 AS integer) WHERE order_id = @p1 AND line = @p2", statements[0].Sql);
        Assert.Equal([("p0", (object?)"5"), ("p1", 7), ("p2", 2)], statements[0].Parameters);
        Assert.Equal("UPDATE shop.\"Order Items\" SET \"Note\" = NULL, qty = CAST('5' AS integer) WHERE order_id = 7 AND line = 2", statements[0].Preview);
        Assert.Equal("INSERT INTO shop.\"Order Items\" (order_id, line, \"Note\") VALUES (CAST(@p0 AS integer), CAST(@p1 AS integer), CAST(@p2 AS text))", statements[1].Sql);
        Assert.Contains("'it''s'", statements[1].Preview);
        Assert.Equal("DELETE FROM shop.\"Order Items\" WHERE order_id = @p0 AND line = @p1", statements[2].Sql);
    }

    [Fact]
    public async Task Guid_keys_edit_as_uuid_on_postgres_and_as_16_byte_blobs_on_sqlite()
    {
        var id = Guid.NewGuid();
        DbColumn[] pg = [new("id", "uuid", false, "gen_random_uuid()", true), new("owner", "uuid", true, null, false)];
        var update = SqlEdits.Build(SqlEngines.Postgres, Table, pg, [new(SqlEditKind.Update, [id.ToString(), null], new Dictionary<int, object?> { [1] = id.ToString() })]);
        Assert.Equal("UPDATE shop.\"Order Items\" SET owner = CAST(@p0 AS uuid) WHERE id = CAST(@p1 AS uuid)", update[0].Sql);

        // SQLite, GUIDs kept as 16-byte BLOBs (.NET's Guid byte layout): the key matches as read, a typed GUID is written as bytes too.
        await using var c = new SqliteConnection("Data Source=:memory:");
        await c.OpenAsync(TestContext.Current.CancellationToken);
        await using (var create = c.CreateCommand())
        {
            create.CommandText = "create table t (id blob primary key, ref blob, name text); insert into t values ($id, $ref, 'a');";
            create.Parameters.AddWithValue("$id", id.ToByteArray());
            create.Parameters.AddWithValue("$ref", Guid.Empty.ToByteArray());
            await create.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        DbColumn[] lite = [new("id", "blob", false, null, true), new("ref", "blob", true, null, false), new("name", "text", true, null, false)];
        var row = new object?[] { id.ToByteArray(), Guid.Empty.ToByteArray(), "a" };
        var other = Guid.NewGuid();
        var edits = SqlEdits.Build(SqlEngines.Sqlite, new DbObject(DbObjectKind.Table, "t", "main"), lite,
            [new(SqlEditKind.Update, row, new Dictionary<int, object?> { [1] = other.ToString(), [2] = "b" })]);
        Assert.IsType<byte[]>(edits[0].Parameters[0].Value);
        await SqlEdits.ApplyAsync(c, edits, TestContext.Current.CancellationToken);
        await using var read = c.CreateCommand();
        read.CommandText = "select typeof(ref), ref, name from t";
        await using var r = await read.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        Assert.True(await r.ReadAsync(TestContext.Current.CancellationToken));
        Assert.Equal(("blob", other, "b"), (r.GetString(0), new Guid((byte[])r[1]), r.GetString(2)));
    }

    [Fact]
    public void Sqlite_needs_no_casts_and_unchanged_updates_are_skipped()
    {
        var statements = SqlEdits.Build(SqlEngines.Sqlite, Table, Columns,
        [
            new(SqlEditKind.Update, [1, 1, "a", 1], new Dictionary<int, object?>()),
            new(SqlEditKind.Update, [1, 1, "a", 1], new Dictionary<int, object?> { [2] = "b" }),
            new(SqlEditKind.Insert, null, new Dictionary<int, object?>()),
        ]);
        Assert.Equal(["UPDATE \"Order Items\" SET Note = @p0 WHERE order_id = @p1 AND line = @p2", "INSERT INTO \"Order Items\" DEFAULT VALUES"], statements.Select(s => s.Sql));
    }

    [Fact]
    public void Without_a_primary_key_the_table_is_read_only()
    {
        DbColumn[] noKey = [new("a", "text", true, null, false)];
        Assert.Contains("no primary key", SqlEdits.ReadOnlyReason(Table, noKey, false));
        Assert.Equal("This connection is read-only.", SqlEdits.ReadOnlyReason(Table, Columns, true));
        Assert.Contains("view", SqlEdits.ReadOnlyReason(Table with { Kind = DbObjectKind.View }, Columns, false));
        Assert.Null(SqlEdits.ReadOnlyReason(Table, Columns, false));
        Assert.Throws<InvalidOperationException>(() => SqlEdits.Build(SqlEngines.Sqlite, Table, noKey, [new(SqlEditKind.Delete, ["x"], new Dictionary<int, object?>())]));
    }

    [Fact]
    public void Page_query_orders_by_key_unless_told_otherwise()
    {
        Assert.Equal("SELECT order_id, line, \"Note\", qty FROM shop.\"Order Items\" ORDER BY order_id, line LIMIT 100 OFFSET 200",
            SqlEdits.PageSql(SqlEngines.Postgres, Table, Columns, null, null, 100, 200));
        Assert.Equal("SELECT order_id, line, Note, qty FROM \"Order Items\" WHERE qty > 2 ORDER BY qty desc LIMIT 10 OFFSET 0",
            SqlEdits.PageSql(SqlEngines.Sqlite, Table, Columns, " qty > 2 ", "qty desc", 10, 0));
    }

    [Fact]
    public async Task Apply_runs_in_one_transaction_and_rolls_back_when_a_row_is_gone()
    {
        var file = Path.Combine(Path.GetTempPath(), "pf-edit-" + Guid.NewGuid().ToString("N") + ".db");
        SqliteEngine.CreateFile(file);
        try
        {
            var target = new SqlTarget(DbEngine.Sqlite, null, null, null, null, null, null, file, null, false);
            await using var c = await SqlEngines.Sqlite.OpenAsync(target, null, TestContext.Current.CancellationToken);
            await using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "create table t (id integer primary key, name text); insert into t values (1, 'a'), (2, 'b');";
                await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
            var table = new DbObject(DbObjectKind.Table, "t", "main");
            var cols = await SqlEngines.Sqlite.ColumnsAsync(c, table, TestContext.Current.CancellationToken);
            await SqlEdits.ApplyAsync(c, SqlEdits.Build(SqlEngines.Sqlite, table, cols,
            [
                new(SqlEditKind.Update, [1L, "a"], new Dictionary<int, object?> { [1] = null }),
                new(SqlEditKind.Insert, null, new Dictionary<int, object?> { [1] = "c" }),
            ]), TestContext.Current.CancellationToken);
            Assert.Equal("1:NULL 2:b 3:c", await Dump(c));

            var bad = SqlEdits.Build(SqlEngines.Sqlite, table, cols,
            [
                new(SqlEditKind.Delete, [2L, "b"], new Dictionary<int, object?>()),
                new(SqlEditKind.Update, [99L, "gone"], new Dictionary<int, object?> { [1] = "x" }),
            ]);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => SqlEdits.ApplyAsync(c, bad, TestContext.Current.CancellationToken));
            Assert.Contains("No row matched", ex.Message);
            Assert.Equal("1:NULL 2:b 3:c", await Dump(c)); // the delete was rolled back too
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    static async Task<string> Dump(System.Data.Common.DbConnection c)
    {
        var rows = await SqlEngines.RowsAsync(c, "select id, name from t order by id", TestContext.Current.CancellationToken);
        return string.Join(" ", rows.Select(r => $"{r[0]}:{r[1] ?? "NULL"}"));
    }
}
