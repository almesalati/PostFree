using System.Data.Common;
using PostFree.Core.Sql;
using static PostFree.Core.Sql.SqlEngines;

namespace PostFree.Core.Erd;

/// <summary>
/// Reverse engineering: the tables and views of a database with their columns, keys, foreign keys, indexes and checks, in a
/// handful of catalog queries (not one per table), so hundreds of tables read in one round trip each.
/// </summary>
public static class ErdReader
{
    /// <summary>Reads <paramref name="schemas"/> (null or empty: every user schema; ignored on SQLite).</summary>
    public static Task<ErdModel> ReadAsync(DbEngine engine, DbConnection c, IReadOnlyList<string>? schemas, CancellationToken ct) =>
        engine == DbEngine.Sqlite ? SqliteAsync(c, ct) : PostgresAsync(c, schemas, ct);

    const string UserSchemas = "n.nspname not in ('pg_catalog', 'information_schema') and n.nspname not like 'pg\\_toast%' and n.nspname not like 'pg\\_temp%'";

    static async Task<ErdModel> PostgresAsync(DbConnection c, IReadOnlyList<string>? schemas, CancellationToken ct)
    {
        var filter = schemas is { Count: > 0 } ? " and n.nspname = any(@s)" : "";
        (string, object?)[] args = schemas is { Count: > 0 } ? [("s", schemas.ToArray())] : [];
        Dictionary<(string, string), ErdTable> tables = [];
        foreach (var r in await RowsAsync(c, $"""
            select n.nspname, c.relname, c.relkind in ('v', 'm'), obj_description(c.oid, 'pg_class')
            from pg_class c join pg_namespace n on n.oid = c.relnamespace
            where c.relkind in ('r', 'p', 'f', 'v', 'm') and not c.relispartition and {UserSchemas}{filter}
            order by 1, 2
            """, ct, args).ConfigureAwait(false))
            tables[(S(r[0]), S(r[1]))] = new ErdTable { Schema = S(r[0]), Name = S(r[1]), IsView = r[2] is true, Comment = r[3] as string };

        foreach (var r in await RowsAsync(c, $"""
            select n.nspname, c.relname, a.attname, format_type(a.atttypid, a.atttypmod), a.attnotnull, pg_get_expr(d.adbin, d.adrelid),
                   a.attidentity::text, col_description(c.oid, a.attnum)
            from pg_attribute a join pg_class c on c.oid = a.attrelid join pg_namespace n on n.oid = c.relnamespace
            left join pg_attrdef d on d.adrelid = a.attrelid and d.adnum = a.attnum
            where a.attnum > 0 and not a.attisdropped and c.relkind in ('r', 'p', 'f', 'v', 'm') and not c.relispartition and {UserSchemas}{filter}
            order by n.nspname, c.relname, a.attnum
            """, ct, args).ConfigureAwait(false))
        {
            if (!tables.TryGetValue((S(r[0]), S(r[1])), out var t)) continue;
            t.Columns.Add(new ErdColumn
            {
                Name = S(r[2]), Type = S(r[3]), NotNull = r[4] is true, Default = r[5] as string, Identity = S(r[6]) is "d" or "a", Comment = r[7] as string,
            });
        }

        foreach (var r in await RowsAsync(c, $"""
            select n.nspname, c.relname, con.conname, con.contype::text,
                   array(select a.attname::text from unnest(con.conkey) with ordinality k(n, o) join pg_attribute a on a.attrelid = con.conrelid and a.attnum = k.n order by k.o),
                   fn.nspname, fc.relname,
                   array(select a.attname::text from unnest(con.confkey) with ordinality k(n, o) join pg_attribute a on a.attrelid = con.confrelid and a.attnum = k.n order by k.o),
                   con.confdeltype::text, con.confupdtype::text, pg_get_constraintdef(con.oid)
            from pg_constraint con join pg_class c on c.oid = con.conrelid join pg_namespace n on n.oid = c.relnamespace
            left join pg_class fc on fc.oid = con.confrelid left join pg_namespace fn on fn.oid = fc.relnamespace
            where con.contype in ('p', 'u', 'f', 'c') and {UserSchemas}{filter}
            order by n.nspname, c.relname, con.conname
            """, ct, args).ConfigureAwait(false))
        {
            if (!tables.TryGetValue((S(r[0]), S(r[1])), out var t)) continue;
            var name = S(r[2]);
            var cols = r[4] as string[] ?? [];
            switch (S(r[3]))
            {
                case "p":
                    t.PrimaryKeyName = name;
                    foreach (var col in cols) if (t.Column(col) is { } pk) pk.PrimaryKey = true;
                    break;
                case "u" when cols.Length == 1 && t.Column(cols[0]) is { Unique: false } u:
                    (u.Unique, u.UniqueName) = (true, name);
                    break;
                case "u":
                    t.Indexes.Add(new ErdIndex { Name = name, Columns = [.. cols], Unique = true, IsConstraint = true });
                    break;
                case "f":
                    t.ForeignKeys.Add(new ErdForeignKey
                    {
                        Name = name, Columns = [.. cols], RefSchema = S(r[5]), RefTable = S(r[6]), RefColumns = [.. r[7] as string[] ?? []],
                        OnDelete = PgAction(S(r[8])), OnUpdate = PgAction(S(r[9])),
                    });
                    break;
                case "c":
                    t.Checks.Add(new ErdCheck { Name = name, Expression = CheckBody(S(r[10])) });
                    break;
            }
        }

        // Indexes that no constraint owns (primary keys and UNIQUE constraints have theirs).
        foreach (var r in await RowsAsync(c, $"""
            select n.nspname, c.relname, ic.relname, i.indisunique, am.amname,
                   array(select pg_get_indexdef(i.indexrelid, k, true) from generate_series(1, i.indnkeyatts) k order by k)
            from pg_index i join pg_class ic on ic.oid = i.indexrelid join pg_class c on c.oid = i.indrelid
            join pg_namespace n on n.oid = c.relnamespace join pg_am am on am.oid = ic.relam
            where not exists (select 1 from pg_constraint con where con.conindid = i.indexrelid and con.contype in ('p', 'u', 'x')) and {UserSchemas}{filter}
            order by n.nspname, c.relname, ic.relname
            """, ct, args).ConfigureAwait(false))
        {
            if (!tables.TryGetValue((S(r[0]), S(r[1])), out var t)) continue;
            // NOTE: partial (WHERE) and INCLUDE parts of an index are not read; a changed index is re-created without them.
            t.Indexes.Add(new ErdIndex { Name = S(r[2]), Unique = r[3] is true, Method = S(r[4]) is "btree" ? null : S(r[4]), Columns = [.. r[5] as string[] ?? []] });
        }
        return new ErdModel { Tables = [.. tables.Values] };
    }

    static ErdFkAction PgAction(string code) => code switch
    {
        "r" => ErdFkAction.Restrict,
        "c" => ErdFkAction.Cascade,
        "n" => ErdFkAction.SetNull,
        "d" => ErdFkAction.SetDefault,
        _ => ErdFkAction.NoAction,
    };

    /// <summary>"CHECK ((total >= 0))" → "(total >= 0)"; a trailing NOT VALID is dropped.</summary>
    internal static string CheckBody(string definition)
    {
        var d = definition.Trim();
        if (d.EndsWith(" NOT VALID", StringComparison.OrdinalIgnoreCase)) d = d[..^10].TrimEnd();
        if (d.StartsWith("CHECK", StringComparison.OrdinalIgnoreCase)) d = d[5..].Trim();
        return Unwrap(d);
    }

    /// <summary>Removes parentheses that wrap the whole expression.</summary>
    internal static string Unwrap(string expression)
    {
        var e = expression.Trim();
        while (e.Length >= 2 && e[0] == '(' && Closing(e, 0) == e.Length - 1) e = e[1..^1].Trim();
        return e;
    }

    /// <summary>The index of the parenthesis closing the one at <paramref name="open"/> (quotes skipped), or -1.</summary>
    static int Closing(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch is '\'' or '"' or '`')
            {
                var end = s.IndexOf(ch, i + 1);
                if (end < 0) return -1;
                i = end;
            }
            else if (ch == '[')
            {
                var end = s.IndexOf(']', i + 1);
                if (end < 0) return -1;
                i = end;
            }
            else if (ch == '(') depth++;
            else if (ch == ')' && --depth == 0) return i;
        }
        return -1;
    }

    // ---- SQLite ----

    static async Task<ErdModel> SqliteAsync(DbConnection c, CancellationToken ct)
    {
        const string Main = SqliteEngine.Main;
        Dictionary<string, ErdTable> tables = new(StringComparer.OrdinalIgnoreCase);
        foreach (var r in await RowsAsync(c, "select name, type, sql from sqlite_master where type in ('table', 'view') and name not like 'sqlite\\_%' escape '\\' order by name", ct).ConfigureAwait(false))
            tables[S(r[0])] = new ErdTable { Schema = Main, Name = S(r[0]), IsView = S(r[1]) == "view", Comment = null, Was = r[2] as string };

        foreach (var r in await RowsAsync(c, """
            select m.name, p.name, p.type, p."notnull", p.dflt_value, p.pk from sqlite_master m join pragma_table_info(m.name) p
            where m.type = 'table' and m.name not like 'sqlite\_%' escape '\' order by m.name, p.cid
            """, ct).ConfigureAwait(false))
        {
            if (!tables.TryGetValue(S(r[0]), out var t)) continue;
            // NOTE: a composite key's columns are flagged in table order; a key declared in another order keeps its columns, not that order.
            t.Columns.Add(new ErdColumn { Name = S(r[1]), Type = S(r[2]), NotNull = r[3] is 1L, Default = r[4] as string, PrimaryKey = r[5] is long pk && pk > 0 });
        }
        // Views one by one: a view over a table that no longer exists can't list its columns, and shows without them.
        foreach (var view in tables.Values.Where(t => t.IsView))
        {
            try
            {
                foreach (var r in await RowsAsync(c, "select name, type from pragma_table_info(@v) order by cid", ct, ("v", view.Name)).ConfigureAwait(false))
                    view.Columns.Add(new ErdColumn { Name = S(r[0]), Type = S(r[1]) });
            }
            catch (DbException) { view.Comment = "This view can't be read (it refers to a missing table or column)."; }
        }
        foreach (var g in (await RowsAsync(c, """
            select m.name, f.id, f."table", f."from", f."to", f.on_update, f.on_delete
            from sqlite_master m join pragma_foreign_key_list(m.name) f where m.type = 'table' order by m.name, f.id, f.seq
            """, ct).ConfigureAwait(false)).GroupBy(r => (S(r[0]), Convert.ToInt64(r[1], System.Globalization.CultureInfo.InvariantCulture))))
        {
            if (!tables.TryGetValue(g.Key.Item1, out var t)) continue;
            var first = g.First();
            var refName = S(first[2]);
            var refTable = tables.GetValueOrDefault(refName);
            List<string> from = [.. g.Select(r => S(r[3]))];
            // A REFERENCES without columns means the parent's primary key.
            List<string> to = g.All(r => r[4] is string) ? [.. g.Select(r => S(r[4]))]
                : [.. refTable?.Columns.Where(col => col.PrimaryKey).Select(col => col.Name) ?? []];
            t.ForeignKeys.Add(new ErdForeignKey
            {
                Name = ErdOps.ForeignKeyName(t.Name, from), Columns = from, RefSchema = Main, RefTable = refTable?.Name ?? refName, RefColumns = to,
                OnUpdate = SqliteAction(S(first[5])), OnDelete = SqliteAction(S(first[6])),
            });
        }

        foreach (var g in (await RowsAsync(c, """
            select m.name, il.name, il."unique", il.origin, ii.name, s.sql
            from sqlite_master m join pragma_index_list(m.name) il join pragma_index_info(il.name) ii
            left join sqlite_master s on s.type = 'index' and s.name = il.name
            where m.type = 'table' order by m.name, il.name, ii.seqno
            """, ct).ConfigureAwait(false)).GroupBy(r => (S(r[0]), S(r[1]))))
        {
            if (!tables.TryGetValue(g.Key.Item1, out var t)) continue;
            var first = g.First();
            var origin = S(first[3]);
            List<string> cols = [.. g.Select(r => r[4] as string ?? "?")];
            if (origin == "pk") continue;
            if (origin == "u" && cols.Count == 1 && t.Column(cols[0]) is { Unique: false } u) u.Unique = true;
            else if (origin == "u") t.Indexes.Add(new ErdIndex { Name = g.Key.Item2, Columns = cols, Unique = true, IsConstraint = true });
            else
            {
                // NOTE: expression and partial indexes on SQLite are read with "?" for an expression column and without the WHERE.
                t.Indexes.Add(new ErdIndex { Name = g.Key.Item2, Columns = cols, Unique = first[2] is 1L });
            }
        }

        foreach (var r in await RowsAsync(c, "select tbl_name, sql from sqlite_master where type = 'trigger' and sql is not null order by name", ct).ConfigureAwait(false))
            if (tables.TryGetValue(S(r[0]), out var t)) t.Triggers.Add(S(r[1]));

        foreach (var t in tables.Values)
        {
            // The stored CREATE statement was parked in Was: checks, AUTOINCREMENT and the key order come from it.
            var sql = t.Was ?? "";
            t.Was = null;
            if (t.IsView) continue;
            t.Checks.AddRange(SqliteChecks(sql));
            if (sql.Contains("AUTOINCREMENT", StringComparison.OrdinalIgnoreCase) && t.Columns.Count(col => col.PrimaryKey) == 1)
                t.Columns.First(col => col.PrimaryKey).Identity = true;
        }
        return new ErdModel { Tables = [.. tables.Values] };
    }

    static ErdFkAction SqliteAction(string text) => text.ToUpperInvariant() switch
    {
        "RESTRICT" => ErdFkAction.Restrict,
        "CASCADE" => ErdFkAction.Cascade,
        "SET NULL" => ErdFkAction.SetNull,
        "SET DEFAULT" => ErdFkAction.SetDefault,
        _ => ErdFkAction.NoAction,
    };

    /// <summary>The CHECK constraints of a stored CREATE TABLE (SQLite keeps no catalog of them), named or not.</summary>
    internal static List<ErdCheck> SqliteChecks(string createSql)
    {
        List<ErdCheck> checks = [];
        var tokens = SqlText.Tokens(createSql);
        for (var i = 0; i < tokens.Count; i++)
        {
            if (!SqlText.Is(createSql, tokens[i], "CHECK")) continue;
            var open = i + 1 < tokens.Count ? tokens[i + 1].Start : -1;
            if (open < 0 || createSql[open] != '(') continue;
            var close = Closing(createSql, open);
            if (close < 0) continue;
            var name = i >= 2 && SqlText.Is(createSql, tokens[i - 2], "CONSTRAINT") ? SqlText.Unquote(tokens[i - 1].Text(createSql)) : "";
            checks.Add(new ErdCheck { Name = name, Expression = Unwrap(createSql[(open + 1)..close]) });
        }
        return checks;
    }
}
