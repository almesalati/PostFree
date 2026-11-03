using System.Collections;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PostFree.Core.Sql;

public sealed record SqlColumnInfo(string Name, string Type);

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
/// <param name="Position">Offset of an error in the statement's text (PostgreSQL reports it), else null.</param>
public sealed record SqlMessage(SqlMessageKind Kind, string Text, int? Statement = null, int? Position = null) : SqlRunEvent;

/// <summary>
/// A run of one or more statements on an open connection, as a resumable cursor: <see cref="ContinueAsync"/> executes statements
/// in order and reads their result sets until <c>maxRows</c> rows were read, then pauses with the reader open, so "Fetch more"
/// is another call. Each statement gets its own command (its own timing, row count and error); an error stops the run.
/// Not thread-safe: one call at a time.
/// </summary>
public sealed class SqlRun(DbConnection connection, ISqlEngine engine, IReadOnlyList<string> statements) : IAsyncDisposable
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
                    _command.CommandTimeout = 0; // cancelled by the user, not a clock
                    // PostgreSQL values come back as the server's text, as psql shows them: any type reads (enums, ranges, PostGIS,
                    // a type created a moment ago), and the data editor casts them back by column type.
                    if (_command is Npgsql.NpgsqlCommand npgsql) npgsql.AllResultTypesAreUnknown = true;
                    _clock.Restart();
                    _statementRows = 0;
                    _reader = await _command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    StartResult(report);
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
                        _peeked = ReadValues(_reader);
                        _current.HasMore = true;
                        report(new SqlRowsRead(_current, rows, HasMore: true));
                        return;
                    }
                    _current.HasMore = false;
                    report(new SqlRowsRead(_current, rows, HasMore: false));
                }
                if (await _reader.NextResultAsync(ct).ConfigureAwait(false))
                {
                    StartResult(report);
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
                : new SqlMessage(SqlMessageKind.Error, ErrorText(ex), at, (ex as Npgsql.PostgresException)?.Position is > 0 and var p ? p - 1 : null));
        }
    }

    /// <summary>The row read ahead when the last call paused.</summary>
    object?[]? _peeked;

    void StartResult(Action<SqlRunEvent> report)
    {
        _current = null;
        if (_reader is not { FieldCount: > 0 } reader) return;
        var columns = new SqlColumnInfo[reader.FieldCount];
        for (var i = 0; i < columns.Length; i++) columns[i] = new(reader.GetName(i), SafeTypeName(reader, i));
        _current = new SqlResultSet(_next - 1, columns);
        report(new SqlResultStarted(_current));
    }

    static object?[] ReadValues(DbDataReader reader)
    {
        var row = new object?[reader.FieldCount];
        for (var i = 0; i < row.Length; i++)
        {
            if (reader.IsDBNull(i)) continue;
            try { row[i] = reader.GetValue(i); }
            catch (Exception ex) when (ex is InvalidCastException or OverflowException or NotSupportedException or ArgumentException)
            {
                row[i] = $"<{SafeTypeName(reader, i)}: {ex.Message}>";
            }
        }
        return row;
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

    /// <summary>Is the value numeric (right-aligned in the grid)?</summary>
    public static bool IsNumber(object? value) => value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal;

    /// <summary>Tab-separated, one line per row, header first; tabs and newlines inside a value become spaces. NULL is empty.</summary>
    public static string ToTsv(IReadOnlyList<string> headers, IEnumerable<object?[]> rows, IReadOnlyList<int>? columns = null)
    {
        var sb = new StringBuilder();
        var cols = columns ?? [.. Enumerable.Range(0, headers.Count)];
        sb.AppendJoin('\t', cols.Select(c => Flat(headers[c]))).Append('\n');
        foreach (var row in rows) sb.AppendJoin('\t', cols.Select(c => Flat(Text(row[c])))).Append('\n');
        return sb.ToString();

        static string Flat(string s) => s.AsSpan().IndexOfAny('\t', '\n', '\r') < 0 ? s : s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
    }

    /// <summary>RFC 4180 CSV (CRLF rows, quoted when needed), header first. NULL is an empty field.</summary>
    public static string ToCsv(IReadOnlyList<string> headers, IEnumerable<object?[]> rows, IReadOnlyList<int>? columns = null)
    {
        var sb = new StringBuilder();
        var cols = columns ?? [.. Enumerable.Range(0, headers.Count)];
        sb.AppendJoin(',', cols.Select(c => Field(headers[c]))).Append("\r\n");
        foreach (var row in rows) sb.AppendJoin(',', cols.Select(c => Field(Text(row[c])))).Append("\r\n");
        return sb.ToString();

        static string Field(string s) => s.AsSpan().IndexOfAny(",\"\r\n") < 0 ? s : "\"" + s.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>A JSON array of objects (column → value); numbers and booleans stay typed, binary is base64, times ISO 8601.</summary>
    /// <param name="types">Column type names: PostgreSQL's text values of numeric and boolean columns are written as numbers and booleans.</param>
    public static string ToJson(IReadOnlyList<string> headers, IEnumerable<object?[]> rows, IReadOnlyList<int>? columns = null, bool indented = true,
        IReadOnlyList<string>? types = null)
    {
        var cols = columns ?? [.. Enumerable.Range(0, headers.Count)];
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = indented, NewLine = "\n" }))
        {
            w.WriteStartArray();
            foreach (var row in rows)
            {
                w.WriteStartObject();
                foreach (var c in cols)
                {
                    w.WritePropertyName(headers[c]);
                    WriteValue(w, Typed(row[c], types?[c]));
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>A text value of a numeric or boolean column as that type (PostgreSQL text results); anything else unchanged.</summary>
    public static object? Typed(object? value, string? type)
    {
        if (value is not string s || type is null) return value;
        if (IsNumericType(type) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        if (type is "bool" or "boolean") return s is "t" or "true" ? true : s is "f" or "false" ? false : value;
        return value;
    }

    /// <summary>Numeric column types (right-aligned in the grid): PostgreSQL's and SQLite's names.</summary>
    public static bool IsNumericType(string type) =>
        type.StartsWith("int", StringComparison.OrdinalIgnoreCase) || type.StartsWith("float", StringComparison.OrdinalIgnoreCase)
        || type.StartsWith("numeric", StringComparison.OrdinalIgnoreCase) || type.StartsWith("decimal", StringComparison.OrdinalIgnoreCase)
        || type is "smallint" or "bigint" or "real" or "double precision" or "money" or "oid" or "REAL" or "INTEGER" or "BIGINT";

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
