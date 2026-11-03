using PostFree.Core.Sql;

namespace PostFree.Core.Erd;

/// <summary>How a uuid key is stored on SQLite (it has no uuid type).</summary>
public enum SqliteUuidStorage { Text, Blob }

/// <summary>
/// Designer operations on a model that keep it consistent: a renamed table or column is renamed in every foreign key, index and
/// check that names it; the uuid key quick action; foreign keys that take the referenced column's type; validation. The caller
/// clones the tables an operation touches first (<see cref="Touches"/>), so the undo history keeps the old ones intact.
/// </summary>
public static class ErdOps
{
    public static string ForeignKeyName(string table, IEnumerable<string> columns) => Trim63($"fk_{table}_{string.Join("_", columns)}");

    public static string IndexName(string table, IEnumerable<string> columns, bool unique) => Trim63($"{(unique ? "ux" : "ix")}_{table}_{string.Join("_", columns)}");

    static string Trim63(string name) => name.Length > 63 ? name[..63] : name; // PostgreSQL's identifier limit

    /// <summary>Tables an edit of <paramref name="key"/> (a rename, a delete) also changes: those with a foreign key to it.</summary>
    public static Func<ErdTable, bool> Touches(string key) => t => t.Key == key || t.ForeignKeys.Exists(f => f.RefKey == key);

    /// <summary>A name not used by any table of <paramref name="schema"/>: "table", "table_2", …</summary>
    public static string UniqueTableName(ErdModel model, string schema, string name)
    {
        var candidate = name;
        for (var n = 2; model.Tables.Exists(t => t.Schema == schema && string.Equals(t.Name, candidate, StringComparison.OrdinalIgnoreCase)); n++) candidate = $"{name}_{n}";
        return candidate;
    }

    public static string UniqueColumnName(ErdTable table, string name)
    {
        var candidate = name;
        for (var n = 2; table.Columns.Exists(c => string.Equals(c.Name, candidate, StringComparison.OrdinalIgnoreCase)); n++) candidate = $"{name}_{n}";
        return candidate;
    }

    /// <summary>Renames a table and every foreign key pointing at it.</summary>
    public static void RenameTable(ErdModel model, ErdTable table, string name)
    {
        var oldKey = table.Key;
        foreach (var fk in model.Tables.SelectMany(t => t.ForeignKeys).Where(f => f.RefKey == oldKey)) fk.RefTable = name;
        table.Name = name;
    }

    /// <summary>Renames a column in its table (keys, indexes, checks) and in every foreign key that references it.</summary>
    public static void RenameColumn(ErdModel model, ErdTable table, ErdColumn column, string name, DbEngine engine)
    {
        var old = column.Name;
        column.Name = name;
        foreach (var fk in table.ForeignKeys) Replace(fk.Columns, old, name);
        foreach (var ix in table.Indexes) Replace(ix.Columns, old, name);
        foreach (var ck in table.Checks) ck.Expression = RenameIdentifier(ck.Expression, old, name, engine);
        foreach (var fk in model.Tables.SelectMany(t => t.ForeignKeys).Where(f => f.RefKey == table.Key)) Replace(fk.RefColumns, old, name);
    }

    static void Replace(List<string> list, string old, string name)
    {
        for (var i = 0; i < list.Count; i++) if (list[i] == old) list[i] = name;
    }

    /// <summary>Renames the identifier <paramref name="old"/> (bare or quoted) in an expression, leaving strings and other words alone.</summary>
    public static string RenameIdentifier(string expression, string old, string name, DbEngine engine)
    {
        var tokens = SqlText.Tokens(expression);
        var sb = new System.Text.StringBuilder(expression);
        foreach (var t in tokens.AsEnumerable().Reverse())
        {
            var text = t.Text(expression);
            var match = t.Kind == SqlTokenKind.Word ? string.Equals(text, old, StringComparison.OrdinalIgnoreCase)
                : t.Kind == SqlTokenKind.QuotedName && SqlText.Unquote(text) == old;
            if (!match) continue;
            sb.Remove(t.Start, t.Length).Insert(t.Start, Quote(engine, name));
        }
        return sb.ToString();
    }

    /// <summary>Removes a column and what depends on it in its table; foreign keys from other tables to it go too.</summary>
    public static void DeleteColumn(ErdModel model, ErdTable table, ErdColumn column)
    {
        table.Columns.Remove(column);
        table.ForeignKeys.RemoveAll(f => f.Columns.Contains(column.Name));
        table.Indexes.RemoveAll(i => i.Columns.Contains(column.Name));
        foreach (var t in model.Tables) t.ForeignKeys.RemoveAll(f => f.RefKey == table.Key && f.RefColumns.Contains(column.Name));
    }

    /// <summary>Removes a table and the foreign keys of other tables that point at it.</summary>
    public static void DeleteTable(ErdModel model, ErdTable table)
    {
        model.Tables.Remove(table);
        foreach (var t in model.Tables) t.ForeignKeys.RemoveAll(f => f.RefKey == table.Key);
    }

    /// <summary>
    /// The uuid primary key quick action: an "id" column (the existing single key column when there is one) becomes a uuid key with
    /// a generated default. PostgreSQL: uuid DEFAULT gen_random_uuid(). SQLite: TEXT (36 characters) or BLOB (16 bytes) with a
    /// CHECK on its shape and a random default. Foreign keys that reference it take the new type.
    /// </summary>
    public static ErdColumn MakeUuidKey(ErdModel model, ErdTable table, DbEngine engine, SqliteUuidStorage storage = SqliteUuidStorage.Text)
    {
        var keys = table.Columns.Where(c => c.PrimaryKey).ToList();
        var column = keys.Count == 1 ? keys[0] : null;
        if (column is null)
        {
            foreach (var k in keys) k.PrimaryKey = false;
            column = table.Column("id") ?? new ErdColumn { Name = UniqueColumnName(table, "id") };
            if (!table.Columns.Contains(column)) table.Columns.Insert(0, column);
        }
        (column.PrimaryKey, column.NotNull, column.Identity, column.Unique) = (true, true, false, false);
        var checkName = $"ck_{table.Name}_{column.Name}_uuid";
        table.Checks.RemoveAll(c => c.Name == checkName);
        if (engine == DbEngine.Postgres)
        {
            column.Type = "uuid";
            column.Default = "gen_random_uuid()";
        }
        else
        {
            var q = Quote(engine, column.Name);
            if (storage == SqliteUuidStorage.Blob)
            {
                column.Type = "BLOB";
                // NOTE: 16 random bytes, without the version 4 bits set; a client that needs RFC 9562 bits sets the value itself.
                column.Default = "(randomblob(16))";
                table.Checks.Add(new ErdCheck { Name = checkName, Expression = $"typeof({q}) = 'blob' AND length({q}) = 16" });
            }
            else
            {
                column.Type = "TEXT";
                column.Default = SqliteUuidV4;
                table.Checks.Add(new ErdCheck
                {
                    Name = checkName,
                    Expression = $"length({q}) = 36 AND substr({q}, 9, 1) = '-' AND substr({q}, 14, 1) = '-' AND substr({q}, 19, 1) = '-' AND substr({q}, 24, 1) = '-'",
                });
            }
        }
        foreach (var t in model.Tables)
            foreach (var fk in t.ForeignKeys.Where(f => f.RefKey == table.Key))
                for (var i = 0; i < fk.RefColumns.Count && i < fk.Columns.Count; i++)
                    if (fk.RefColumns[i] == column.Name && t.Column(fk.Columns[i]) is { } child)
                        (child.Type, child.Identity) = (ReferencingType(column.Type), false);
        return column;
    }

    /// <summary>A random version 4 uuid as lower-case text (8-4-4-4-12), as a SQLite column default.</summary>
    public const string SqliteUuidV4 = "(lower(hex(randomblob(4)) || '-' || hex(randomblob(2)) || '-4' || substr(hex(randomblob(2)), 2) || '-' || "
        + "substr('89ab', 1 + (abs(random()) % 4), 1) || substr(hex(randomblob(2)), 2) || '-' || hex(randomblob(6))))";

    /// <summary>The type of a column that references a column of <paramref name="type"/>: serials and identities become their integer.</summary>
    public static string ReferencingType(string type) => type.Trim().ToLowerInvariant() switch
    {
        "serial" or "serial4" => "integer",
        "bigserial" or "serial8" => "bigint",
        "smallserial" or "serial2" => "smallint",
        _ => type,
    };

    /// <summary>
    /// Draws a foreign key from <paramref name="column"/> of <paramref name="table"/> to <paramref name="refColumn"/> of
    /// <paramref name="refTable"/>; the referencing column takes the referenced type (a uuid key gets uuid references).
    /// </summary>
    public static ErdForeignKey AddForeignKey(ErdTable table, ErdColumn column, ErdTable refTable, ErdColumn refColumn)
    {
        column.Type = ReferencingType(refColumn.Type);
        column.Identity = false;
        var fk = new ErdForeignKey
        {
            Name = ForeignKeyName(table.Name, [column.Name]), Columns = [column.Name], RefSchema = refTable.Schema, RefTable = refTable.Name, RefColumns = [refColumn.Name],
        };
        table.ForeignKeys.RemoveAll(f => f.Columns.SequenceEqual(fk.Columns));
        table.ForeignKeys.Add(fk);
        return fk;
    }

    public static string Quote(DbEngine engine, string name) => engine == DbEngine.Sqlite ? SqlText.QuoteSqlite(name) : SqlText.QuotePostgres(name);

    /// <summary>Problems that stop a script: empty or repeated names, foreign keys to tables or columns that don't exist.</summary>
    public static List<string> Validate(ErdModel model)
    {
        List<string> errors = [];
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in model.Tables)
        {
            if (t.Name.Trim().Length == 0) errors.Add("A table has no name.");
            else if (!keys.Add(t.Key)) errors.Add($"Two tables are named {t.Key}.");
            if (t.IsView) continue;
            if (t.Columns.Count == 0) errors.Add($"{t.Key} has no columns.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in t.Columns)
            {
                if (c.Name.Trim().Length == 0) errors.Add($"{t.Key} has a column without a name.");
                else if (!names.Add(c.Name)) errors.Add($"{t.Key} has two columns named {c.Name}.");
                if (c.Type.Trim().Length == 0) errors.Add($"{t.Key}.{c.Name} has no type.");
            }
            foreach (var fk in t.ForeignKeys)
            {
                var target = model.Find(fk.RefKey);
                if (target is null) errors.Add($"{t.Key}: foreign key {fk.Name} references {fk.RefKey}, which is not in the diagram.");
                else if (fk.RefColumns.Find(c => target.Column(c) is null) is { } missing) errors.Add($"{t.Key}: foreign key {fk.Name} references {fk.RefKey}.{missing}, which does not exist.");
                if (fk.Columns.Find(c => t.Column(c) is null) is { } own) errors.Add($"{t.Key}: foreign key {fk.Name} uses {own}, which does not exist.");
                if (fk.Columns.Count != fk.RefColumns.Count || fk.Columns.Count == 0) errors.Add($"{t.Key}: foreign key {fk.Name} pairs {fk.Columns.Count} columns with {fk.RefColumns.Count}.");
            }
            foreach (var ix in t.Indexes)
                if (ix.Columns.Count == 0) errors.Add($"{t.Key}: index {ix.Name} has no columns.");
        }
        return errors;
    }
}
