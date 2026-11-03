using PostFree.Core.Sql;

namespace PostFree.Core.Erd;

/// <summary>The type picker's choices per engine, and type names compared the way the engine reads them back.</summary>
public static partial class ErdTypes
{
    public static readonly string[] Postgres =
    [
        "uuid", "text", "varchar(255)", "char(1)", "integer", "bigint", "smallint", "serial", "bigserial", "numeric(10,2)", "real",
        "double precision", "boolean", "date", "time", "timestamp", "timestamptz", "interval", "jsonb", "json", "bytea", "inet", "cidr",
        "macaddr", "money", "xml", "tsvector", "text[]", "integer[]", "uuid[]", "jsonb[]",
    ];

    /// <summary>SQLite's type affinities (any name is accepted; these are what decide storage), and the 16-byte uuid form.</summary>
    public static readonly string[] Sqlite = ["INTEGER", "TEXT", "REAL", "NUMERIC", "BLOB"];

    public static IReadOnlyList<string> For(DbEngine engine) => engine == DbEngine.Sqlite ? Sqlite : Postgres;

    /// <summary>The default type of a new column.</summary>
    public static string Default(DbEngine engine) => engine == DbEngine.Sqlite ? "TEXT" : "text";

    static readonly Dictionary<string, string> PgAliases = new(StringComparer.Ordinal)
    {
        ["int"] = "integer", ["int4"] = "integer", ["int8"] = "bigint", ["int2"] = "smallint", ["bool"] = "boolean",
        ["float8"] = "double precision", ["float"] = "double precision", ["float4"] = "real", ["decimal"] = "numeric",
        ["varchar"] = "character varying", ["char"] = "character", ["bpchar"] = "character",
        ["timestamptz"] = "timestamp with time zone", ["timestamp"] = "timestamp without time zone",
        ["timetz"] = "time with time zone", ["time"] = "time without time zone",
        ["serial"] = "integer", ["serial4"] = "integer", ["bigserial"] = "bigint", ["serial8"] = "bigint", ["smallserial"] = "smallint", ["serial2"] = "smallint",
    };

    /// <summary>
    /// A type name as PostgreSQL's format_type writes it ("int" → "integer", "varchar(20)" → "character varying(20)",
    /// "timestamptz" → "timestamp with time zone", "int[]" → "integer[]"); SQLite: upper case. Whitespace is collapsed.
    /// </summary>
    public static string Normalize(string type, DbEngine engine)
    {
        var t = string.Join(' ', type.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (engine == DbEngine.Sqlite) return t.ToUpperInvariant().Replace(" (", "(", StringComparison.Ordinal);
        t = t.ToLowerInvariant();
        var array = "";
        while (t.EndsWith("[]", StringComparison.Ordinal)) { array += "[]"; t = t[..^2].TrimEnd(); }
        // "name(args) rest": "varchar(20)", "timestamptz(3)", "timestamp(3) with time zone", "double precision".
        var m = TypeShape().Match(t);
        if (!m.Success) return t + array;
        var name = $"{m.Groups[1].Value.Trim()} {m.Groups[3].Value.Trim()}".Trim();
        var args = m.Groups[2].Value.Replace(" ", "", StringComparison.Ordinal);
        if (PgAliases.TryGetValue(name, out var canonical)) name = canonical;
        // format_type writes a time precision after the first word: "timestamp(3) with time zone".
        if (args.Length > 0 && name.StartsWith("time", StringComparison.Ordinal) && name.IndexOf(' ') is var space and > 0)
            return name[..space] + args + name[space..] + array;
        return name + args + array;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^([a-z_][a-z0-9_ .""]*?)\s*(\([^)]*\))?(?:\s+([a-z ]+))?$")]
    private static partial System.Text.RegularExpressions.Regex TypeShape();

    public static bool Same(string a, string b, DbEngine engine) => Normalize(a, engine) == Normalize(b, engine);

    /// <summary>Serial pseudo-types only exist when a column is created.</summary>
    public static bool IsSerial(string type) => type.Trim().ToLowerInvariant() is "serial" or "bigserial" or "smallserial" or "serial2" or "serial4" or "serial8";

    public static bool IsUuid(string type) => type.Trim().Equals("uuid", StringComparison.OrdinalIgnoreCase);
}
