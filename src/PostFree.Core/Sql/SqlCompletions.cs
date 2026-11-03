using PostFree.Core.Scripting;

namespace PostFree.Core.Sql;

/// <summary>
/// Schema-aware SQL autocomplete. From the statement at the caret it finds the tables referenced (FROM / JOIN / UPDATE / INTO,
/// with their aliases), then suggests by position: after <c>alias.</c> that table's columns, after <c>schema.</c> its tables, after
/// FROM / JOIN the tables and views, elsewhere the referenced tables' columns, their aliases, functions and keywords. Pure: runs on the pool.
/// </summary>
// NOTE: references are read by a token scan, not a parser: CTE names and subquery aliases are not known; columns of a subquery are not offered.
public static class SqlCompletions
{
    const int MaxItems = 200;

    sealed record Ref(string? Schema, string Table, string? Alias);

    static readonly HashSet<string> TableWords = new(StringComparer.OrdinalIgnoreCase) { "FROM", "JOIN", "UPDATE", "INTO", "TABLE" };

    /// <summary>Keywords that end a FROM list (after them a comma separates something else).</summary>
    static readonly HashSet<string> ClauseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "WHERE", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "UNION", "INTERSECT", "EXCEPT", "ON", "USING", "SET", "VALUES",
        "RETURNING", "WINDOW", "FETCH", "FOR",
    };

    public static CompletionResult Complete(SqlSchema schema, string text, int caret)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        var quote = schema.Engine == DbEngine.Sqlite ? (Func<string, string>)SqlText.QuoteSqlite : SqlText.QuotePostgres;

        // The word being typed (maybe after an opening quote) and its qualifier ("u." / "public.").
        var start = caret;
        while (start > 0 && SqlText.IsWordChar(text[start - 1])) start--;
        var prefix = text[start..caret];
        if (start > 0 && text[start - 1] == '"') start--;
        if (prefix.Length > 0 && char.IsDigit(prefix[0])) return CompletionResult.Empty;
        string? qualifier = null;
        var before = start;
        if (start > 0 && text[start - 1] == '.')
        {
            var q = start - 1;
            var qe = q;
            if (q > 0 && text[q - 1] == '"')
            {
                var open = text.LastIndexOf('"', q - 2 >= 0 ? q - 2 : 0);
                if (open >= 0) { qualifier = SqlText.Unquote(text[open..qe]); before = open; }
            }
            else
            {
                var qs = q;
                while (qs > 0 && SqlText.IsWordChar(text[qs - 1])) qs--;
                if (qs < q) { qualifier = text[qs..q]; before = qs; }
            }
            if (qualifier is null) return CompletionResult.Empty;
        }

        // The statement around the caret, and what it references.
        var (stmtStart, stmtText) = Statement(text, caret);
        var tokens = SqlText.Tokens(stmtText).Where(t => t.Kind != SqlTokenKind.Comment).ToList();
        var inside = tokens.FindIndex(t => t.Start <= caret - stmtStart && caret - stmtStart <= t.End && t.Kind is SqlTokenKind.String);
        if (inside >= 0 && tokens[inside].Start < caret - stmtStart && tokens[inside].End > caret - stmtStart) return CompletionResult.Empty; // in a string literal
        var refs = References(stmtText, tokens);
        var (tableContext, _) = Position(stmtText, tokens, before - stmtStart);

        List<(CompletionItem Item, int Group)> items = [];
        void Add(string label, CompletionKind kind, string insert, int group, string? signature = null, string? doc = null, int? caretAt = null) =>
            items.Add((new CompletionItem(label, kind, insert, caretAt ?? insert.Length, signature, doc), group));

        if (qualifier is not null)
        {
            var r = refs.FirstOrDefault(x => Same(x.Alias, qualifier)) ?? refs.FirstOrDefault(x => x.Alias is null && Same(x.Table, qualifier));
            var table = r is not null ? Find(schema, r.Schema, r.Table) : null;
            if (table is null && schema.Schemas.FirstOrDefault(s => Same(s, qualifier)) is { } schemaName)
            {
                foreach (var t in schema.Tables.Where(t => Same(t.Schema, schemaName)))
                    Add(t.Name, CompletionKind.Table, quote(t.Name), 0, t.IsView ? "view" : "table", $"{t.Schema}.{t.Name}");
                foreach (var f in schema.Functions.Where(f => Same(f.Schema, schemaName)).DistinctBy(f => f.Name))
                    Add(f.Name, CompletionKind.Function, quote(f.Name) + "()", 1, $"{f.Name}({f.Arguments})", null, quote(f.Name).Length + 1);
            }
            else
            {
                table ??= Find(schema, null, qualifier);
                if (table is not null)
                    foreach (var c in table.Columns) Add(c.Name, CompletionKind.Column, quote(c.Name), 0, c.Type, $"{table.Name}.{c.Name}");
            }
        }
        else if (tableContext)
        {
            foreach (var t in schema.Tables)
            {
                var qualified = IsDefaultSchema(schema, t.Schema) ? quote(t.Name) : quote(t.Schema) + "." + quote(t.Name);
                Add(t.Name, CompletionKind.Table, qualified, 0, t.IsView ? "view" : "table", $"{t.Schema}.{t.Name}");
            }
            foreach (var s in schema.Schemas.Where(s => !IsDefaultSchema(schema, s))) Add(s, CompletionKind.Schema, quote(s), 1, "schema");
            foreach (var k in (string[])["LATERAL", "ONLY"]) Add(k, CompletionKind.Keyword, Case(k, prefix), 3);
        }
        else
        {
            var multiple = refs.Count > 1;
            foreach (var r in refs)
                if (Find(schema, r.Schema, r.Table) is { } table)
                    foreach (var c in table.Columns)
                    {
                        // With several tables, the column comes qualified by its alias when another table has the same name.
                        var clash = multiple && refs.Any(o => o != r && Find(schema, o.Schema, o.Table)?.Columns.Any(oc => Same(oc.Name, c.Name)) == true);
                        var insert = clash ? quote(r.Alias ?? r.Table) + "." + quote(c.Name) : quote(c.Name);
                        Add(c.Name, CompletionKind.Column, insert, 0, c.Type, $"{r.Alias ?? table.Name}.{c.Name}");
                    }
            foreach (var r in refs) Add(r.Alias ?? r.Table, CompletionKind.Table, quote(r.Alias ?? r.Table), 1, r.Alias is null ? "table" : $"alias of {r.Table}");
            foreach (var f in schema.Functions.DistinctBy(f => f.Name))
                Add(f.Name, CompletionKind.Function, quote(f.Name) + "()", 2, $"{f.Schema}.{f.Name}({f.Arguments})", null, quote(f.Name).Length + 1);
            foreach (var f in SqlKeywords.Functions) Add(f, CompletionKind.Function, Case(f, prefix) + "()", 2, null, "built-in", f.Length + 1);
            foreach (var k in SqlKeywords.All) Add(k, CompletionKind.Keyword, Case(k, prefix), 3);
            if (refs.Count == 0)
                foreach (var t in schema.Tables) Add(t.Name, CompletionKind.Table, IsDefaultSchema(schema, t.Schema) ? quote(t.Name) : quote(t.Schema) + "." + quote(t.Name), 4, t.IsView ? "view" : "table");
        }

        // Within a group, in the order added: columns in table order, keywords most common first.
        var ranked = items
            .Select((x, i) => (x.Item, x.Group, Score: Match(prefix, x.Item.Label), Index: i))
            .Where(x => x.Score >= 0)
            .DistinctBy(x => (x.Item.Label.ToUpperInvariant(), x.Item.Kind))
            .OrderBy(x => x.Score).ThenBy(x => x.Group).ThenBy(x => x.Index)
            .Take(MaxItems)
            .Select(x => x.Item)
            .ToList();
        return ranked.Count == 0 ? CompletionResult.Empty : new CompletionResult(start, ranked);
    }

    /// <summary>0 prefix, 1 contained, -1 no match (an empty prefix matches everything).</summary>
    static int Match(string prefix, string label) =>
        prefix.Length == 0 || label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? 0
        : label.Contains(prefix, StringComparison.OrdinalIgnoreCase) ? 1 : -1;

    /// <summary>A keyword in the case the user types in (lower-case "sel" gets "select").</summary>
    static string Case(string word, string prefix) => prefix.Length > 0 && prefix.All(c => !char.IsLetter(c) || char.IsLower(c)) ? word.ToLowerInvariant() : word.ToUpperInvariant();

    static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    static bool IsDefaultSchema(SqlSchema schema, string s) => schema.Engine == DbEngine.Sqlite || s == "public";

    static SqlTable? Find(SqlSchema schema, string? s, string table) =>
        schema.Tables.FirstOrDefault(t => (s is null ? IsDefaultSchema(schema, t.Schema) : Same(t.Schema, s)) && t.Name == table)
        ?? schema.Tables.FirstOrDefault(t => (s is null || Same(t.Schema, s)) && Same(t.Name, table));

    /// <summary>The statement containing the caret (from its start up to the caret at least) and where it starts.</summary>
    static (int Start, string Text) Statement(string text, int caret)
    {
        var at = SqlText.StatementAt(text, caret);
        if (at is not { } s || caret < s.Start) return (caret, "");
        var end = Math.Max(s.Start + s.Length, caret);
        return (s.Start, text[s.Start..end]);
    }

    /// <summary>Tables after FROM / JOIN / UPDATE / INTO (and commas of a FROM list), with an alias when one follows.</summary>
    static List<Ref> References(string sql, List<SqlToken> tokens)
    {
        List<Ref> refs = [];
        var inFrom = false;
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            var word = t.Kind == SqlTokenKind.Word ? t.Text(sql) : null;
            var starts = word is not null && TableWords.Contains(word) || inFrom && t.Kind == SqlTokenKind.Punct && sql[t.Start] == ',';
            if (word is not null && ClauseWords.Contains(word)) inFrom = false;
            if (word is not null && (SqlText.Is(sql, t, "FROM") || SqlText.Is(sql, t, "JOIN"))) inFrom = true;
            if (!starts || i + 1 >= tokens.Count) continue;
            var j = i + 1;
            if (j < tokens.Count && (SqlText.Is(sql, tokens[j], "ONLY") || SqlText.Is(sql, tokens[j], "LATERAL"))) j++;
            if (j >= tokens.Count || !IsName(sql, tokens[j])) continue;
            string? s = null;
            var name = SqlText.Unquote(tokens[j].Text(sql));
            if (j + 2 < tokens.Count && sql[tokens[j + 1].Start] == '.' && tokens[j + 1].Kind == SqlTokenKind.Punct && IsName(sql, tokens[j + 2]))
            {
                (s, name) = (name, SqlText.Unquote(tokens[j + 2].Text(sql)));
                j += 2;
            }
            if (j + 1 < tokens.Count && sql[tokens[j + 1].Start] == '(' ) continue; // a function call (FROM generate_series(…))
            string? alias = null;
            var k = j + 1;
            if (k < tokens.Count && SqlText.Is(sql, tokens[k], "AS")) k++;
            if (k < tokens.Count && IsName(sql, tokens[k]) && !SqlKeywords.IsKeyword(tokens[k].Text(sql))) alias = SqlText.Unquote(tokens[k].Text(sql));
            refs.Add(new(s, name, alias));
        }
        return refs;
    }

    static bool IsName(string sql, SqlToken t) => t.Kind == SqlTokenKind.QuotedName || t.Kind == SqlTokenKind.Word && !SqlKeywords.IsReserved(t.Text(sql));

    /// <summary>Is the word at <paramref name="offset"/> (statement-relative) where a table name goes: right after FROM / JOIN / UPDATE / INTO / TABLE, or a comma of a FROM list?</summary>
    static (bool TableContext, bool InFrom) Position(string sql, List<SqlToken> tokens, int offset)
    {
        var inFrom = false;
        SqlToken? previous = null;
        foreach (var t in tokens)
        {
            if (t.End > offset) break;
            if (t.Kind == SqlTokenKind.Word)
            {
                var w = t.Text(sql);
                if (ClauseWords.Contains(w)) inFrom = false;
                if (SqlText.Is(sql, t, "FROM") || SqlText.Is(sql, t, "JOIN")) inFrom = true;
            }
            previous = t;
        }
        if (previous is not { } p) return (false, inFrom);
        var table = p.Kind == SqlTokenKind.Word && TableWords.Contains(p.Text(sql)) || inFrom && p.Kind == SqlTokenKind.Punct && sql[p.Start] == ',';
        return (table, inFrom);
    }
}
