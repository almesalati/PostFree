using System.Text;
using System.Text.Json;

namespace PostFree.Core.Sql;

/// <summary>
/// Finds a connection for <c>pf.sql.query</c> by name and resolves it with the script's variables; null when there is none.
/// Set by the app on <see cref="Http.HttpEngine.SqlConnections"/> (it knows the workspace's connections and their passwords).
/// </summary>
public delegate SqlTarget? SqlTargetResolver(string connectionName, Func<string, string> resolve);

/// <summary>
/// <c>pf.sql.query(connection, sql, params?)</c>: one read-only statement, rows as JSON objects. Enforced in the database, not by
/// looking at the SQL: PostgreSQL runs it in a READ ONLY transaction that is rolled back, SQLite opens the file read-only with
/// <c>PRAGMA query_only</c>; more than one statement is refused (a COMMIT can't end the read-only transaction). Parameters are
/// positional: <c>$1</c>, <c>$2</c>… in both engines.
/// </summary>
public static class SqlScript
{
    /// <param name="Text">The rows, as a JSON array of objects or as CSV.</param>
    /// <param name="HasMore">There were more rows than asked for.</param>
    public sealed record Result(string Text, bool HasMore);

    public const int MaxRows = 1000;

    /// <returns>A JSON array of row objects (at most <paramref name="maxRows"/>).</returns>
    public static async Task<string> QueryAsync(SqlTarget target, string sql, IReadOnlyList<object?> args, int maxRows, CancellationToken ct) =>
        (await ReadAsync(target, null, sql, args, maxRows, csv: false, ct).ConfigureAwait(false)).Text;

    /// <summary>As <see cref="QueryAsync"/>, on <paramref name="database"/> (null: the target's own), saying whether rows were left out.</summary>
    public static async Task<Result> ReadAsync(SqlTarget target, string? database, string sql, IReadOnlyList<object?> args, int maxRows, bool csv, CancellationToken ct)
    {
        var statements = SqlText.Split(sql);
        if (statements.Count != 1) throw new InvalidOperationException(statements.Count == 0 ? "pf.sql.query: no SQL given." : "pf.sql.query runs one statement at a time.");
        var text = sql.Substring(statements[0].Start, statements[0].Length);
        var engine = SqlEngines.For(target.Engine);
        var connection = await engine.OpenAsync(target with { ReadOnly = true }, database, ct).ConfigureAwait(false);
        await using var connectionScope = connection.ConfigureAwait(false);
        // SQLite: the file is open read-only with query_only set (a transaction there would take a write lock).
        var tx = target.Engine == DbEngine.Postgres ? await connection.BeginTransactionAsync(ct).ConfigureAwait(false) : null;
        try
        {
            return await RunAsync(connection, tx, text, target.Engine, args, maxRows, csv, ct).ConfigureAwait(false);
        }
        finally
        {
            if (tx is not null) await tx.DisposeAsync().ConfigureAwait(false);
        }
    }

    static async Task<Result> RunAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction? tx, string text, DbEngine engine,
        IReadOnlyList<object?> args, int maxRows, bool csv, CancellationToken ct)
    {
        if (tx is not null)
        {
            var ro = connection.CreateCommand();
            await using var roScope = ro.ConfigureAwait(false);
            ro.CommandText = "SET TRANSACTION READ ONLY";
            ro.Transaction = tx;
            await ro.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        var cmd = connection.CreateCommand();
        await using var cmdScope = cmd.ConfigureAwait(false);
        cmd.CommandText = text;
        cmd.Transaction = tx;
        for (var i = 0; i < args.Count; i++)
        {
            var p = cmd.CreateParameter();
            // Npgsql binds unnamed parameters to $1, $2…; SQLite takes "$1" as a parameter name.
            if (engine == DbEngine.Sqlite) p.ParameterName = "$" + (i + 1);
            p.Value = args[i] ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await using var readerScope = reader.ConfigureAwait(false);
        var names = new string[reader.FieldCount];
        for (var i = 0; i < names.Length; i++) names[i] = reader.GetName(i);
        SqlKind[] kinds = csv ? [.. names.Select((name, i) => SqlTypes.KindOf(reader.GetDataTypeName(i), name))] : [];
        List<object?[]> rows = [];
        var capped = false;
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (rows.Count == maxRows)
            {
                capped = true;
                break;
            }
            var row = new object?[names.Length];
            for (var i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        if (capped) cmd.Cancel(); // don't stream the rest of a large result just to drop it
        try { await reader.DisposeAsync().ConfigureAwait(false); }
        catch (System.Data.Common.DbException) when (capped) { /* the cancelled rest */ }
        if (tx is not null) await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        return new(csv ? SqlValues.ToCsv(names, kinds, rows) : Json(names, rows), capped);
    }

    static string Json(string[] names, List<object?[]> rows)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartArray();
            foreach (var row in rows)
            {
                w.WriteStartObject();
                for (var i = 0; i < names.Length; i++)
                {
                    w.WritePropertyName(names[i]);
                    SqlValues.WriteValue(w, row[i]);
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    /// <summary>Script arguments (a JSON array) as parameter values: numbers, strings, booleans, null.</summary>
    public static List<object?> Args(string? json)
    {
        if (string.IsNullOrEmpty(json) || json == "null") return [];
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("pf.sql.query: params must be an array ($1, $2…).");
        return [.. doc.RootElement.EnumerateArray().Select(e => e.ValueKind switch
        {
            JsonValueKind.Number => e.TryGetInt64(out var l) ? l : (object)e.GetDouble(),
            JsonValueKind.String => e.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => e.GetRawText(),
        })];
    }
}
