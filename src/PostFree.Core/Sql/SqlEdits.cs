using System.Data.Common;
using System.Text;

namespace PostFree.Core.Sql;

public enum SqlEditKind { Update, Insert, Delete }

/// <summary>
/// One pending change of the data editor. <see cref="Original"/>: the row as read (its primary key finds it; null for an insert).
/// <see cref="Values"/>: column index → new value, a string as typed or null for NULL (insert: the columns given; the rest get their defaults).
/// </summary>
public sealed record SqlEdit(SqlEditKind Kind, object?[]? Original, IReadOnlyDictionary<int, object?> Values);

/// <summary>A statement with its parameters; <see cref="Preview"/> inlines them as literals for the confirmation (the run uses parameters).</summary>
public sealed record SqlStatement(string Sql, IReadOnlyList<(string Name, object? Value)> Parameters)
{
    public string Preview
    {
        get
        {
            var s = Sql;
            // Longest names first: @p10 before @p1.
            foreach (var (name, value) in Parameters.OrderByDescending(p => p.Name.Length)) s = s.Replace("@" + name, SqlText.Literal(value), StringComparison.Ordinal);
            return s;
        }
    }
}

/// <summary>
/// The data editor's SQL: UPDATE / INSERT / DELETE by primary key, with parameters (no value is ever spliced into the text). On
/// PostgreSQL a typed-in string is cast to the column's type (<c>CAST(@p0 AS integer)</c>), as the server won't convert text
/// parameters implicitly; SQLite converts by column affinity.
/// </summary>
public static class SqlEdits
{
    /// <summary>Why a table can't be edited, or null when it can.</summary>
    public static string? ReadOnlyReason(DbObject table, IReadOnlyList<DbColumn> columns, bool readOnlyConnection) =>
        readOnlyConnection ? "This connection is read-only."
        : table.Kind != DbObjectKind.Table ? $"A {SqlEngines.KindName(table.Kind).ToLowerInvariant()} can't be edited here."
        : !columns.Any(c => c.PrimaryKey) ? "The table has no primary key, so a row can't be told apart from an identical one: editing is off."
        : null;

    public static List<SqlStatement> Build(ISqlEngine engine, DbObject table, IReadOnlyList<DbColumn> columns, IEnumerable<SqlEdit> edits)
    {
        var name = engine.Qualified(table);
        var key = columns.Select((c, i) => (c, i)).Where(x => x.c.PrimaryKey).Select(x => x.i).ToList();
        if (key.Count == 0) throw new InvalidOperationException("The table has no primary key.");
        List<SqlStatement> result = [];
        foreach (var edit in edits)
        {
            List<(string, object?)> args = [];
            string Param(int column, object? value)
            {
                if (value is null) return "NULL";
                // A GUID typed into a SQLite column that holds GUIDs as 16-byte BLOBs (.NET's Guid byte layout) is written the same way,
                // so it still matches and sorts with the others; a TEXT GUID column keeps text.
                // NOTE: decided from the row's own value (an insert has none, so it writes text); the column's declared type or a
                // sample of its values would cover inserts too.
                if (engine.Kind == DbEngine.Sqlite && value is string s && Guid.TryParse(s, out var guid)
                    && edit.Original is { } row && column < row.Length && row[column] is byte[] { Length: 16 })
                    value = guid.ToByteArray();
                var p = "p" + args.Count;
                args.Add((p, value));
                return engine.Kind == DbEngine.Postgres && value is string ? $"CAST(@{p} AS {columns[column].Type})" : "@" + p;
            }
            string Where()
            {
                var original = edit.Original ?? throw new InvalidOperationException("An update or delete needs the original row.");
                return string.Join(" AND ", key.Select(k => $"{engine.Quote(columns[k].Name)} = {Param(k, original[k])}"));
            }
            var sb = new StringBuilder();
            switch (edit.Kind)
            {
                case SqlEditKind.Update:
                    if (edit.Values.Count == 0) continue;
                    sb.Append($"UPDATE {name} SET ");
                    sb.AppendJoin(", ", edit.Values.OrderBy(v => v.Key).Select(v => $"{engine.Quote(columns[v.Key].Name)} = {Param(v.Key, v.Value)}"));
                    sb.Append(" WHERE ").Append(Where());
                    break;
                case SqlEditKind.Insert:
                    var set = edit.Values.OrderBy(v => v.Key).ToList();
                    if (set.Count == 0) sb.Append($"INSERT INTO {name} DEFAULT VALUES");
                    else
                    {
                        sb.Append($"INSERT INTO {name} (").AppendJoin(", ", set.Select(v => engine.Quote(columns[v.Key].Name))).Append(") VALUES (");
                        sb.AppendJoin(", ", set.Select(v => Param(v.Key, v.Value))).Append(')');
                    }
                    break;
                case SqlEditKind.Delete:
                    sb.Append($"DELETE FROM {name} WHERE ").Append(Where());
                    break;
            }
            result.Add(new(sb.ToString(), args));
        }
        return result;
    }

    /// <summary>
    /// Runs the statements in one transaction. An UPDATE or DELETE that matched no row (changed or deleted meanwhile) rolls the
    /// whole set back and throws.
    /// </summary>
    public static async Task ApplyAsync(DbConnection connection, IReadOnlyList<SqlStatement> statements, CancellationToken ct)
    {
        var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var txScope = tx.ConfigureAwait(false);
        foreach (var statement in statements)
        {
            var cmd = SqlEngines.Command(connection, statement.Sql, [.. statement.Parameters]);
            await using var cmdScope = cmd.ConfigureAwait(false);
            cmd.Transaction = tx;
            var affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            if (affected == 0 && !statement.Sql.StartsWith("INSERT", StringComparison.Ordinal))
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                throw new InvalidOperationException($"No row matched (it was changed or deleted meanwhile), so nothing was saved:\n{statement.Preview}");
            }
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The query that reads one whole value of a row by its key (the editor's "load full value").</summary>
    public static SqlStatement ValueSql(ISqlEngine engine, DbObject table, IReadOnlyList<DbColumn> columns, int column, object?[] original)
    {
        var key = columns.Select((c, i) => (c, i)).Where(x => x.c.PrimaryKey).Select(x => x.i).ToList();
        if (key.Count == 0) throw new InvalidOperationException("The table has no primary key.");
        List<(string, object?)> args = [];
        var where = string.Join(" AND ", key.Select(k =>
        {
            var p = "p" + args.Count;
            args.Add((p, original[k]));
            return $"{engine.Quote(columns[k].Name)} = {(engine.Kind == DbEngine.Postgres && original[k] is string ? $"CAST(@{p} AS {columns[k].Type})" : "@" + p)}";
        }));
        return new($"SELECT {engine.Quote(columns[column].Name)} FROM {engine.Qualified(table)} WHERE {where}", args);
    }

    /// <summary>The data editor's page query: the columns in table order, optional WHERE / ORDER BY as typed, LIMIT / OFFSET.</summary>
    public static string PageSql(ISqlEngine engine, DbObject table, IReadOnlyList<DbColumn> columns, string? filter, string? orderBy, int limit, long offset)
    {
        var sb = new StringBuilder("SELECT ");
        sb.AppendJoin(", ", columns.Select(c => engine.Quote(c.Name))).Append(" FROM ").Append(engine.Qualified(table));
        if (!string.IsNullOrWhiteSpace(filter)) sb.Append(" WHERE ").Append(filter.Trim());
        if (!string.IsNullOrWhiteSpace(orderBy)) sb.Append(" ORDER BY ").Append(orderBy.Trim());
        else if (columns.Any(c => c.PrimaryKey)) sb.Append(" ORDER BY ").AppendJoin(", ", columns.Where(c => c.PrimaryKey).Select(c => engine.Quote(c.Name)));
        sb.Append(" LIMIT ").Append(limit).Append(" OFFSET ").Append(offset);
        return sb.ToString();
    }
}
