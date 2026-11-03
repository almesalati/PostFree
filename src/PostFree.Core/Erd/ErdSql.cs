using System.Text;
using PostFree.Core.Sql;

namespace PostFree.Core.Erd;

/// <summary>One statement of a migration; <see cref="Destructive"/> ones (a dropped table or column) need a confirmation.</summary>
public sealed record ErdStep(string Sql, string Comment, bool Destructive = false);

/// <summary>
/// A migration (or a CREATE script): statements in the order they run. SQLite scripts that rebuild a table set
/// <see cref="ForeignKeysOff"/>: foreign keys are switched off around the transaction and checked before it commits.
/// </summary>
public sealed class ErdScript(DbEngine engine)
{
    public DbEngine Engine { get; } = engine;
    public List<ErdStep> Steps { get; } = [];
    public List<string> Errors { get; } = [];
    public bool ForeignKeysOff { get; set; }

    public bool IsEmpty => Steps.Count == 0;
    public IEnumerable<ErdStep> Destructive => Steps.Where(s => s.Destructive);

    /// <summary>The script as text: wrapped in a transaction (and SQLite's foreign key switch) when <paramref name="transaction"/>.</summary>
    public string ToText(bool transaction = true)
    {
        var sb = new StringBuilder();
        if (Errors.Count > 0)
        {
            foreach (var e in Errors) sb.Append("-- Error: ").Append(e).Append('\n');
            return sb.ToString();
        }
        if (Steps.Count == 0) return "-- No changes.\n";
        if (transaction && ForeignKeysOff) sb.Append("PRAGMA foreign_keys = OFF;\n");
        if (transaction) sb.Append("BEGIN;\n\n");
        foreach (var step in Steps)
        {
            if (step.Comment.Length > 0) sb.Append("-- ").Append(step.Comment).Append(step.Destructive ? " (destructive)" : "").Append('\n');
            sb.Append(step.Sql).Append(";\n\n");
        }
        if (transaction && ForeignKeysOff) sb.Append("PRAGMA foreign_key_check;\n");
        if (transaction) sb.Append("COMMIT;\n");
        if (transaction && ForeignKeysOff) sb.Append("PRAGMA foreign_keys = ON;\n");
        return sb.ToString();
    }
}

/// <summary>
/// Forward engineering and migrations. <see cref="Migration"/> compares a design with the database it was read from: tables and
/// columns pair up by their <c>Was</c> names (a rename is a rename), keys, foreign keys, indexes and checks by what they say.
/// PostgreSQL alters in place (DDL is transactional); SQLite renames and adds simple columns with ALTER TABLE and rebuilds a table
/// for anything else (create the new table, copy, drop, rename, then its indexes and triggers).
/// </summary>
public static class ErdSql
{
    /// <summary>CREATE statements for <paramref name="model"/> (or only <paramref name="tables"/> of it): tables, keys, indexes, foreign keys.</summary>
    public static ErdScript Create(ErdModel model, DbEngine engine, IEnumerable<ErdTable>? tables = null)
    {
        var picked = tables?.ToHashSet() ?? [.. model.Tables];
        var design = new ErdModel
        {
            Tables = [.. model.Tables.Where(picked.Contains).Where(t => !t.IsView).Select(t =>
            {
                var copy = t.Clone();
                copy.Was = null;
                foreach (var c in copy.Columns) c.Was = null;
                // A foreign key to a table outside the selection would not run on its own.
                copy.ForeignKeys.RemoveAll(f => !picked.Any(p => p.Key == f.RefKey));
                return copy;
            })],
        };
        return Migration(new ErdModel(), design, engine);
    }

    public static ErdScript Migration(ErdModel live, ErdModel design, DbEngine engine)
    {
        var script = new ErdScript(engine);
        script.Errors.AddRange(ErdOps.Validate(design));
        if (script.Errors.Count > 0) return script;
        var diff = new Diff(live, design, engine);
        if (engine == DbEngine.Sqlite) Sqlite(diff, script);
        else Postgres(diff, script);
        return script;
    }

    /// <summary>The pairing of design tables and columns with the database's, and the names translated into the design's.</summary>
    sealed class Diff
    {
        public readonly DbEngine Engine;
        public readonly List<(ErdTable Live, ErdTable Design)> Pairs = [];
        public readonly List<ErdTable> Added = [], Dropped = [];
        readonly Dictionary<string, ErdTable> _designByLiveKey = [];
        readonly Dictionary<ErdTable, ErdTable> _liveByDesign = [];
        readonly Dictionary<ErdTable, Dictionary<string, string>> _columnMap = [];

        public Diff(ErdModel live, ErdModel design, DbEngine engine)
        {
            Engine = engine;
            var byKey = live.Tables.Where(t => !t.IsView).ToDictionary(t => t.Key, StringComparer.Ordinal);
            var paired = new HashSet<ErdTable>();
            foreach (var d in design.Tables.Where(t => !t.IsView))
            {
                if (d.Was is { } was && byKey.TryGetValue(ErdTable.KeyOf(d.Schema, was), out var l) && paired.Add(l))
                {
                    Pairs.Add((l, d));
                    _designByLiveKey[l.Key] = d;
                    _liveByDesign[d] = l;
                    // Live column → design column, through the design's Was names.
                    _columnMap[l] = d.Columns.Where(c => c.Was is not null && l.Column(c.Was) is not null).ToDictionary(c => c.Was!, c => c.Name);
                }
                else Added.Add(d);
            }
            Dropped.AddRange(live.Tables.Where(t => !t.IsView && !paired.Contains(t)));
        }

        /// <summary>A live table's column as the design calls it; null when the design dropped it.</summary>
        public string? Column(ErdTable live, string name) => _columnMap.TryGetValue(live, out var map) && map.TryGetValue(name, out var d) ? d : null;

        /// <summary>The live column the design column came from.</summary>
        public static ErdColumn? LiveOf(ErdTable live, ErdColumn design) => design.Was is { } was ? live.Column(was) : null;

        public string ForeignKey(ErdForeignKey fk) =>
            $"{string.Join(",", fk.Columns)}>{fk.RefKey}({string.Join(",", fk.RefColumns)}) {fk.OnDelete} {fk.OnUpdate}";

        /// <summary>A live foreign key in the design's names; null when a column or the referenced table is gone from the design.</summary>
        public string? LiveForeignKey(ErdTable live, ErdForeignKey fk)
        {
            if (!_designByLiveKey.TryGetValue(fk.RefKey, out var refDesign)) return null;
            var refLive = _liveByDesign[refDesign];
            var cols = fk.Columns.Select(c => Column(live, c)).ToList();
            var refs = fk.RefColumns.Select(c => Column(refLive, c)).ToList();
            if (cols.Contains(null) || refs.Contains(null)) return null;
            // A column on either side changes type: the key is dropped first and added again after (PostgreSQL won't alter a
            // column type under a foreign key whose types would no longer match).
            if (TypeChanged(live, fk.Columns) || TypeChanged(refLive, fk.RefColumns)) return null;
            return $"{string.Join(",", cols)}>{refDesign.Key}({string.Join(",", refs)}) {fk.OnDelete} {fk.OnUpdate}";
        }

        bool TypeChanged(ErdTable live, List<string> columns) =>
            _designByLiveKey.TryGetValue(live.Key, out var design) && columns.Exists(c =>
                live.Column(c) is { } lc && Column(live, c) is { } name && design.Column(name) is { } dc && !ErdTypes.Same(lc.Type, dc.Type, Engine));

        public string Index(ErdIndex ix) => $"{string.Join(",", ix.Columns)} {ix.Unique} {ix.Method}";

        public string LiveIndex(ErdTable live, ErdIndex ix) => $"{string.Join(",", ix.Columns.Select(c => Column(live, c) ?? c))} {ix.Unique} {ix.Method}";

        public string Check(ErdCheck ck) => Collapse(ck.Expression);

        public string LiveCheck(ErdTable live, ErdCheck ck)
        {
            var e = ck.Expression;
            foreach (var c in live.Columns)
                if (Column(live, c.Name) is { } d && d != c.Name) e = ErdOps.RenameIdentifier(e, c.Name, d, Engine);
            return Collapse(e);
        }

        static string Collapse(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        public List<string> LiveKey(ErdTable live) => [.. live.Columns.Where(c => c.PrimaryKey).Select(c => Column(live, c.Name) ?? "\0" + c.Name)];

        public static List<string> Key(ErdTable t) => [.. t.Columns.Where(c => c.PrimaryKey).Select(c => c.Name)];
    }

    static string Q(DbEngine e, string name) => ErdOps.Quote(e, name);

    static string Qualified(DbEngine e, string schema, string name) =>
        e == DbEngine.Sqlite || schema.Length == 0 ? Q(e, name) : Q(e, schema) + "." + Q(e, name);

    static string Qualified(DbEngine e, ErdTable t) => Qualified(e, t.Schema, t.Name);

    static string Action(ErdFkAction a) => a switch
    {
        ErdFkAction.Restrict => "RESTRICT",
        ErdFkAction.Cascade => "CASCADE",
        ErdFkAction.SetNull => "SET NULL",
        ErdFkAction.SetDefault => "SET DEFAULT",
        _ => "NO ACTION",
    };

    static string References(DbEngine e, ErdForeignKey fk)
    {
        var sb = new StringBuilder($"FOREIGN KEY ({string.Join(", ", fk.Columns.Select(c => Q(e, c)))}) REFERENCES {Qualified(e, fk.RefSchema, fk.RefTable)} ({string.Join(", ", fk.RefColumns.Select(c => Q(e, c)))})");
        if (fk.OnDelete != ErdFkAction.NoAction) sb.Append(" ON DELETE ").Append(Action(fk.OnDelete));
        if (fk.OnUpdate != ErdFkAction.NoAction) sb.Append(" ON UPDATE ").Append(Action(fk.OnUpdate));
        return sb.ToString();
    }

    static string IndexColumn(DbEngine e, string column) =>
        column.Length > 0 && (SqlText.IsWordStart(column[0]) && column.All(SqlText.IsWordChar) || column.Any(char.IsWhiteSpace) && !column.Contains('(')) ? Q(e, column) : column;

    static string CreateIndex(DbEngine e, ErdTable t, ErdIndex ix) =>
        $"CREATE {(ix.Unique ? "UNIQUE " : "")}INDEX {Q(e, ix.Name)} ON {Qualified(e, t)}{(e == DbEngine.Postgres && ix.Method is { Length: > 0 } m ? " USING " + m : "")} ({string.Join(", ", ix.Columns.Select(c => IndexColumn(e, c)))})";

    static string IndexName(ErdTable t, ErdIndex ix) =>
        ix.Name.Length > 0 && !ix.Name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase) ? ix.Name : ErdOps.IndexName(t.Name, ix.Columns, ix.Unique);

    static string CheckName(ErdTable t, ErdCheck ck, int i) => ck.Name.Length > 0 ? ck.Name : $"ck_{t.Name}_{i + 1}";

    // ---- PostgreSQL ----

    static string PgColumn(ErdColumn c)
    {
        var sb = new StringBuilder($"{Q(DbEngine.Postgres, c.Name)} {c.Type}");
        if (c.Identity) sb.Append(" GENERATED BY DEFAULT AS IDENTITY");
        if (c.NotNull || c.PrimaryKey) sb.Append(" NOT NULL");
        if (c.Default is { Length: > 0 } d && !c.Identity) sb.Append(" DEFAULT ").Append(d);
        return sb.ToString();
    }

    static void Postgres(Diff diff, ErdScript s)
    {
        const DbEngine E = DbEngine.Postgres;
        var steps = s.Steps;

        // 1. Drop what changed or went away, by the database's names, before anything is renamed.
        foreach (var (l, d) in diff.Pairs)
        {
            var designFks = d.ForeignKeys.Select(diff.ForeignKey).ToHashSet();
            foreach (var fk in l.ForeignKeys.Where(f => diff.LiveForeignKey(l, f) is not { } sig || !designFks.Contains(sig)))
                steps.Add(new($"ALTER TABLE {Qualified(E, l)} DROP CONSTRAINT {Q(E, fk.Name)}", $"Drop foreign key {fk.Name} of {l.Key}"));
        }
        foreach (var (l, d) in diff.Pairs)
        {
            var checks = d.Checks.Select(diff.Check).ToHashSet();
            foreach (var ck in l.Checks.Where(c => !checks.Contains(diff.LiveCheck(l, c))))
                steps.Add(new($"ALTER TABLE {Qualified(E, l)} DROP CONSTRAINT {Q(E, ck.Name)}", $"Drop check {ck.Name} of {l.Key}"));
            var indexes = d.Indexes.Select(diff.Index).ToHashSet();
            foreach (var ix in l.Indexes.Where(i => !indexes.Contains(diff.LiveIndex(l, i))))
                steps.Add(ix.IsConstraint
                    ? new($"ALTER TABLE {Qualified(E, l)} DROP CONSTRAINT {Q(E, ix.Name)}", $"Drop unique constraint {ix.Name} of {l.Key}")
                    : new($"DROP INDEX {Qualified(E, l.Schema, ix.Name)}", $"Drop index {ix.Name}"));
            foreach (var lc in l.Columns.Where(c => c is { Unique: true, UniqueName: not null }))
                if (diff.Column(l, lc.Name) is { } name && d.Column(name) is { Unique: false })
                    steps.Add(new($"ALTER TABLE {Qualified(E, l)} DROP CONSTRAINT {Q(E, lc.UniqueName!)}", $"Drop unique constraint of {l.Key}.{lc.Name}"));
            if (!diff.LiveKey(l).SequenceEqual(Diff.Key(d)) && l.PrimaryKeyName is { } pk)
                steps.Add(new($"ALTER TABLE {Qualified(E, l)} DROP CONSTRAINT {Q(E, pk)}", $"Drop primary key of {l.Key}"));
        }

        // Dropped tables, before anything is created (a new table may reuse the name); keys among them first.
        foreach (var t in diff.Dropped)
            foreach (var fk in t.ForeignKeys.Where(f => diff.Dropped.Exists(x => x.Key == f.RefKey) && f.RefKey != t.Key))
                steps.Add(new($"ALTER TABLE {Qualified(E, t)} DROP CONSTRAINT {Q(E, fk.Name)}", $"Drop foreign key {fk.Name} of {t.Key}"));
        foreach (var t in diff.Dropped)
            steps.Add(new($"DROP TABLE {Qualified(E, t)}", $"Drop table {t.Key}", Destructive: true));

        // 2. Renames: tables, then columns (PostgreSQL follows them in keys, indexes and views).
        foreach (var (l, d) in diff.Pairs.Where(p => p.Live.Name != p.Design.Name))
            steps.Add(new($"ALTER TABLE {Qualified(E, l)} RENAME TO {Q(E, d.Name)}", $"Rename table {l.Key} to {d.Name}"));
        foreach (var (l, d) in diff.Pairs)
            foreach (var c in d.Columns.Where(c => c.Was is { } was && was != c.Name && l.Column(was) is not null))
                steps.Add(new($"ALTER TABLE {Qualified(E, d)} RENAME COLUMN {Q(E, c.Was!)} TO {Q(E, c.Name)}", $"Rename column {d.Key}.{c.Was} to {c.Name}"));

        // 3. New schemas and tables (foreign keys come last, so tables can reference each other in any order).
        var liveSchemas = diff.Pairs.Select(p => p.Live.Schema).Concat(diff.Dropped.Select(t => t.Schema)).ToHashSet();
        foreach (var schema in diff.Added.Select(t => t.Schema).Distinct().Where(x => x.Length > 0 && x != "public" && !liveSchemas.Contains(x)).Order(StringComparer.Ordinal))
            steps.Add(new($"CREATE SCHEMA IF NOT EXISTS {Q(E, schema)}", $"Create schema {schema}"));
        foreach (var t in diff.Added)
        {
            List<string> lines = [.. t.Columns.Select(c => "    " + PgColumn(c))];
            if (Diff.Key(t) is { Count: > 0 } key) lines.Add($"    CONSTRAINT {Q(E, t.Name + "_pkey")} PRIMARY KEY ({string.Join(", ", key.Select(k => Q(E, k)))})");
            foreach (var c in t.Columns.Where(c => c.Unique && !c.PrimaryKey)) lines.Add($"    CONSTRAINT {Q(E, $"{t.Name}_{c.Name}_key")} UNIQUE ({Q(E, c.Name)})");
            for (var i = 0; i < t.Checks.Count; i++) lines.Add($"    CONSTRAINT {Q(E, CheckName(t, t.Checks[i], i))} CHECK ({t.Checks[i].Expression})");
            steps.Add(new($"CREATE TABLE {Qualified(E, t)} (\n{string.Join(",\n", lines)}\n)", $"Create table {t.Key}"));
        }

        // 4. Columns of existing tables: drop (first: a new column may reuse the name), add, alter.
        foreach (var (l, d) in diff.Pairs)
        {
            var name = Qualified(E, d);
            foreach (var lc in l.Columns.Where(c => diff.Column(l, c.Name) is null))
                steps.Add(new($"ALTER TABLE {name} DROP COLUMN {Q(E, lc.Name)}", $"Drop column {d.Key}.{lc.Name}", Destructive: true));
            foreach (var c in d.Columns)
            {
                if (Diff.LiveOf(l, c) is not { } lc)
                {
                    steps.Add(new($"ALTER TABLE {name} ADD COLUMN {PgColumn(c)}", $"Add column {d.Key}.{c.Name}"));
                    continue;
                }
                // In the order PostgreSQL accepts: drop the identity, the default (an identity can't have one), change the
                // type, set the default, the nullability, then add the identity (it needs NOT NULL).
                var col = Q(E, c.Name);
                if (lc.Identity && !c.Identity)
                    steps.Add(new($"ALTER TABLE {name} ALTER COLUMN {col} DROP IDENTITY", $"Stop {d.Key}.{c.Name} being an identity"));
                var defaultChanged = Collapse(lc.Default) != Collapse(c.Default) || c.Identity && lc.Default is { Length: > 0 };
                if (defaultChanged && (c.Identity || c.Default is not { Length: > 0 }) && lc.Default is { Length: > 0 })
                    steps.Add(new($"ALTER TABLE {name} ALTER COLUMN {col} DROP DEFAULT", $"Drop the default of {d.Key}.{c.Name}"));
                if (!ErdTypes.Same(lc.Type, c.Type, E))
                    steps.Add(new($"ALTER TABLE {name} ALTER COLUMN {col} TYPE {ErdOps.ReferencingType(c.Type)} USING {col}::{ErdOps.ReferencingType(c.Type)}", $"Change the type of {d.Key}.{c.Name} to {c.Type}"));
                if (defaultChanged && !c.Identity && c.Default is { Length: > 0 } dflt)
                    steps.Add(new($"ALTER TABLE {name} ALTER COLUMN {col} SET DEFAULT {dflt}", $"Change the default of {d.Key}.{c.Name}"));
                if ((lc.NotNull || lc.PrimaryKey) != (c.NotNull || c.PrimaryKey || c.Identity))
                    steps.Add(new($"ALTER TABLE {name} ALTER COLUMN {col} {(c.NotNull || c.PrimaryKey || c.Identity ? "SET" : "DROP")} NOT NULL", $"{(c.NotNull ? "Require" : "Allow null in")} {d.Key}.{c.Name}"));
                if (c.Identity && !lc.Identity)
                    steps.Add(new($"ALTER TABLE {name} ALTER COLUMN {col} ADD GENERATED BY DEFAULT AS IDENTITY", $"Make {d.Key}.{c.Name} an identity"));
            }
        }

        // 5. Keys, unique constraints, checks and indexes that are new or changed.
        foreach (var (l, d) in diff.Pairs)
        {
            var name = Qualified(E, d);
            if (!diff.LiveKey(l).SequenceEqual(Diff.Key(d)) && Diff.Key(d) is { Count: > 0 } key)
                steps.Add(new($"ALTER TABLE {name} ADD PRIMARY KEY ({string.Join(", ", key.Select(k => Q(E, k)))})", $"Primary key of {d.Key}"));
            foreach (var c in d.Columns.Where(c => c.Unique && !c.PrimaryKey && Diff.LiveOf(l, c) is not { Unique: true }))
                steps.Add(new($"ALTER TABLE {name} ADD CONSTRAINT {Q(E, $"{d.Name}_{c.Name}_key")} UNIQUE ({Q(E, c.Name)})", $"Make {d.Key}.{c.Name} unique"));
            var liveChecks = l.Checks.Select(c => diff.LiveCheck(l, c)).ToHashSet();
            for (var i = 0; i < d.Checks.Count; i++)
                if (!liveChecks.Contains(diff.Check(d.Checks[i])))
                    steps.Add(new($"ALTER TABLE {name} ADD CONSTRAINT {Q(E, CheckName(d, d.Checks[i], i))} CHECK ({d.Checks[i].Expression})", $"Add check to {d.Key}"));
        }
        foreach (var (l, d) in diff.Pairs.Select(p => ((ErdTable?)p.Live, p.Design)).Concat(diff.Added.Select(t => ((ErdTable?)null, t))))
        {
            var live = l?.Indexes.Select(i => diff.LiveIndex(l, i)).ToHashSet() ?? [];
            foreach (var ix in d.Indexes.Where(i => !live.Contains(diff.Index(i))))
            {
                var named = ix.Name.Length > 0 ? ix : new ErdIndex { Name = IndexName(d, ix), Columns = ix.Columns, Unique = ix.Unique, Method = ix.Method };
                steps.Add(new(CreateIndex(E, d, named), $"Create index {named.Name}"));
            }
        }

        // 6. Foreign keys: new tables' and changed ones.
        foreach (var (l, d) in diff.Pairs.Select(p => ((ErdTable?)p.Live, p.Design)).Concat(diff.Added.Select(t => ((ErdTable?)null, t))))
        {
            var live = l?.ForeignKeys.Select(f => diff.LiveForeignKey(l, f)).OfType<string>().ToHashSet() ?? [];
            foreach (var fk in d.ForeignKeys.Where(f => !live.Contains(diff.ForeignKey(f))))
            {
                var fkName = fk.Name.Length > 0 ? fk.Name : ErdOps.ForeignKeyName(d.Name, fk.Columns);
                steps.Add(new($"ALTER TABLE {Qualified(E, d)} ADD CONSTRAINT {Q(E, fkName)} {References(E, fk)}", $"Foreign key {fkName}: {d.Key} → {fk.RefKey}"));
            }
        }

        // 7. Comments.
        foreach (var (l, d) in diff.Pairs.Select(p => ((ErdTable?)p.Live, p.Design)).Concat(diff.Added.Select(t => ((ErdTable?)null, t))))
        {
            if ((l?.Comment ?? "") != (d.Comment ?? ""))
                steps.Add(new($"COMMENT ON TABLE {Qualified(E, d)} IS {(d.Comment is { Length: > 0 } tc ? SqlText.Literal(tc) : "NULL")}", $"Comment on {d.Key}"));
            foreach (var c in d.Columns)
            {
                var was = l is null ? null : Diff.LiveOf(l, c)?.Comment;
                if ((was ?? "") != (c.Comment ?? ""))
                    steps.Add(new($"COMMENT ON COLUMN {Qualified(E, d)}.{Q(E, c.Name)} IS {(c.Comment is { Length: > 0 } cc ? SqlText.Literal(cc) : "NULL")}", $"Comment on {d.Key}.{c.Name}"));
            }
        }
    }

    static string Collapse(string? s) => s is null ? "" : string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // ---- SQLite ----

    /// <summary>A DEFAULT clause: literals as they are, anything else in parentheses (SQLite requires them for expressions).</summary>
    static string SqliteDefault(string d)
    {
        var t = d.Trim();
        var literal = t.StartsWith('(') || t.StartsWith('\'') || double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)
            || t.ToUpperInvariant() is "NULL" or "TRUE" or "FALSE" or "CURRENT_TIME" or "CURRENT_DATE" or "CURRENT_TIMESTAMP" || t.StartsWith("X'", StringComparison.OrdinalIgnoreCase);
        return literal ? t : $"({t})";
    }

    static string SqliteColumn(ErdColumn c, bool inlineKey)
    {
        var sb = new StringBuilder($"{Q(DbEngine.Sqlite, c.Name)} {c.Type}");
        if (inlineKey) sb.Append(" PRIMARY KEY").Append(c.Identity ? " AUTOINCREMENT" : "");
        if (c.NotNull) sb.Append(" NOT NULL");
        if (c.Unique && !c.PrimaryKey) sb.Append(" UNIQUE");
        if (c.Default is { Length: > 0 } d) sb.Append(" DEFAULT ").Append(SqliteDefault(d));
        return sb.ToString();
    }

    static string SqliteCreate(ErdTable t, string name)
    {
        const DbEngine E = DbEngine.Sqlite;
        var key = Diff.Key(t);
        List<string> lines = [.. t.Columns.Select(c => "    " + SqliteColumn(c, key.Count == 1 && c.PrimaryKey))];
        if (key.Count > 1) lines.Add($"    PRIMARY KEY ({string.Join(", ", key.Select(k => Q(E, k)))})");
        foreach (var ix in t.Indexes.Where(i => i.IsConstraint)) lines.Add($"    UNIQUE ({string.Join(", ", ix.Columns.Select(c => Q(E, c)))})");
        for (var i = 0; i < t.Checks.Count; i++) lines.Add($"    CONSTRAINT {Q(E, CheckName(t, t.Checks[i], i))} CHECK ({t.Checks[i].Expression})");
        foreach (var fk in t.ForeignKeys) lines.Add("    " + References(E, fk));
        return $"CREATE TABLE {Q(E, name)} (\n{string.Join(",\n", lines)}\n)";
    }

    /// <summary>ALTER TABLE ADD COLUMN works for a column that is not a key or unique, and is nullable or has a constant default.</summary>
    static bool SimpleAdd(ErdColumn c) => !c.PrimaryKey && !c.Unique && (!c.NotNull || c.Default is { Length: > 0 } d && !d.TrimStart().StartsWith('('))
        && !(c.Default is { } x && (SqliteDefault(x).StartsWith('(') || x.Trim().StartsWith("CURRENT_", StringComparison.OrdinalIgnoreCase)));

    static void Sqlite(Diff diff, ErdScript s)
    {
        const DbEngine E = DbEngine.Sqlite;
        var steps = s.Steps;
        List<(ErdTable Live, ErdTable Design)> rebuild = [], alter = [];
        foreach (var (l, d) in diff.Pairs)
        {
            var columnsChanged = d.Columns.Any(c => Diff.LiveOf(l, c) is { } lc
                    ? !ErdTypes.Same(lc.Type, c.Type, E) || lc.NotNull != c.NotNull || lc.PrimaryKey != c.PrimaryKey || lc.Unique != c.Unique || lc.Identity != c.Identity
                      || Collapse(lc.Default) != Collapse(c.Default)
                    : !SimpleAdd(c))
                || l.Columns.Any(c => diff.Column(l, c.Name) is null);
            var fksChanged = !l.ForeignKeys.Select(f => diff.LiveForeignKey(l, f) ?? "\0").Order(StringComparer.Ordinal)
                .SequenceEqual(d.ForeignKeys.Select(diff.ForeignKey).Order(StringComparer.Ordinal));
            var checksChanged = !l.Checks.Select(c => diff.LiveCheck(l, c)).Order(StringComparer.Ordinal).SequenceEqual(d.Checks.Select(diff.Check).Order(StringComparer.Ordinal));
            var uniquesChanged = !l.Indexes.Where(i => i.IsConstraint).Select(i => diff.LiveIndex(l, i)).Order(StringComparer.Ordinal)
                .SequenceEqual(d.Indexes.Where(i => i.IsConstraint).Select(diff.Index).Order(StringComparer.Ordinal));
            (columnsChanged || fksChanged || checksChanged || uniquesChanged ? rebuild : alter).Add((l, d));
        }

        // Dropped tables first (a new or renamed table may take the name), with foreign keys off: their rows would fail the
        // implicit delete of tables that reference them.
        foreach (var t in diff.Dropped)
        {
            s.ForeignKeysOff = true;
            steps.Add(new($"DROP TABLE {Q(E, t.Name)}", $"Drop table {t.Name}", Destructive: true));
        }

        // 1. Renames: SQLite follows them into other tables' foreign keys, triggers and views.
        foreach (var (l, d) in diff.Pairs.Where(p => p.Live.Name != p.Design.Name))
            steps.Add(new($"ALTER TABLE {Q(E, l.Name)} RENAME TO {Q(E, d.Name)}", $"Rename table {l.Name} to {d.Name}"));
        foreach (var (l, d) in diff.Pairs)
            foreach (var c in d.Columns.Where(c => c.Was is { } was && was != c.Name && l.Column(was) is not null))
                steps.Add(new($"ALTER TABLE {Q(E, d.Name)} RENAME COLUMN {Q(E, c.Was!)} TO {Q(E, c.Name)}", $"Rename column {d.Name}.{c.Was} to {c.Name}"));

        // 2. Indexes that changed or went away on tables kept as they are (a rebuilt table loses all of its own).
        foreach (var (l, d) in alter)
        {
            var designIx = d.Indexes.Where(i => !i.IsConstraint).Select(diff.Index).ToHashSet();
            foreach (var ix in l.Indexes.Where(i => !i.IsConstraint && !designIx.Contains(diff.LiveIndex(l, i))))
                steps.Add(new($"DROP INDEX {Q(E, ix.Name)}", $"Drop index {ix.Name}"));
        }

        // 3. New tables, with their foreign keys inline (SQLite can't add one later).
        foreach (var t in diff.Added) steps.Add(new(SqliteCreate(t, t.Name), $"Create table {t.Name}"));

        // 4. Simple column additions.
        foreach (var (l, d) in alter)
            foreach (var c in d.Columns.Where(c => Diff.LiveOf(l, c) is null))
                steps.Add(new($"ALTER TABLE {Q(E, d.Name)} ADD COLUMN {SqliteColumn(c, inlineKey: false)}", $"Add column {d.Name}.{c.Name}"));

        // 5. Rebuilds: the procedure of SQLite's ALTER TABLE documentation, with foreign keys off around the transaction.
        // NOTE: the new table is written from the model: WITHOUT ROWID, STRICT, generated columns and collations of the old one are
        // not carried over (the model doesn't hold them). Upgrade path: read them in ErdReader and write them in SqliteCreate.
        foreach (var (l, d) in rebuild)
        {
            s.ForeignKeysOff = true;
            var temp = "_pf_new_" + d.Name;
            var dropped = l.Columns.Where(c => diff.Column(l, c.Name) is null).Select(c => c.Name).ToList();
            steps.Add(new(SqliteCreate(d, temp), $"Rebuild {d.Name}: new table{(dropped.Count > 0 ? $" without {string.Join(", ", dropped)}" : "")}", Destructive: dropped.Count > 0));
            var copied = d.Columns.Where(c => Diff.LiveOf(l, c) is not null).Select(c => Q(E, c.Name)).ToList();
            if (copied.Count > 0)
                steps.Add(new($"INSERT INTO {Q(E, temp)} ({string.Join(", ", copied)}) SELECT {string.Join(", ", copied)} FROM {Q(E, d.Name)}", $"Rebuild {d.Name}: copy the rows"));
            steps.Add(new($"DROP TABLE {Q(E, d.Name)}", $"Rebuild {d.Name}: drop the old table"));
            // Legacy mode for this rename: views on the table are kept as written instead of re-checked against a missing table.
            steps.Add(new("PRAGMA legacy_alter_table = ON", ""));
            steps.Add(new($"ALTER TABLE {Q(E, temp)} RENAME TO {Q(E, d.Name)}", $"Rebuild {d.Name}: put the new table in its place"));
            steps.Add(new("PRAGMA legacy_alter_table = OFF", ""));
            foreach (var ix in d.Indexes.Where(i => !i.IsConstraint))
                steps.Add(new(CreateIndex(E, d, new ErdIndex { Name = IndexName(d, ix), Columns = ix.Columns, Unique = ix.Unique }), $"Rebuild {d.Name}: index {IndexName(d, ix)}"));
            // NOTE: a trigger is re-created as read, with the renames applied; one that uses a dropped column fails when it fires.
            foreach (var trigger in l.Triggers)
            {
                var text = l.Name == d.Name ? trigger : ErdOps.RenameIdentifier(trigger, l.Name, d.Name, E);
                foreach (var c in d.Columns.Where(c => c.Was is { } was && was != c.Name)) text = ErdOps.RenameIdentifier(text, c.Was!, c.Name, E);
                steps.Add(new(text, $"Rebuild {d.Name}: trigger"));
            }
        }

        // 6. New indexes of new and unchanged tables.
        foreach (var (l, d) in alter.Select(p => ((ErdTable?)p.Live, p.Design)).Concat(diff.Added.Select(t => ((ErdTable?)null, t))))
        {
            var live = l?.Indexes.Select(i => diff.LiveIndex(l, i)).ToHashSet() ?? [];
            foreach (var ix in d.Indexes.Where(i => !i.IsConstraint && !live.Contains(diff.Index(i))))
                steps.Add(new(CreateIndex(E, d, new ErdIndex { Name = IndexName(d, ix), Columns = ix.Columns, Unique = ix.Unique }), $"Create index {IndexName(d, ix)}"));
        }
    }
}
