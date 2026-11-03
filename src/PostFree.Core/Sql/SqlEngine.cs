using System.Data.Common;

namespace PostFree.Core.Sql;

/// <summary>A connection with its <c>{{variables}}</c> resolved and its password attached: what an engine opens.</summary>
public sealed record SqlTarget(DbEngine Engine, string? Host, int? Port, string? Database, string? Username, string? Password,
    DbSslMode? SslMode, string? File, string? Options, bool ReadOnly, DbConnectionSettings? Settings = null, string? SslKeyPassphrase = null)
{
    /// <summary>The settings in effect (the defaults when the connection has none).</summary>
    public DbConnectionSettings Effective => Settings ?? DefaultSettings;

    static readonly DbConnectionSettings DefaultSettings = new();

    /// <summary>
    /// Resolves <paramref name="connection"/>'s fields with <paramref name="resolve"/> (the active environment's variables); a relative
    /// SQLite file is taken from <paramref name="workspaceRoot"/>.
    /// </summary>
    public static SqlTarget From(DbConnectionModel connection, string? password, Func<string, string> resolve, string workspaceRoot, string? sslKeyPassphrase = null)
    {
        string? R(string? s) => string.IsNullOrEmpty(s) ? s : resolve(s);
        var file = R(connection.File);
        if (!string.IsNullOrEmpty(file) && !Path.IsPathRooted(file)) file = Path.GetFullPath(Path.Combine(workspaceRoot, file));
        var settings = connection.Settings is { } s ? s with
        {
            RootCertificate = Rooted(R(s.RootCertificate)), ClientCertificate = Rooted(R(s.ClientCertificate)), ClientKey = Rooted(R(s.ClientKey)),
            SearchPath = R(s.SearchPath) ?? "",
        } : null;
        return new(connection.Engine, R(connection.Host), connection.Port, R(connection.Database), R(connection.Username), R(password),
            connection.SslMode, file, R(connection.Options), connection.ReadOnly, settings, R(sslKeyPassphrase));

        // Certificate paths inside the workspace may be relative to it.
        string Rooted(string? path) => string.IsNullOrEmpty(path) ? "" : Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(workspaceRoot, path));
    }
}

public enum DbObjectKind { Database, Schema, Table, View, MaterializedView, Function, Sequence, Index, Trigger, Type, Column }

/// <summary>
/// A database object. <see cref="Schema"/>: its schema (SQLite: "main"); <see cref="Table"/>: the table an index, trigger or column
/// belongs to; <see cref="Detail"/>: a column's type, a function's arguments.
/// </summary>
public sealed record DbObject(DbObjectKind Kind, string Name, string? Schema = null, string? Table = null, string? Detail = null);

/// <summary>A column for properties, the data editor and autocomplete.</summary>
public sealed record DbColumn(string Name, string Type, bool Nullable, string? Default, bool PrimaryKey, string? Comment = null);

public sealed record DbConstraint(string Name, string Kind, string Definition);

public sealed record DbIndex(string Name, string Definition);

/// <summary>An object's properties tab: <see cref="Facts"/> are label/value rows (size, rows, owner, comment...).</summary>
public sealed record DbObjectDetails(DbObject Object, IReadOnlyList<DbColumn> Columns, IReadOnlyList<DbConstraint> Constraints,
    IReadOnlyList<DbIndex> Indexes, IReadOnlyList<(string Label, string Value)> Facts);

/// <summary>A table or view with its columns, for autocomplete.</summary>
public sealed record SqlTable(string Schema, string Name, bool IsView, IReadOnlyList<DbColumn> Columns);

public sealed record SqlFunction(string Schema, string Name, string Arguments);

/// <summary>What autocomplete knows about one database; loaded once per connection and database (<see cref="ISqlEngine.SchemaAsync"/>).</summary>
public sealed record SqlSchema(DbEngine Engine, IReadOnlyList<string> Schemas, IReadOnlyList<SqlTable> Tables, IReadOnlyList<SqlFunction> Functions)
{
    public static SqlSchema Empty(DbEngine engine) => new(engine, [], [], []);
}

/// <summary>
/// One database engine: connect, metadata, dialect. Queries themselves run through ADO.NET (<see cref="SqlRun"/>), cancelled
/// with the CancellationToken (Npgsql sends a cancel request, SQLite interrupts).
/// </summary>
// NOTE: two engines. MySQL / SQL Server: one more implementation of this interface plus a case in SqlEngines.For.
public interface ISqlEngine
{
    DbEngine Kind { get; }
    /// <summary>The folders under a schema in the explorer, in order.</summary>
    IReadOnlyList<DbObjectKind> SchemaFolders { get; }
    /// <summary>Opens a connection to <paramref name="database"/> (null: the target's own).</summary>
    Task<DbConnection> OpenAsync(SqlTarget target, string? database, CancellationToken ct);
    /// <summary>Raises <paramref name="notice"/> for server notices (RAISE NOTICE) on <paramref name="connection"/> until disposed.</summary>
    IDisposable OnNotice(DbConnection connection, Action<string> notice);
    string Quote(string identifier);
    /// <summary>"schema"."name", or just the quoted name where the engine has one schema.</summary>
    string Qualified(DbObject obj);
    Task<IReadOnlyList<string>> DatabasesAsync(DbConnection connection, CancellationToken ct);
    Task<IReadOnlyList<string>> SchemasAsync(DbConnection connection, CancellationToken ct);
    Task<IReadOnlyList<DbObject>> ObjectsAsync(DbConnection connection, string schema, DbObjectKind kind, CancellationToken ct);
    Task<IReadOnlyList<DbColumn>> ColumnsAsync(DbConnection connection, DbObject table, CancellationToken ct);
    Task<SqlSchema> SchemaAsync(DbConnection connection, CancellationToken ct);
    Task<DbObjectDetails> DescribeAsync(DbConnection connection, DbObject obj, CancellationToken ct);
    Task<string> DdlAsync(DbConnection connection, DbObject obj, CancellationToken ct);
    string DropSql(DbObject obj);
    /// <summary>The plan of <paramref name="sql"/>; ANALYZE runs the statement, inside a transaction that is rolled back.</summary>
    Task<ExplainPlan> ExplainAsync(DbConnection connection, string sql, bool analyze, CancellationToken ct);
    /// <summary>Result column sources with their schema, table and column names (PostgreSQL reports numbers; one query per call).</summary>
    Task<IReadOnlyList<SqlColumnSource?>> NameSourcesAsync(DbConnection connection, IReadOnlyList<SqlColumnSource?> sources, CancellationToken ct);
}

public static class SqlEngines
{
    public static readonly ISqlEngine Postgres = new PostgresEngine(), Sqlite = new SqliteEngine();

    public static ISqlEngine For(DbEngine engine) => engine == DbEngine.Sqlite ? Sqlite : Postgres;

    public static string Name(DbEngine engine) => engine == DbEngine.Sqlite ? "SQLite" : "PostgreSQL";

    public static string KindName(DbObjectKind kind, bool plural = false) => (kind, plural) switch
    {
        (DbObjectKind.MaterializedView, false) => "Materialized view",
        (DbObjectKind.MaterializedView, true) => "Materialized views",
        (DbObjectKind.Index, true) => "Indexes",
        (_, true) => kind + "s",
        _ => kind.ToString(),
    };

    /// <summary>Runs a scalar query (metadata helpers).</summary>
    internal static async Task<object?> ScalarAsync(DbConnection c, string sql, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        var cmd = Command(c, sql, args);
        await using var cmdScope = cmd.ConfigureAwait(false);
        var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return v is DBNull ? null : v;
    }

    /// <summary>Reads every row of a metadata query.</summary>
    internal static async Task<List<object?[]>> RowsAsync(DbConnection c, string sql, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        var cmd = Command(c, sql, args);
        await using var cmdScope = cmd.ConfigureAwait(false);
        var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        List<object?[]> rows = [];
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    internal static DbCommand Command(DbConnection c, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        return cmd;
    }

    internal static string S(object? v) => v switch
    {
        null => "",
        string s => s,
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };
}
