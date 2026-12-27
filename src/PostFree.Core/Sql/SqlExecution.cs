using System.Buffers;
using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace PostFree.Core.Sql;

/// <summary>A result column; <see cref="Source"/>: the table column its values are read from, as the driver reports it (null: computed).</summary>
public sealed record SqlColumnInfo(string Name, string Type, SqlColumnSource? Source = null);

/// <summary>
/// The table column behind a result column. PostgreSQL reports it by number (<see cref="TableOid"/>, <see cref="Attribute"/>), named on
/// demand by <see cref="ISqlEngine.NameSourcesAsync"/>; SQLite by name (<see cref="Schema"/> null for the main database).
/// </summary>
public sealed record SqlColumnSource(string? Schema, string? Table, string? Column, uint TableOid = 0, short Attribute = 0);

/// <summary>One result set of a run. <see cref="Rows"/> grows as more are fetched (by whoever owns the set: the UI applies them).</summary>
public sealed class SqlResultSet(int statement, IReadOnlyList<SqlColumnInfo> columns)
{
    public int Statement { get; } = statement;
    public IReadOnlyList<SqlColumnInfo> Columns { get; } = columns;
    public List<object?[]> Rows { get; } = [];
    /// <summary>The run paused at the row cap with rows of this set still unread (<see cref="SqlRun.ContinueAsync"/> reads on).</summary>
    public bool HasMore { get; set; }
}

public enum SqlMessageKind { Info, Notice, Error }

public abstract record SqlRunEvent;
/// <summary>A new result set; its first rows follow as <see cref="SqlRowsRead"/>.</summary>
public sealed record SqlResultStarted(SqlResultSet Result) : SqlRunEvent;
/// <summary>Rows read for <see cref="Result"/> (not yet in its Rows list: the receiver appends them).</summary>
public sealed record SqlRowsRead(SqlResultSet Result, List<object?[]> Rows, bool HasMore) : SqlRunEvent;
/// <param name="Statement">Index of the statement, or null for a run-level message.</param>
/// <param name="Position">Offset of an error in the statement's text (PostgreSQL reports it; for SQLite, the token its message names), else null.</param>
/// <param name="Partial">The statement's result was cut to its first page because more statements followed: running it on its own pages through all of it.</param>
public sealed record SqlMessage(SqlMessageKind Kind, string Text, int? Statement = null, int? Position = null, bool Partial = false) : SqlRunEvent;

/// <summary>
/// A run of one or more statements on an open connection, as a resumable cursor: <see cref="ContinueAsync"/> executes statements
/// in order and reads their result sets until <c>maxRows</c> rows were read, then pauses with the reader open, so "Fetch more"
/// is another call. Each statement gets its own command (its own timing, row count and error); an error stops the run.
/// Not thread-safe: one call at a time.
/// </summary>
/// <param name="commandTimeoutSeconds">Per statement; 0 runs until cancelled.</param>
public sealed class SqlRun(DbConnection connection, ISqlEngine engine, IReadOnlyList<string> statements, int commandTimeoutSeconds = 0) : IAsyncDisposable
{
    int _next;
    DbCommand? _command;
    DbDataReader? _reader;
    SqlResultSet? _current;
    int _statementRows;
    readonly Stopwatch _clock = new();

    public IReadOnlyList<string> Statements => statements;
    /// <summary>Paused at the row cap with rows unread.</summary>
    public bool IsPaused => _reader is not null;
    public bool IsDone => _reader is null && _next >= statements.Count;

    public async Task ContinueAsync(int maxRows, Action<SqlRunEvent> report, CancellationToken ct)
    {
        using var notices = engine.OnNotice(connection, text => report(new SqlMessage(SqlMessageKind.Notice, text, _next - 1)));
        var budget = maxRows;
        try
        {
            while (true)
            {
                if (_reader is null)
                {
                    if (_next >= statements.Count) return;
                    _command = connection.CreateCommand();
                    _command.CommandText = statements[_next++];
                    _command.CommandTimeout = commandTimeoutSeconds; // 0: cancelled by the user, not a clock
                    // PostgreSQL values come back as the server's text, as psql shows them: any type reads (enums, ranges, PostGIS,
                    // a type created a moment ago), and the data editor casts them back by column type.
                    if (_command is Npgsql.NpgsqlCommand npgsql) npgsql.AllResultTypesAreUnknown = true;
                    _clock.Restart();
                    _statementRows = 0;
                    _reader = await _command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct).ConfigureAwait(false);
                    StartResult(report);
                    budget = maxRows; // per result set
                }
                if (_current is not null)
                {
                    List<object?[]> rows = [];
                    if (_peeked is { } peeked)
                    {
                        rows.Add(peeked);
                        (_peeked, budget) = (null, budget - 1);
                    }
                    while (budget > 0 && await _reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        rows.Add(ReadValues(_reader));
                        budget--;
                    }
                    _statementRows += rows.Count;
                    // Out of budget: read one more row to know whether to pause (it leads the next call's rows).
                    if (budget == 0 && await _reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        if (_next >= statements.Count)
                        {
                            _peeked = ReadValues(_reader);
                            _current.HasMore = true;
                            report(new SqlRowsRead(_current, rows, HasMore: true));
                            return;
                        }
                        // More statements follow: pausing here would hold them back, so the rest of this set is counted, not kept
                        // (sequential access: skipped rows are never materialized).
                        var skipped = 1L;
                        while (await _reader.ReadAsync(ct).ConfigureAwait(false)) skipped++;
                        _statementRows += (int)Math.Min(skipped, int.MaxValue - _statementRows);
                        _current.HasMore = false;
                        report(new SqlRowsRead(_current, rows, HasMore: false));
                        report(new SqlMessage(SqlMessageKind.Info,
                            $"Result cut: {(_current.Rows.Count + rows.Count).ToString("N0", CultureInfo.CurrentCulture)} rows shown, {skipped.ToString("N0", CultureInfo.CurrentCulture)} more not kept (run the statement on its own to page through them).", _next - 1, Partial: true));
                        budget = maxRows;
                        if (await _reader.NextResultAsync(ct).ConfigureAwait(false)) { StartResult(report); continue; }
                        var affected0 = _reader.RecordsAffected;
                        await CloseReaderAsync().ConfigureAwait(false);
                        report(new SqlMessage(SqlMessageKind.Info, Summary(affected0), _next - 1));
                        continue;
                    }
                    _current.HasMore = false;
                    report(new SqlRowsRead(_current, rows, HasMore: false));
                }
                if (await _reader.NextResultAsync(ct).ConfigureAwait(false))
                {
                    StartResult(report);
                    budget = maxRows;
                    continue;
                }
                var affected = _reader.RecordsAffected;
                await CloseReaderAsync().ConfigureAwait(false);
                report(new SqlMessage(SqlMessageKind.Info, Summary(affected), _next - 1));
            }
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or OperationCanceledException or IOException or TimeoutException)
        {
            var at = _next - 1;
            await CloseReaderAsync().ConfigureAwait(false);
            _next = statements.Count; // an error ends the run
            report(ex is OperationCanceledException
                ? new SqlMessage(SqlMessageKind.Error, "Cancelled.", at)
                : new SqlMessage(SqlMessageKind.Error, ErrorText(ex), at, ex switch
                {
                    Npgsql.PostgresException { Position: > 0 } pg => pg.Position - 1,
                    SqliteException sqlite when at >= 0 && at < statements.Count => SqlText.SqlitePosition(sqlite.Message, statements[at]),
                    _ => null,
                }));
        }
    }

    /// <summary>The row read ahead when the last call paused.</summary>
    object?[]? _peeked;

    void StartResult(Action<SqlRunEvent> report)
    {
        _current = null;
        if (_reader is not { FieldCount: > 0 } reader) return;
        var columns = new SqlColumnInfo[reader.FieldCount];
        var sources = connection is SqliteConnection sqlite ? SqliteSources(sqlite, statements[_next - 1], reader) : Sources(reader);
        for (var i = 0; i < columns.Length; i++) columns[i] = new(reader.GetName(i), SafeTypeName(reader, i), sources?[i]);
        _current = new SqlResultSet(_next - 1, columns);
        report(new SqlResultStarted(_current));
    }

    /// <summary>
    /// Where each column's values come from, from the result's metadata: Npgsql's table oid and column number (from the row description,
    /// no query: the reader runs without KeyInfo), SQLite's base table and column (sqlite3_column_table_name / origin_name). Null when
    /// the driver can't tell.
    /// </summary>
    static SqlColumnSource?[]? Sources(DbDataReader reader)
    {
        try
        {
            if (!reader.CanGetColumnSchema()) return null;
            var schema = reader.GetColumnSchema();
            var sources = new SqlColumnSource?[reader.FieldCount];
            for (var i = 0; i < schema.Count && i < sources.Length; i++)
                sources[i] = schema[i] switch
                {
                    Npgsql.Schema.NpgsqlDbColumn pg => pg.TableOID > 0 && pg.ColumnAttributeNumber is > 0 and var n ? new(null, null, null, pg.TableOID, n) : null,
                    { BaseTableName: { Length: > 0 } table, BaseColumnName: { Length: > 0 } column } c =>
                        new(c.BaseSchemaName is { Length: > 0 } s && s != SqliteEngine.Main ? s : null, table, column),
                    _ => null,
                };
            return sources;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or InvalidCastException or DbException) { return null; }
    }

    /// <summary>
    /// SQLite's sources from the statement prepared again (not run): sqlite3_column_table_name / origin_name / database_name. The
    /// driver's GetColumnSchema scans the table for each column's storage class, a cost that grows with the table, not the result.
    /// </summary>
    static SqlColumnSource?[]? SqliteSources(SqliteConnection connection, string sql, DbDataReader reader)
    {
        if (connection.Handle is not { } db || raw.sqlite3_prepare_v2(db, sql, out var stmt, out _) != raw.SQLITE_OK) return null;
        using (stmt)
        {
            var count = reader.FieldCount;
            if (stmt.IsInvalid || raw.sqlite3_column_count(stmt) != count) return null; // not this statement's result
            var sources = new SqlColumnSource?[count];
            for (var i = 0; i < count; i++)
            {
                if (raw.sqlite3_column_name(stmt, i).utf8_to_string() != reader.GetName(i)) return null;
                var (table, column) = (raw.sqlite3_column_table_name(stmt, i).utf8_to_string(), raw.sqlite3_column_origin_name(stmt, i).utf8_to_string());
                var schema = raw.sqlite3_column_database_name(stmt, i).utf8_to_string();
                if (table is { Length: > 0 } && column is { Length: > 0 })
                    sources[i] = new(schema is { Length: > 0 } && schema != SqliteEngine.Main ? schema : null, table, column);
            }
            return sources;
        }
    }

    static object?[] ReadValues(DbDataReader reader)
    {
        var row = new object?[reader.FieldCount];
        for (var i = 0; i < row.Length; i++)
        {
            if (reader.IsDBNull(i)) continue;
            try { row[i] = ReadCell(reader, i); }
            catch (Exception ex) when (ex is InvalidCastException or OverflowException or NotSupportedException or ArgumentException)
            {
                row[i] = $"<{SafeTypeName(reader, i)}: {ex.Message}>";
            }
        }
        return row;
    }

    /// <summary>The text read buffer, one per thread that reads (a run reads on one thread at a time; <see cref="ReadCell"/> doesn't await).</summary>
    [ThreadStatic] static char[]? Chars;

    /// <summary>
    /// One value, cut at <see cref="SqlTypes.CellCap"/>: PostgreSQL text is read through a reader that stops there (the reader runs
    /// with sequential access, so the rest is skipped, never buffered); a longer SQLite text or blob is cut once read (SQLite hands
    /// over a column's value whole).
    /// </summary>
    static object? ReadCell(DbDataReader reader, int i)
    {
        if (reader is Npgsql.NpgsqlDataReader)
        {
            using var text = reader.GetTextReader(i);
            // Most values fit the buffer (one read, one string); a longer one goes on in a pooled buffer that grows up to the cap.
            var buffer = Chars ??= new char[4096];
            var n = text.ReadBlock(buffer, 0, buffer.Length);
            if (n < buffer.Length) return new string(buffer, 0, n);
            var big = ArrayPool<char>.Shared.Rent(buffer.Length * 4);
            try
            {
                buffer.AsSpan().CopyTo(big);
                while (n < SqlTypes.CellCap)
                {
                    if (n == big.Length)
                    {
                        var grown = ArrayPool<char>.Shared.Rent(Math.Min(big.Length * 2, SqlTypes.CellCap));
                        big.AsSpan(0, n).CopyTo(grown);
                        ArrayPool<char>.Shared.Return(big);
                        big = grown;
                    }
                    var read = text.Read(big, n, Math.Min(big.Length, SqlTypes.CellCap) - n);
                    if (read == 0) break;
                    n += read;
                }
                var value = new string(big, 0, n);
                return n >= SqlTypes.CellCap && text.Peek() >= 0 ? new SqlTruncated(value, -1) : value;
            }
            finally { ArrayPool<char>.Shared.Return(big); }
        }
        // NOTE: a SQLite value over the cap is read whole, then cut (the driver copies a blob whole even for GetBytes); a huge value
        // costs its size in memory for a moment. Reading it through SqliteBlob (incremental I/O, needs the rowid) is the upgrade.
        return reader.GetValue(i) switch
        {
            string { Length: > SqlTypes.CellCap } s => new SqlTruncated(s[..SqlTypes.CellCap], s.Length),
            byte[] { Length: > SqlTypes.CellCap } b => new SqlTruncated(b[..SqlTypes.CellCap], b.Length),
            var v => v,
        };
    }

    /// <summary>A whole value, uncapped (the data editor's "load full value"), PostgreSQL's as text like the grid's.</summary>
    public static async Task<object?> ReadValueAsync(DbConnection connection, SqlStatement statement, CancellationToken ct)
    {
        var cmd = SqlEngines.Command(connection, statement.Sql, [.. statement.Parameters]);
        await using var cmdScope = cmd.ConfigureAwait(false);
        if (cmd is Npgsql.NpgsqlCommand npgsql) npgsql.AllResultTypesAreUnknown = true;
        var value = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is DBNull ? null : value;
    }

    static string SafeTypeName(DbDataReader reader, int i)
    {
        try { return reader.GetDataTypeName(i); }
        catch (Exception ex) when (ex is InvalidCastException or NotSupportedException or IndexOutOfRangeException) { return ""; }
    }

    string Summary(int affected)
    {
        var ms = _clock.Elapsed.TotalMilliseconds;
        var verb = FirstWord(statements[_next - 1]);
        var what = _statementRows > 0 || affected < 0
            ? $"{_statementRows.ToString("N0", CultureInfo.CurrentCulture)} row{(_statementRows == 1 ? "" : "s")}"
            : $"{affected.ToString("N0", CultureInfo.CurrentCulture)} row{(affected == 1 ? "" : "s")} affected";
        return $"{verb}: {what} in {ExplainPlan.Ms(ms)}";
    }

    static string FirstWord(string sql)
    {
        foreach (var t in SqlText.Tokens(sql))
            if (t.Kind == SqlTokenKind.Word) return t.Text(sql).ToUpperInvariant();
        return "Statement";
    }

    static string ErrorText(Exception ex) => ex switch
    {
        Npgsql.PostgresException pg => $"{pg.Severity} {pg.SqlState}: {pg.MessageText}{(pg.Detail is { } d ? "\n" + d : "")}{(pg.Hint is { } h ? "\nHint: " + h : "")}",
        _ => ex.Message,
    };

    async Task CloseReaderAsync()
    {
        if (_reader is { } reader)
        {
            var unread = _peeked is not null;
            (_reader, _current, _peeked) = (null, null, null);
            // Closing a reader with rows left would read them all first (PostgreSQL streams the rest): cancel the command instead.
            if (unread) try { _command?.Cancel(); } catch (Exception ex) when (ex is DbException or InvalidOperationException) { }
            try { await reader.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is DbException or InvalidOperationException or OperationCanceledException) { }
        }
        if (_command is { } command)
        {
            _command = null;
            await command.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await CloseReaderAsync().ConfigureAwait(false);
}

/// <summary>How one result column's value is read again whole: the table, its key's place in the result, the column; or why it can't be.</summary>
public sealed record SqlKeyedColumn(DbObject? Table, IReadOnlyList<(int Result, DbColumn Column)> Key, DbColumn? Column, string? Reason)
{
    public static SqlKeyedColumn Not(string reason) => new(null, [], null, reason);
}

/// <summary>
/// "Load full value" for a query result: a value cut at <see cref="SqlTypes.CellCap"/> is read again by its row's key, when the result
/// column comes straight from a table (the driver's metadata says which) and the result also holds that table's primary key (SQLite:
/// or its rowid). The value read must start with what the result showed, so a changed row, or a key from another row of the same
/// table (a self-join), loads nothing rather than a wrong value.
/// </summary>
public static class SqlFullValues
{
    public const string ComputedReason = "This column is computed by the query, not read from a table column, so it can't be read again on its own: run a statement that selects just this value.";

    /// <summary>For each result column, how to read a value again (one metadata query per table involved).</summary>
    public static async Task<SqlKeyedColumn[]> ResolveAsync(ISqlEngine engine, DbConnection connection, IReadOnlyList<SqlColumnInfo> columns, CancellationToken ct)
    {
        var sources = await engine.NameSourcesAsync(connection, [.. columns.Select(c => c.Source)], ct).ConfigureAwait(false);
        var names = engine.Kind == DbEngine.Sqlite ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        Dictionary<(string?, string), IReadOnlyList<DbColumn>> tables = [];
        var result = new SqlKeyedColumn[columns.Count];
        for (var i = 0; i < result.Length; i++)
        {
            if (sources[i] is not { Table: { } table, Column: { } column } source) { result[i] = SqlKeyedColumn.Not(ComputedReason); continue; }
            var obj = new DbObject(DbObjectKind.Table, table, source.Schema);
            if (!tables.TryGetValue((source.Schema, table), out var tableColumns))
                tables[(source.Schema, table)] = tableColumns = await engine.ColumnsAsync(connection, obj, ct).ConfigureAwait(false);
            var target = tableColumns.FirstOrDefault(c => names.Equals(c.Name, column));
            if (target is null) { result[i] = SqlKeyedColumn.Not($"The column {table}.{column} isn't there any more."); continue; }
            var pk = tableColumns.Where(c => c.PrimaryKey).ToList();
            var rowid = engine.Kind == DbEngine.Sqlite ? At("rowid") : -1;
            if (pk.Count > 0 && pk.All(k => At(k.Name) >= 0)) result[i] = new(obj, [.. pk.Select(k => (At(k.Name), k))], target with { PrimaryKey = false }, null);
            else if (rowid >= 0) result[i] = new(obj, [(rowid, new DbColumn("rowid", "integer", false, null, true))], target with { PrimaryKey = false }, null);
            else if (pk.Count > 0) result[i] = SqlKeyedColumn.Not($"The result doesn't include {table}'s key ({string.Join(", ", pk.Select(k => k.Name))}): add it to the SELECT to load full values.");
            else if (engine.Kind == DbEngine.Sqlite) result[i] = SqlKeyedColumn.Not($"{table} has no primary key and the result doesn't include its rowid: add rowid to the SELECT to load full values.");
            else result[i] = SqlKeyedColumn.Not($"{table} has no primary key, so its row can't be found again: run a statement that selects just this value.");

            // Where a column of the same table sits in the result, or -1.
            int At(string name)
            {
                for (var j = 0; j < sources.Count; j++)
                    if (sources[j] is { Table: { } t, Column: { } c } s && s.Schema == source.Schema && names.Equals(t, table) && names.Equals(c, name)) return j;
                return -1;
            }
        }
        return result;
    }

    /// <summary>
    /// The whole value of <paramref name="keyed"/>'s column in <paramref name="row"/>; <paramref name="shown"/> is the value the result
    /// holds (the read must start with it). Throws <see cref="InvalidOperationException"/> with the reason when it can't.
    /// </summary>
    public static async Task<object?> ReadAsync(ISqlEngine engine, DbConnection connection, SqlKeyedColumn keyed, object?[] row, object? shown, CancellationToken ct)
    {
        if (keyed is not { Table: { } table, Column: { } column }) throw new InvalidOperationException(keyed.Reason ?? SqlFullValues.ComputedReason);
        object?[] key = [.. keyed.Key.Select(k => row[k.Result])];
        if (key.Any(v => v is null or SqlTruncated)) throw new InvalidOperationException("This row's key is NULL or too large, so the row can't be found again.");
        // The data editor's keyed read: the key columns, then the column (PostgreSQL text keys cast back to their types).
        var statement = SqlEdits.ValueSql(engine, table, [.. keyed.Key.Select(k => k.Column), column], key.Length, [.. key, null]);
        var full = await SqlRun.ReadValueAsync(connection, statement, ct).ConfigureAwait(false);
        return Matches(full, shown) ? full
            : throw new InvalidOperationException("The value read again doesn't match the one in the result (the row changed or was deleted since the query ran, or the key belongs to another row, as in a self-join), so nothing was loaded.");
    }

    static bool Matches(object? full, object? shown) => shown switch
    {
        null => full is null,
        SqlTruncated { Preview: string s } => full is string f && f.StartsWith(s, StringComparison.Ordinal),
        SqlTruncated { Preview: byte[] b } => full is byte[] f && f.AsSpan().StartsWith(b),
        _ => SqlTypes.Text(full) == SqlTypes.Text(shown),
    };
}

/// <summary>Cell values: how the grid shows them, and copy / export as TSV, CSV and JSON.</summary>
public static class SqlValues
{
    /// <summary>Grid text for a non-null value: one line, at most <paramref name="max"/> characters.</summary>
    public static string Display(object? value, int max = 300)
    {
        var s = Text(value);
        var newline = s.AsSpan().IndexOfAny('\r', '\n');
        if (newline >= 0 && newline < max) return s[..newline] + " …";
        return s.Length > max ? s[..max] + "…" : s;
    }

    /// <summary>The full text of a value (cell viewer, copy, CSV). Null is "".</summary>
    public static string Text(object? value) => value switch
    {
        null => "",
        string s => s,
        bool b => b ? "true" : "false",
        byte[] bytes => "\\x" + Convert.ToHexString(bytes).ToLowerInvariant(),
        DateTime d => d.TimeOfDay == TimeSpan.Zero && d.Kind != DateTimeKind.Utc ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : d.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture) + (d.Kind == DateTimeKind.Utc ? "Z" : ""),
        DateTimeOffset o => o.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TimeOnly t => t.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        BitArray bits => string.Concat(bits.Cast<bool>().Select(b => b ? '1' : '0')),
        IDictionary dict => string.Join(", ", dict.Keys.Cast<object>().Select(k => $"{Text(k)}=>{Text(dict[k])}")),
        Array array => "{" + string.Join(",", array.Cast<object?>().Select(v => v is null ? "NULL" : Text(v))) + "}",
        _ => value.ToString() ?? "",
    };

    /// <summary>
    /// A result's view: the indexes of the rows where any cell's text contains <paramref name="filter"/> (case-insensitive; empty: all),
    /// in a stable type-aware order by column <paramref name="sort"/> (-1: as read).
    /// </summary>
    public static int[] View(IReadOnlyList<object?[]> rows, IReadOnlyList<SqlKind> kinds, string filter, int sort, bool descending)
    {
        int[] idx;
        if (filter.Length == 0) idx = [.. Enumerable.Range(0, rows.Count)];
        else
        {
            List<int> kept = [];
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                for (var c = 0; c < row.Length; c++)
                    if (row[c] is { } v && SqlTypes.Text(v, kinds[c]).Contains(filter, StringComparison.OrdinalIgnoreCase)) { kept.Add(i); break; }
            }
            idx = [.. kept];
        }
        if (sort < 0 || idx.Length < 2) return idx;

        // Each row's sort key is worked out once (a number parsed, a value's text), not on every comparison; ties keep the read order.
        var kind = kinds[sort];
        var keys = new SortKey[rows.Count];
        foreach (var i in idx) keys[i] = SortKey.Of(rows[i][sort], kind);
        var sign = descending ? -1 : 1;
        Array.Sort(idx, (a, b) =>
        {
            var c = SortKey.Compare(keys[a], keys[b], kind) * sign;
            return c != 0 ? c : a.CompareTo(b);
        });
        return idx;
    }

    /// <summary>A value as <see cref="SqlTypes.Compare"/> orders it: its number (numbers, money, booleans) or its text.</summary>
    readonly record struct SortKey(object? Value, double? Number, string? Text)
    {
        public static SortKey Of(object? value, SqlKind kind)
        {
            if (value is null) return default;
            double? number = kind switch
            {
                SqlKind.Number or SqlKind.Money => SqlTypes.Number(value),
                SqlKind.Bool => SqlTypes.Bool(value) is { } b ? b ? 1 : 0 : null,
                _ => null,
            };
            return new(value, number, number is null && kind != SqlKind.Binary ? SqlTypes.Text(value, kind) : null);
        }

        public static int Compare(in SortKey a, in SortKey b, SqlKind kind)
        {
            if (a.Value is null || b.Value is null) return a.Value is null ? b.Value is null ? 0 : -1 : 1;
            if (a.Number is { } x && b.Number is { } y) return x.CompareTo(y);
            if (kind == SqlKind.Binary) return SqlTypes.Compare(a.Value, b.Value, kind);
            return string.Compare(a.Text ?? SqlTypes.Text(a.Value, kind), b.Text ?? SqlTypes.Text(b.Value, kind), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Is the value numeric (right-aligned in the grid)?</summary>
    public static bool IsNumber(object? value) => value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal;

    /// <summary>Tab-separated, one line per row, header first; tabs and newlines inside a value become spaces. NULL is empty.</summary>
    public static string ToTsv(IReadOnlyList<string> headers, IEnumerable<object?[]> rows, IReadOnlyList<int>? columns = null, bool header = true, IReadOnlyList<SqlKind>? kinds = null)
    {
        using var w = new StringWriter(CultureInfo.InvariantCulture);
        WriteTsv(w, headers, rows, columns, header, kinds);
        return w.ToString();
    }

    public static void WriteTsv(TextWriter w, IReadOnlyList<string> headers, IEnumerable<object?[]> rows, IReadOnlyList<int>? columns = null, bool header = true, IReadOnlyList<SqlKind>? kinds = null)
    {
        var cols = columns ?? [.. Enumerable.Range(0, headers.Count)];
        if (header)
        {
            for (var i = 0; i < cols.Count; i++) Field(w, i, headers[cols[i]]);
            w.Write('\n');
        }
        foreach (var row in rows)
        {
            for (var i = 0; i < cols.Count; i++)
            {
                var v = row[cols[i]];
                Field(w, i, kinds is null ? SqlTypes.Text(v) : SqlTypes.Text(v, SqlTypes.KindOf(v, kinds[cols[i]])));
            }
            w.Write('\n');
        }

        static void Field(TextWriter w, int i, string s)
        {
            if (i > 0) w.Write('\t');
            if (s.AsSpan().IndexOfAny('\t', '\n', '\r') < 0) w.Write(s);
            else foreach (var ch in s) w.Write(ch is '\t' or '\r' or '\n' ? ' ' : ch);
        }
    }

    /// <summary><paramref name="v"/> as a literal of a statement: numbers and booleans bare (PostgreSQL sends them as text), the rest quoted.
    /// A value cut when it was read has no literal: NULL, with a comment saying so.</summary>
    public static string Literal(object? v, SqlKind kind, bool postgres)
    {
        if (v is null) return "NULL";
        if (v is SqlTruncated) return "NULL /* too large: load the full value first */";
        var text = SqlTypes.Text(v, kind);
        return v switch
        {
            byte[] when kind != SqlKind.Uuid => postgres ? $"'{text}'" : $"X'{text[2..]}'",
            string when kind == SqlKind.Bool && text is "t" or "f" => text == "t" ? "TRUE" : "FALSE",
            string when kind == SqlKind.Number && decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _) => text,
            bool b => b ? "TRUE" : "FALSE",
            _ when IsNumber(v) && v is not (double.NaN or double.PositiveInfinity or double.NegativeInfinity) => text,
            _ => SqlPrompts.Quote(text, postgres),
        };
    }

    /// <summary>One INSERT for the rows. <paramref name="table"/> is written as given (quoted by the engine).</summary>
    public static string ToInsert(ISqlEngine engine, string table, IReadOnlyList<string> headers, IReadOnlyList<SqlKind> kinds, IEnumerable<object?[]> rows, IReadOnlyList<int> columns)
    {
        var pg = engine is PostgresEngine;
        var sb = new StringBuilder("INSERT INTO ").Append(table).Append(" (").AppendJoin(", ", columns.Select(c => engine.Quote(headers[c]))).Append(") VALUES");
        var first = true;
        foreach (var row in rows)
        {
            sb.Append(first ? "\n    (" : ",\n    (").AppendJoin(", ", columns.Select(c => Literal(row[c], SqlTypes.KindOf(row[c], kinds[c]), pg))).Append(')');
            first = false;
        }
        return sb.Append(';').ToString();
    }

    /// <summary>The distinct values as a list for IN: <c>(1, 2, 3)</c>. NULLs are left out: IN never matches them.</summary>
    public static string ToInList(ISqlEngine engine, IReadOnlyList<SqlKind> kinds, IEnumerable<object?[]> rows, IReadOnlyList<int> columns)
    {
        var values = rows.SelectMany(r => columns.Select(c => (Value: r[c], Kind: kinds[c]))).Where(v => v.Value is not (null or SqlTruncated))
            .Select(v => Literal(v.Value, SqlTypes.KindOf(v.Value, v.Kind), engine is PostgresEngine)).Distinct(StringComparer.Ordinal).ToList();
        return values.Count == 0 ? "(NULL)" : $"({string.Join(", ", values)})";
    }

    /// <summary>RFC 4180 CSV (CRLF rows, quoted when needed), header first. NULL is an empty field, binary is base64.</summary>
    public static string ToCsv(IReadOnlyList<string> headers, IReadOnlyList<SqlKind> kinds, IEnumerable<object?[]> rows, IReadOnlyList<int>? columns = null)
    {
        using var w = new StringWriter(CultureInfo.InvariantCulture);
        WriteCsv(w, headers, kinds, rows, columns);
        return w.ToString();
    }

    public static void WriteCsv(TextWriter w, IReadOnlyList<string> headers, IReadOnlyList<SqlKind> kinds, IEnumerable<object?[]> rows, IReadOnlyList<int>? columns = null)
    {
        var cols = columns ?? [.. Enumerable.Range(0, headers.Count)];
        for (var i = 0; i < cols.Count; i++) Field(w, i, headers[cols[i]]);
        w.Write("\r\n");
        foreach (var row in rows)
        {
            for (var i = 0; i < cols.Count; i++)
            {
                var v = row[cols[i]];
                Field(w, i, SqlTypes.CsvText(v, SqlTypes.KindOf(v, kinds[cols[i]])));
            }
            w.Write("\r\n");
        }

        static void Field(TextWriter w, int i, string s)
        {
            if (i > 0) w.Write(',');
            if (s.AsSpan().IndexOfAny(",\"\r\n") < 0) { w.Write(s); return; }
            w.Write('"');
            foreach (var part in s.AsSpan().Split('"'))
            {
                if (part.Start.Value > 0) w.Write("\"\"");
                w.Write(s.AsSpan()[part]);
            }
            w.Write('"');
        }
    }

    /// <summary>A JSON array of objects (column → value): JSON columns nested, numbers exact, booleans typed, binary base64, arrays as arrays.</summary>
    public static string ToJson(IReadOnlyList<string> headers, IReadOnlyList<SqlKind> kinds, IEnumerable<object?[]> rows, IReadOnlyList<int>? columns = null, bool indented = true)
    {
        using var stream = new MemoryStream();
        WriteJson(stream, headers, kinds, rows, columns, indented);
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    /// <summary>As <see cref="ToJson"/>, into <paramref name="stream"/> as it goes (a file export holds no whole document in memory).</summary>
    public static void WriteJson(Stream stream, IReadOnlyList<string> headers, IReadOnlyList<SqlKind> kinds, IEnumerable<object?[]> rows, IReadOnlyList<int>? columns = null, bool indented = true)
    {
        var cols = columns ?? [.. Enumerable.Range(0, headers.Count)];
        var names = cols.Select(c => JsonEncodedText.Encode(headers[c])).ToArray(); // escaped once, not per row
        using var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = indented, NewLine = "\n" });
        w.WriteStartArray();
        foreach (var row in rows)
        {
            w.WriteStartObject();
            for (var i = 0; i < cols.Count; i++)
            {
                var v = row[cols[i]];
                w.WritePropertyName(names[i]);
                SqlTypes.WriteJson(w, v, SqlTypes.KindOf(v, kinds[cols[i]]));
            }
            w.WriteEndObject();
            if (w.BytesPending > 1 << 16) w.Flush();
        }
        w.WriteEndArray();
    }

    public static void WriteValue(Utf8JsonWriter w, object? v)
    {
        switch (v)
        {
            case null: w.WriteNullValue(); break;
            case bool b: w.WriteBooleanValue(b); break;
            case int or long or short or byte or sbyte or ushort or uint: w.WriteNumberValue(Convert.ToInt64(v, CultureInfo.InvariantCulture)); break;
            case ulong u: w.WriteNumberValue(u); break;
            case decimal d: w.WriteNumberValue(d); break;
            case double d when double.IsFinite(d): w.WriteNumberValue(d); break;
            case float f when float.IsFinite(f): w.WriteNumberValue(f); break;
            case byte[] bytes: w.WriteBase64StringValue(bytes); break;
            case DateTime d: w.WriteStringValue(d); break;
            case DateTimeOffset o: w.WriteStringValue(o); break;
            case Guid g: w.WriteStringValue(g); break;
            case Array array when v is not byte[]:
                w.WriteStartArray();
                foreach (var item in array) WriteValue(w, item);
                w.WriteEndArray();
                break;
            default: w.WriteStringValue(Text(v)); break;
        }
    }
}
