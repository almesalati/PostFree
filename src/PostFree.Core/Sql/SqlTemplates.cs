namespace PostFree.Core.Sql;

public enum SqlTemplate { Select, Count, Insert, Update, Delete }

/// <summary>Statements for a table to start from. Values to give are <c>{{$prompt}}</c>s of the column's type (<see cref="SqlPrompts"/>), so they run as they are.</summary>
public static class SqlTemplates
{
    public static string Build(ISqlEngine engine, DbObject table, IReadOnlyList<DbColumn> columns, SqlTemplate template)
    {
        var name = engine.Qualified(table);
        var keys = columns.Where(c => c.PrimaryKey).ToList();
        if (keys.Count == 0) keys = [.. columns.Take(1)];
        // Without a key the first column stands in, to be checked by the user.
        var where = string.Join("\n  AND ", keys.Select(c => $"{engine.Quote(c.Name)} = {Ask(c)}"));
        var values = columns.Where(c => !keys.Contains(c)).ToList();
        if (values.Count == 0) values = keys;
        // What the database fills in itself (a default, a generated key) is left to it.
        var given = columns.Where(c => string.IsNullOrEmpty(c.Default)).ToList();
        if (given.Count == 0) given = [.. columns];
        return template switch
        {
            SqlTemplate.Count => $"SELECT count(*)\nFROM {name};",
            SqlTemplate.Insert => $"INSERT INTO {name} ({Names(given)})\nVALUES ({string.Join(", ", given.Select(Ask))});",
            SqlTemplate.Update => $"UPDATE {name}\nSET {string.Join(",\n    ", values.Select(c => $"{engine.Quote(c.Name)} = {Ask(c)}"))}\nWHERE {where};",
            SqlTemplate.Delete => $"DELETE FROM {name}\nWHERE {where};",
            _ => $"SELECT {(columns.Count == 0 ? "*" : Names(columns))}\nFROM {name}\nLIMIT 100;",
        };

        string Names(IEnumerable<DbColumn> c) => string.Join(", ", c.Select(x => engine.Quote(x.Name)));
    }

    static string Ask(DbColumn c)
    {
        var type = c.Type.ToLowerInvariant();
        var ask = SqlTypes.KindOf(c.Type, c.Name) switch
        {
            SqlKind.Number => type.Contains("int", StringComparison.Ordinal) ? " int" : " number",
            SqlKind.Bool => " bool",
            SqlKind.Date => " date",
            SqlKind.Timestamp or SqlKind.TimestampTz => " datetime",
            _ => "",
        };
        return $"{{{{$prompt \"{c.Name.Replace('"', '\'').Replace('}', ')')}\"{ask}}}}}";
    }
}
