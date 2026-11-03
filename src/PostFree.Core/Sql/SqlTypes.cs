using System.Globalization;
using System.Text;
using System.Text.Json;
using PostFree.Core.Tools;

namespace PostFree.Core.Sql;

/// <summary>How a value is shown, sorted, copied and exported: from its column's type name, refined per value.</summary>
public enum SqlKind { Text, Number, Bool, Json, Xml, Binary, Array, Uuid, Network, Interval, Timestamp, TimestampTz, Date, Time, Money, Range, Composite, Hstore, Geometric }

/// <summary>
/// A value cut at <see cref="SqlTypes.CellCap"/> when read for the grid: <see cref="Preview"/> is its start (text, or bytes for a SQLite
/// blob), <see cref="Length"/> its full length when the driver knows it (-1 otherwise). The data editor, and a query result whose column
/// comes from a table with its key in the result, fetch the whole value on demand (<see cref="SqlFullValues"/>).
/// </summary>
public sealed record SqlTruncated(object Preview, long Length);

/// <summary>
/// The type layer of the results grid and the data editor (UI-free). PostgreSQL values arrive as the server's text (see
/// <see cref="SqlRun"/>): <c>t</c>/<c>f</c> booleans, <c>\x…</c> bytea, <c>{…}</c> arrays, exact numerics, timestamps with their zone.
/// SQLite values arrive typed (long, double, string, byte[]). Everything here is pure and cheap enough to run per painted cell.
/// </summary>
public static class SqlTypes
{
    /// <summary>Characters (bytes for a SQLite blob) of one value kept for the grid; the rest is fetched on demand, by the row's key.</summary>
    public const int CellCap = 256 * 1024;

    // ---- Kinds ----

    /// <summary>The kind of a column from its type name, PostgreSQL's ("timestamp with time zone", "integer[]", "jsonb") or SQLite's declared one.</summary>
    public static SqlKind KindOf(string? type)
    {
        if (string.IsNullOrEmpty(type)) return SqlKind.Text;
        var t = type.ToLowerInvariant();
        var paren = t.IndexOf('(');
        if (paren > 0 && !t.EndsWith("[]", StringComparison.Ordinal)) t = t[..paren].TrimEnd(); // numeric(10,2), character varying(20)
        if (t.EndsWith("[]", StringComparison.Ordinal) || t.StartsWith('_')) return SqlKind.Array;
        return t switch
        {
            "json" or "jsonb" => SqlKind.Json,
            "xml" => SqlKind.Xml,
            "bytea" or "blob" => SqlKind.Binary,
            "uuid" or "guid" or "uniqueidentifier" => SqlKind.Uuid,
            "inet" or "cidr" or "macaddr" or "macaddr8" => SqlKind.Network,
            "interval" => SqlKind.Interval,
            "timestamp with time zone" or "timestamptz" => SqlKind.TimestampTz,
            "date" => SqlKind.Date,
            "money" => SqlKind.Money,
            "hstore" => SqlKind.Hstore,
            "record" => SqlKind.Composite,
            "point" or "line" or "lseg" or "box" or "path" or "polygon" or "circle" => SqlKind.Geometric,
            "boolean" or "bool" => SqlKind.Bool,
            "smallint" or "integer" or "bigint" or "int" or "int2" or "int4" or "int8" or "real" or "double precision" or "float4" or "float8"
                or "numeric" or "decimal" or "oid" or "smallserial" or "serial" or "bigserial" or "tinyint" or "mediumint" or "double" or "float" => SqlKind.Number,
            _ when t.StartsWith("timestamp", StringComparison.Ordinal) || t == "datetime" => SqlKind.Timestamp,
            _ when t.StartsWith("time", StringComparison.Ordinal) => SqlKind.Time,
            _ when t.EndsWith("range", StringComparison.Ordinal) || t.EndsWith("multirange", StringComparison.Ordinal) => SqlKind.Range,
            _ when t.Contains("int", StringComparison.Ordinal) && !t.Contains("point", StringComparison.Ordinal) => SqlKind.Number, // SQLite affinity: "UNSIGNED BIG INT"
            _ => SqlKind.Text,
        };
    }

    /// <summary>A value's kind: SQLite stores any type in any column, and JSON often lives in TEXT; otherwise the column's.</summary>
    public static SqlKind KindOf(object? value, SqlKind column) => value switch
    {
        byte[] { Length: 16 } when column == SqlKind.Uuid => SqlKind.Uuid,
        byte[] => SqlKind.Binary,
        SqlTruncated { Preview: byte[] } => SqlKind.Binary,
        long or int or short or double or float or decimal when column is not (SqlKind.Bool or SqlKind.Money) => SqlKind.Number,
        string s when column == SqlKind.Text && LooksLikeJson(s) => SqlKind.Json,
        _ => column,
    };

    /// <summary>
    /// A column's kind from its type and name: one named <c>id</c>, <c>…_id</c> or <c>…Id</c> with no type of its own (or just BLOB)
    /// holds GUIDs, so its 16-byte values show as GUIDs (other values keep their own kind). <paramref name="type"/> may carry a " · " note.
    /// </summary>
    public static SqlKind KindOf(string? type, string name)
    {
        var kind = KindOf(type);
        if (kind is not (SqlKind.Text or SqlKind.Binary) || !IsIdName(name)) return kind;
        var t = (type ?? "").Split(" · ")[0].Trim();
        return t.Length == 0 || t.Equals("blob", StringComparison.OrdinalIgnoreCase) ? SqlKind.Uuid : kind;
    }

    static bool IsIdName(string name) => name.Equals("id", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("_id", StringComparison.OrdinalIgnoreCase) || name.Length > 2 && name.EndsWith("Id", StringComparison.Ordinal);

    public static bool IsRightAligned(SqlKind kind) => kind is SqlKind.Number or SqlKind.Money;

    /// <summary>Cheap check for the grid: starts with { or [ and ends with } or ] (the viewer parses it for real).</summary>
    public static bool LooksLikeJson(string s)
    {
        var span = s.AsSpan().Trim();
        return span.Length >= 2 && (span[0] == '{' && span[^1] == '}' || span[0] == '[' && span[^1] == ']');
    }

    // ---- Display ----

    /// <summary>One line for a grid cell, at most about <paramref name="max"/> characters. NULL is the caller's (it is styled apart).</summary>
    public static string Display(object? value, SqlKind kind, int max = 200)
    {
        if (value is null) return "NULL";
        var truncated = value is SqlTruncated;
        switch (kind)
        {
            case SqlKind.Binary:
                return Bytes(value) is { } bytes ? Describe(bytes, value is SqlTruncated t ? t.Length : bytes.Length) : Line(Text(value), max);
            case SqlKind.Json:
                return Compact(Text(value), max) + (truncated ? " …" : "");
            case SqlKind.Bool:
                return Bool(value) is { } b ? (b ? "✓ true" : "✗ false") : Text(value);
            case SqlKind.Array when value is string literal && ParseArray(literal) is { } items:
                return Line("[" + string.Join(", ", items.Select(i => i ?? "NULL")) + "]", max);
            case SqlKind.Number when value is double or float:
                return Text(value);
            default:
                var s = Line(Text(value, kind), max);
                return truncated && !s.EndsWith('…') ? s + " …" : s;
        }
    }

    /// <summary>A small label beside the cell text: JSON, XML, the array's length; null for none.</summary>
    public static string? Badge(object? value, SqlKind kind) => value is null ? null : kind switch
    {
        SqlKind.Json => "JSON",
        SqlKind.Xml => "XML",
        SqlKind.Array when value is string s && ParseArray(s) is { } items => items.Count.ToString(CultureInfo.InvariantCulture),
        _ => null,
    };

    /// <summary>The full text of a value (copy, CSV, the viewer); binary as \x hex. Null is "".</summary>
    public static string Text(object? value) => value switch
    {
        SqlTruncated { Preview: string s } => s,
        SqlTruncated { Preview: byte[] b } => "\\x" + Convert.ToHexString(b).ToLowerInvariant(),
        _ => SqlValues.Text(value),
    };

    /// <summary>The full text of a value of <paramref name="kind"/>: a 16-byte value of a GUID column as its GUID, else <see cref="Text(object?)"/>.</summary>
    // NOTE: a BLOB GUID is read in .NET's byte layout (new Guid(bytes): the first three groups little-endian), as Microsoft.Data.Sqlite
    // reads one; a BLOB written in RFC 4122 (big-endian) order by another tool shows with those groups' bytes swapped. A per-connection
    // byte-order setting is the upgrade.
    public static string Text(object? value, SqlKind kind) =>
        kind == SqlKind.Uuid && value is byte[] { Length: 16 } bytes ? new Guid(bytes).ToString() : Text(value);

    /// <summary>The first line, at most <paramref name="max"/> characters, "…" when cut.</summary>
    static string Line(string s, int max)
    {
        var newline = s.AsSpan().IndexOfAny('\r', '\n');
        var end = Math.Min(newline < 0 ? s.Length : newline, max);
        return end == s.Length ? s : s[..end] + (newline >= 0 && newline <= max ? " ⏎…" : "…");
    }

    /// <summary>JSON on one line: whitespace outside strings dropped, looking at no more than needed for <paramref name="max"/> characters.</summary>
    public static string Compact(string json, int max)
    {
        var sb = new StringBuilder(Math.Min(json.Length, max + 1));
        var inString = false;
        for (var i = 0; i < json.Length && sb.Length < max; i++)
        {
            var c = json[i];
            if (inString)
            {
                if (c is '\n' or '\r') { sb.Append(' '); continue; }
                sb.Append(c);
                if (c == '\\' && i + 1 < json.Length) sb.Append(json[++i]);
                else if (c == '"') inString = false;
                continue;
            }
            if (char.IsWhiteSpace(c)) continue;
            if (c == '"') inString = true;
            sb.Append(c);
            if (c is ',' or ':') sb.Append(' ');
        }
        return sb.Length >= max ? sb.ToString(0, max) + "…" : sb.ToString().TrimEnd();
    }

    /// <summary>Indented JSON, or null when the text isn't valid JSON (the editor refuses to save it).</summary>
    public static string? PrettyJson(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return JsonSerializer.Serialize(doc.RootElement, Indented).ReplaceLineEndings("\n");
        }
        catch (JsonException) { return null; }
    }

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static bool? Bool(object? value) => value switch
    {
        bool b => b,
        long l => l != 0,
        "t" or "true" or "TRUE" => true,
        "f" or "false" or "FALSE" => false,
        _ => null,
    };

    // ---- Binary ----

    /// <summary>The bytes of a binary value: a byte[] (SQLite), PostgreSQL's <c>\x…</c> hex text, or the start of a truncated one.</summary>
    public static byte[]? Bytes(object? value) => value switch
    {
        byte[] b => b,
        SqlTruncated { Preview: byte[] b } => b,
        SqlTruncated { Preview: string s } => FromHex(s, partial: true),
        string s => FromHex(s, partial: false),
        _ => null,
    };

    static byte[]? FromHex(string s, bool partial)
    {
        if (!s.StartsWith("\\x", StringComparison.Ordinal)) return null;
        var hex = s.AsSpan(2);
        if (partial && hex.Length % 2 == 1) hex = hex[..^1];
        try { return Convert.FromHexString(hex); }
        catch (FormatException) { return null; }
    }

    /// <summary>"PNG image · 12.4 KB", "Binary · 3 bytes": the detected type and the size (<paramref name="length"/> &lt; 0: more than what was read).</summary>
    public static string Describe(ReadOnlySpan<byte> bytes, long length)
    {
        var kind = FileMagic.Identify(bytes);
        var name = kind?.Name ?? (bytes.Length > 0 && IsUtf8Text(bytes) ? "Text" : "Binary");
        return $"{name} · {(length < 0 ? "more than " + Size(bytes.Length) : Size(length))}";
    }

    /// <summary>The MIME type detected from the leading bytes, or null.</summary>
    public static string? Mime(ReadOnlySpan<byte> bytes) => FileMagic.Identify(bytes)?.Mime;

    /// <summary>The file extension for Save to file ("png"), "bin" when unknown.</summary>
    public static string Extension(ReadOnlySpan<byte> bytes) => FileMagic.Identify(bytes)?.Extension.TrimStart('.') is { Length: > 0 } e ? e : "bin";

    public static bool IsImage(ReadOnlySpan<byte> bytes) => Mime(bytes)?.StartsWith("image/", StringComparison.Ordinal) == true;

    /// <summary>Valid UTF-8 without control characters other than whitespace: worth a text preview.</summary>
    public static bool IsUtf8Text(ReadOnlySpan<byte> bytes)
    {
        if (!System.Text.Unicode.Utf8.IsValid(bytes)) return false;
        foreach (var b in bytes)
            if (b < 0x20 && b is not (9 or 10 or 13)) return false;
        return true;
    }

    public static string HexDump(ReadOnlySpan<byte> bytes, int max = 64 * 1024) => BinaryTools.Dump(bytes, 16, max);

    public static string Size(long n) => n switch
    {
        >= 1L << 30 => (n / (double)(1L << 30)).ToString("0.0 'GB'", CultureInfo.CurrentCulture),
        >= 1L << 20 => (n / (double)(1L << 20)).ToString("0.0 'MB'", CultureInfo.CurrentCulture),
        >= 1L << 10 => (n / (double)(1L << 10)).ToString("0.0 'KB'", CultureInfo.CurrentCulture),
        1 => "1 byte",
        _ => n.ToString(CultureInfo.CurrentCulture) + " bytes",
    };

    // ---- Structured text ----

    /// <summary>
    /// The elements of a PostgreSQL array literal (<c>{1,2,NULL,"a b"}</c>), unquoted, NULL as null; nested arrays stay as their literal.
    /// Null when <paramref name="literal"/> isn't one.
    /// </summary>
    public static List<string?>? ParseArray(string literal)
    {
        var s = literal.AsSpan().Trim();
        if (s.Length > 0 && s[0] == '[') // explicit bounds: [1:2]={…}
        {
            var eq = s.IndexOf('=');
            if (eq < 0) return null;
            s = s[(eq + 1)..];
        }
        if (s.Length < 2 || s[0] != '{' || s[^1] != '}') return null;
        List<string?> items = [];
        var body = s[1..^1];
        if (body.IsEmpty) return items;
        var sb = new StringBuilder();
        var i = 0;
        while (i <= body.Length)
        {
            sb.Clear();
            bool quoted = false, nested = false;
            if (i < body.Length && body[i] == '"')
            {
                quoted = true;
                for (i++; i < body.Length && body[i] != '"'; i++)
                    sb.Append(body[i] == '\\' && i + 1 < body.Length ? body[++i] : body[i]);
                i++; // closing quote
            }
            else if (i < body.Length && body[i] == '{')
            {
                nested = true;
                var depth = 0;
                var inQuotes = false;
                for (; i < body.Length; i++)
                {
                    var c = body[i];
                    sb.Append(c);
                    if (c == '"' && (i == 0 || body[i - 1] != '\\')) inQuotes = !inQuotes;
                    else if (!inQuotes && c == '{') depth++;
                    else if (!inQuotes && c == '}' && --depth == 0) { i++; break; }
                }
            }
            else
                for (; i < body.Length && body[i] != ','; i++) sb.Append(body[i]);
            var item = sb.ToString();
            items.Add(!quoted && !nested && item.Trim() == "NULL" ? null : quoted ? item : item.Trim());
            if (i >= body.Length) break;
            i++; // the comma
        }
        return items;
    }

    /// <summary>"key ⇒ value" lines of an hstore's text, for the viewer.</summary>
    public static string HstoreLines(string text) => text.Replace("\", \"", "\"\n\"").Replace("\"=>\"", "\" ⇒ \"");

    /// <summary>A timestamp with zone as PostgreSQL prints it, in this computer's local time (the cell's tooltip); null when it doesn't parse.</summary>
    public static string? LocalTime(string text)
    {
        var s = text.Trim();
        // "+05" / "-03:30": .NET wants the minutes.
        if (s.Length > 3 && s[^3] is '+' or '-' && char.IsDigit(s[^1]) && char.IsDigit(s[^2])) s += ":00";
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
            ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.FFFFFF zzz", CultureInfo.InvariantCulture) + " (local time)" : null;
    }

    // ---- Sorting ----

    /// <summary>Type-aware order for sorting fetched rows: NULLs first, numbers by value, booleans false first, the rest as text.</summary>
    public static int Compare(object? a, object? b, SqlKind kind)
    {
        if (a is null || b is null) return a is null ? b is null ? 0 : -1 : 1;
        if (kind is SqlKind.Number or SqlKind.Money)
        {
            if (Number(a) is { } x && Number(b) is { } y) return x.CompareTo(y);
        }
        else if (kind == SqlKind.Bool && Bool(a) is { } p && Bool(b) is { } q) return p.CompareTo(q);
        else if (kind == SqlKind.Binary && Bytes(a) is { } ba && Bytes(b) is { } bb) return ba.AsSpan().SequenceCompareTo(bb);
        return string.Compare(Text(a, kind), Text(b, kind), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A numeric value (exact when it fits a decimal, else a double); money's currency sign and separators ignored.</summary>
    public static double? Number(object? v) => v switch
    {
        long l => l,
        int i => i,
        double d => d,
        float f => f,
        decimal m => (double)m,
        string s => ParseNumber(s),
        _ => null,
    };

    static double? ParseNumber(string s)
    {
        var span = s.AsSpan();
        if (span.ContainsAny('$', ',')) span = s.Replace("$", "").Replace(",", "");
        return double.TryParse(span.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    // ---- Export ----

    /// <summary>A value for JSON export: JSON nested as JSON, binary as base64, numbers exact, booleans, arrays as arrays.</summary>
    public static void WriteJson(Utf8JsonWriter w, object? value, SqlKind kind)
    {
        if (value is null) { w.WriteNullValue(); return; }
        switch (kind)
        {
            case SqlKind.Json when value is string json:
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    doc.RootElement.WriteTo(w);
                    return;
                }
                catch (JsonException) { break; }
            case SqlKind.Binary when Bytes(value) is { } bytes:
                w.WriteBase64StringValue(bytes);
                return;
            case SqlKind.Uuid:
                w.WriteStringValue(Text(value, kind));
                return;
            case SqlKind.Number when value is string n && IsJsonNumber(n):
                w.WriteRawValue(n, skipInputValidation: true); // exact: no decimal or double rounding
                return;
            case SqlKind.Bool when Bool(value) is { } b:
                w.WriteBooleanValue(b);
                return;
            case SqlKind.Array when value is string literal && ParseArray(literal) is { } items:
                w.WriteStartArray();
                foreach (var item in items)
                {
                    if (item is null) w.WriteNullValue();
                    else if (IsJsonNumber(item)) w.WriteRawValue(item, skipInputValidation: true);
                    else w.WriteStringValue(item);
                }
                w.WriteEndArray();
                return;
        }
        SqlValues.WriteValue(w, value is SqlTruncated ? Text(value) : value);
    }

    /// <summary>A value for CSV: binary as base64, everything else its text.</summary>
    public static string CsvText(object? value, SqlKind kind) =>
        kind == SqlKind.Binary && Bytes(value) is { } bytes ? Convert.ToBase64String(bytes) : Text(value, kind);

    /// <summary>JSON's number grammar (so the text can be written raw): -?(0|[1-9]\d*)(\.\d+)?([eE][+-]?\d+)?</summary>
    public static bool IsJsonNumber(string s)
    {
        var i = 0;
        if (i < s.Length && s[i] == '-') i++;
        if (i >= s.Length) return false;
        if (s[i] == '0') i++;
        else if (char.IsAsciiDigit(s[i])) while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
        else return false;
        if (i < s.Length && s[i] == '.')
        {
            if (++i >= s.Length || !char.IsAsciiDigit(s[i])) return false;
            while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
        }
        if (i < s.Length && s[i] is 'e' or 'E')
        {
            if (++i < s.Length && s[i] is '+' or '-') i++;
            if (i >= s.Length || !char.IsAsciiDigit(s[i])) return false;
            while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
        }
        return i == s.Length;
    }
}
