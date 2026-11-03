using System.Data.Common;
using System.Globalization;
using Microsoft.Data.Sqlite;
using static PostFree.Core.Sql.SqlEngines;

namespace PostFree.Core.Sql;

/// <summary>SQLite through Microsoft.Data.Sqlite: one database ("main"), metadata from sqlite_master and the table pragmas, DDL as stored.</summary>
public sealed class SqliteEngine : ISqlEngine
{
    public const string Main = "main";

    public DbEngine Kind => DbEngine.Sqlite;

    public IReadOnlyList<DbObjectKind> SchemaFolders { get; } = [DbObjectKind.Table, DbObjectKind.View, DbObjectKind.Index, DbObjectKind.Trigger];

    /// <summary>
    /// The file must exist (no database is created by opening a mistyped path; the New connection dialog creates one on purpose).
    /// Read-only connections open the file read-only and set <c>PRAGMA query_only</c>.
    /// </summary>
    public static string ConnectionString(SqlTarget t)
    {
        var b = new SqliteConnectionStringBuilder(t.Options ?? "")
        {
            DataSource = t.File ?? "",
            Mode = t.ReadOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Pooling = false, // a pooled handle would keep the file locked after its tab closed
        };
        // NOTE: the bundled SQLite does not encrypt, so a password only works with an encrypting SQLite build; it is passed through.
        if (t.Password is { Length: > 0 } p) b.Password = p;
        return b.ToString();
    }

    public async Task<DbConnection> OpenAsync(SqlTarget target, string? database, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(target.File)) throw new InvalidOperationException("No database file set for this connection.");
        if (!File.Exists(target.File)) throw new FileNotFoundException($"The database file does not exist: {target.File}", target.File);
        var c = new SqliteConnection(ConnectionString(target));
        try
        {
            await c.OpenAsync(ct).ConfigureAwait(false);
            var s = target.Effective;
            var pragmas = $"PRAGMA busy_timeout = {s.BusyTimeoutMs}; PRAGMA foreign_keys = {(s.ForeignKeys ? "ON" : "OFF")};";
            if (s.CacheSizeKb > 0) pragmas += $" PRAGMA cache_size = -{s.CacheSizeKb};";
            if (s.JournalMode != SqliteJournalMode.Default && !target.ReadOnly) pragmas += $" PRAGMA journal_mode = {s.JournalMode.ToString().ToUpperInvariant()};";
            if (target.ReadOnly) pragmas += " PRAGMA query_only = ON;";
            await ExecAsync(c, pragmas, ct).ConfigureAwait(false);
        }
        catch
        {
            await c.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return c;
    }

    /// <summary>Creates an empty database file (the New connection dialog's Create).</summary>
    public static void CreateFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA user_version = 0"; // writes the header page: a 0-byte file is not a database yet
        cmd.ExecuteNonQuery();
    }

    static async Task ExecAsync(DbConnection c, string sql, CancellationToken ct)
    {
        var cmd = Command(c, sql);
        await using var cmdScope = cmd.ConfigureAwait(false);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public IDisposable OnNotice(DbConnection connection, Action<string> notice) => Nothing.Instance;

    sealed class Nothing : IDisposable
    {
        public static readonly Nothing Instance = new();
        public void Dispose() { }
    }

    public string Quote(string identifier) => SqlText.QuoteSqlite(identifier);

    public string Qualified(DbObject obj) => Quote(obj.Name);

    public Task<IReadOnlyList<string>> DatabasesAsync(DbConnection connection, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([Main]);

    public Task<IReadOnlyList<string>> SchemasAsync(DbConnection connection, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([Main]);

    static string TypeOf(DbObjectKind kind) => kind switch
    {
        DbObjectKind.Table => "table",
        DbObjectKind.View => "view",
        DbObjectKind.Index => "index",
        DbObjectKind.Trigger => "trigger",
        _ => throw new NotSupportedException(kind.ToString()),
    };

    public async Task<IReadOnlyList<DbObject>> ObjectsAsync(DbConnection connection, string schema, DbObjectKind kind, CancellationToken ct)
    {
        var rows = await RowsAsync(connection, "select name, tbl_name from sqlite_master where type = @t and name not like 'sqlite\\_%' escape '\\' order by name",
            ct, ("t", TypeOf(kind))).ConfigureAwait(false);
        return [.. rows.Select(r => new DbObject(kind, S(r[0]), Main, kind is DbObjectKind.Index or DbObjectKind.Trigger ? S(r[1]) : null))];
    }

    public async Task<IReadOnlyList<DbColumn>> ColumnsAsync(DbConnection connection, DbObject table, CancellationToken ct)
    {
        var rows = await RowsAsync(connection, "select name, type, \"notnull\", dflt_value, pk from pragma_table_info(@t) order by cid", ct, ("t", table.Name)).ConfigureAwait(false);
        return [.. rows.Select(r => new DbColumn(S(r[0]), S(r[1]), r[2] is not 1L, r[3] as string, r[4] is long pk && pk > 0))];
    }

    public async Task<SqlSchema> SchemaAsync(DbConnection connection, CancellationToken ct)
    {
        var rows = await RowsAsync(connection, """
            select m.name, m.type = 'view', p.name, p.type from sqlite_master m join pragma_table_info(m.name) p
            where m.type in ('table', 'view') and m.name not like 'sqlite\_%' escape '\' order by m.name, p.cid
            """, ct).ConfigureAwait(false);
        List<SqlTable> tables = [.. rows.GroupBy(r => S(r[0])).Select(g => new SqlTable(Main, g.Key, g.First()[1] is 1L,
            [.. g.Select(r => new DbColumn(S(r[2]), S(r[3]), true, null, false))]))];
        return new(DbEngine.Sqlite, [Main], tables, []);
    }

    public async Task<DbObjectDetails> DescribeAsync(DbConnection connection, DbObject obj, CancellationToken ct)
    {
        List<(string, string)> facts = [("Kind", KindName(obj.Kind))];
        IReadOnlyList<DbColumn> columns = [];
        List<DbConstraint> constraints = [];
        List<DbIndex> indexes = [];
        if (obj.Table is { } owner) facts.Add(("Table", owner));
        if (obj.Kind is DbObjectKind.Table or DbObjectKind.View)
        {
            columns = await ColumnsAsync(connection, obj, ct).ConfigureAwait(false);
            if (obj.Kind == DbObjectKind.Table)
            {
                // NOTE: an exact count, which reads the whole table (SQLite keeps no estimate); fine for the files this targets.
                var count = await ScalarAsync(connection, $"select count(*) from {Quote(obj.Name)}", ct).ConfigureAwait(false);
                facts.Add(("Rows", count is long n ? n.ToString("N0", CultureInfo.CurrentCulture) : ""));
                var pk = columns.Where(c => c.PrimaryKey).Select(c => Quote(c.Name)).ToList();
                if (pk.Count > 0) constraints.Add(new("primary key", "Primary key", $"PRIMARY KEY ({string.Join(", ", pk)})"));
                foreach (var fk in (await RowsAsync(connection, "select id, \"table\", \"from\", \"to\" from pragma_foreign_key_list(@t) order by id, seq", ct, ("t", obj.Name)).ConfigureAwait(false)).GroupBy(r => r[0]))
                    constraints.Add(new($"foreign key {fk.Key}", "Foreign key",
                        $"FOREIGN KEY ({string.Join(", ", fk.Select(r => Quote(S(r[2]))))}) REFERENCES {Quote(S(fk.First()[1]))} ({string.Join(", ", fk.Select(r => Quote(S(r[3]))))})"));
                foreach (var r in await RowsAsync(connection, "select name, sql from sqlite_master where type = 'index' and tbl_name = @t order by name", ct, ("t", obj.Name)).ConfigureAwait(false))
                    indexes.Add(new(S(r[0]), r[1] as string ?? "(automatic index)"));
            }
        }
        var file = (connection as SqliteConnection)?.DataSource;
        if (!string.IsNullOrEmpty(file)) facts.Add(("File", file));
        return new(obj, columns, constraints, indexes, facts);
    }

    public async Task<string> DdlAsync(DbConnection connection, DbObject obj, CancellationToken ct)
    {
        if (obj.Kind is DbObjectKind.Database or DbObjectKind.Schema)
        {
            var all = await RowsAsync(connection, "select sql from sqlite_master where sql is not null and name not like 'sqlite\\_%' escape '\\' order by type = 'table' desc, type = 'view' desc, name", ct).ConfigureAwait(false);
            return string.Join("\n\n", all.Select(r => S(r[0]) + ";"));
        }
        var sql = await ScalarAsync(connection, "select sql from sqlite_master where type = @t and name = @n", ct, ("t", TypeOf(obj.Kind)), ("n", obj.Name)).ConfigureAwait(false);
        return sql is string s ? s + ";" : $"-- {obj.Name}: no stored definition";
    }

    public string DropSql(DbObject obj) => $"DROP {TypeOf(obj.Kind).ToUpperInvariant()} {Quote(obj.Name)};";

    public async Task<ExplainPlan> ExplainAsync(DbConnection connection, string sql, bool analyze, CancellationToken ct)
    {
        // NOTE: SQLite has no EXPLAIN ANALYZE: analyze shows the same query plan (no timings).
        var rows = await RowsAsync(connection, "EXPLAIN QUERY PLAN " + sql, ct).ConfigureAwait(false);
        return ExplainPlan.FromSqliteRows(rows.Select(r => (Convert.ToInt64(r[0], CultureInfo.InvariantCulture), Convert.ToInt64(r[1], CultureInfo.InvariantCulture), S(r[3]))));
    }

    /// <summary>SQLite reports result column sources by name already.</summary>
    public Task<IReadOnlyList<SqlColumnSource?>> NameSourcesAsync(DbConnection connection, IReadOnlyList<SqlColumnSource?> sources, CancellationToken ct) => Task.FromResult(sources);
}
