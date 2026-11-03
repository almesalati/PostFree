using PostFree.Core.Scripting;

namespace PostFree.Core.Sql;

/// <summary>
/// Schema-aware SQL autocomplete. A small hand-written parser over <see cref="SqlText.Tokens"/> splits the statement at the caret into
/// query scopes (the statement, each subquery, each CTE body) and finds each scope's sources: tables and views (schema-qualified,
/// quoted, with or without AS aliases), CTEs (columns from <c>WITH x(a, b)</c> or from the body's select list) and derived tables
/// <c>(SELECT …) AS sub</c> (the subquery's output columns). The innermost scope at the caret, plus the outer scopes for correlated
/// references, decides what is offered: after <c>alias.</c> that source's columns, after <c>schema.</c> its tables, after FROM / JOIN /
/// UPDATE / INTO the CTEs, tables and views, inside <c>INSERT INTO t (…)</c> t's columns, elsewhere the scope's columns, aliases,
/// functions and keywords. Pure: runs on the pool.
/// </summary>
// NOTE: a scanner, not a grammar. A select-list item's output name is its alias or its last name (a.*, * expand); an expression with no
// alias has none. Not sources: FROM-clause functions (generate_series(…) AS g(n)), parenthesized joins, trigger NEW / OLD, ON CONFLICT's
// EXCLUDED and the RETURNING list of a data-modifying CTE. Outer-scope columns are offered through their alias only. A per-dialect
// parser would cover these.
public static class SqlCompletions
{
    const int MaxItems = 200;

    static readonly HashSet<string> TableWords = new(StringComparer.OrdinalIgnoreCase) { "FROM", "JOIN", "UPDATE", "INTO", "TABLE" };

    /// <summary>Keywords that end a FROM list (after them a comma separates something else).</summary>
    static readonly HashSet<string> ClauseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "WHERE", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "UNION", "INTERSECT", "EXCEPT", "ON", "USING", "SET", "VALUES",
        "RETURNING", "WINDOW", "FETCH", "FOR",
    };

    /// <summary>Keywords that end a select list (beside the table words).</summary>
    static readonly HashSet<string> SelectEnds = new(StringComparer.OrdinalIgnoreCase)
    {
        "WHERE", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "UNION", "INTERSECT", "EXCEPT", "WINDOW", "FETCH", "FOR",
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

        // The statement around the caret, parsed into scopes.
        var (stmtStart, stmtText) = Statement(text, caret);
        var tokens = SqlText.Tokens(stmtText).Where(t => t.Kind != SqlTokenKind.Comment).ToList();
        var at = caret - stmtStart;
        if (tokens.Exists(t => t.Kind == SqlTokenKind.String && t.Start < at && t.End > at)) return CompletionResult.Empty; // in a string literal
        var p = new Parser(schema, stmtText, tokens);
        var offset = before - stmtStart;
        var scope = p.ScopeAt(offset);
        var (tableContext, inUsing) = p.Position(scope, offset);

        List<(CompletionItem Item, int Group)> items = [];
        void Add(string label, CompletionKind kind, string insert, int group, string? signature = null, string? doc = null, int? caretAt = null) =>
            items.Add((new CompletionItem(label, kind, insert, caretAt ?? insert.Length, signature, doc), group));

        if (qualifier is not null)
        {
            var src = p.Resolve(scope, qualifier);
            var cols = src is null ? [] : p.Columns(src, 0);
            if (cols.Count > 0)
                foreach (var c in cols) Add(c.Name, CompletionKind.Column, quote(c.Name), 0, c.Type, $"{src!.Label}.{c.Name}");
            else if (schema.Schemas.FirstOrDefault(s => Same(s, qualifier)) is { } schemaName)
            {
                foreach (var t in schema.Tables.Where(t => Same(t.Schema, schemaName)))
                    Add(t.Name, CompletionKind.Table, quote(t.Name), 0, t.IsView ? "view" : "table", $"{t.Schema}.{t.Name}");
                foreach (var f in schema.Functions.Where(f => Same(f.Schema, schemaName)).DistinctBy(f => f.Name))
                    Add(f.Name, CompletionKind.Function, quote(f.Name) + "()", 1, $"{f.Name}({f.Arguments})", null, quote(f.Name).Length + 1);
            }
            else if (Find(schema, null, qualifier) is { } table)
                foreach (var c in table.Columns) Add(c.Name, CompletionKind.Column, quote(c.Name), 0, c.Type, $"{table.Name}.{c.Name}");
        }
        else if (p.ColumnListAt(offset) is { } target)
        {
            // INSERT INTO t (a, |): only the target's columns.
            foreach (var c in p.Columns(target, 0)) Add(c.Name, CompletionKind.Column, quote(c.Name), 0, c.Type, $"{target.Label}.{c.Name}");
        }
        else if (tableContext)
        {
            foreach (var cte in p.VisibleCtes(scope)) Add(cte.Name, CompletionKind.Table, quote(cte.Name), 0, "cte");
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
            // The scope's columns; with several sources, a column comes qualified by its alias when another source has the same name
            // (never inside JOIN … USING (…), which takes bare names).
            var resolved = scope.Sources.Select(s => (Source: s, Columns: p.Columns(s, 0))).ToList();
            Dictionary<string, int> counts = new(StringComparer.OrdinalIgnoreCase);
            foreach (var (_, cols) in resolved)
                foreach (var name in cols.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase))
                    counts[name] = counts.GetValueOrDefault(name) + 1;
            foreach (var (s, cols) in resolved)
                foreach (var c in cols)
                {
                    var insert = !inUsing && s.Label.Length > 0 && counts[c.Name] > 1 ? quote(s.Label) + "." + quote(c.Name) : quote(c.Name);
                    Add(c.Name, CompletionKind.Column, insert, 0, c.Type, $"{(s.Label.Length > 0 ? s.Label : "subquery")}.{c.Name}");
                }
            for (var sc = scope; sc is not null; sc = sc.Parent)
                foreach (var s in sc.Sources.Where(s => s.Label.Length > 0))
                    Add(s.Label, CompletionKind.Table, quote(s.Label), 1, s.Body is not null ? "subquery" : s.Alias is null ? "table" : $"alias of {s.Name}");
            foreach (var f in schema.Functions.DistinctBy(f => f.Name))
                Add(f.Name, CompletionKind.Function, quote(f.Name) + "()", 2, $"{f.Schema}.{f.Name}({f.Arguments})", null, quote(f.Name).Length + 1);
            foreach (var f in SqlKeywords.Functions) Add(f, CompletionKind.Function, Case(f, prefix) + "()", 2, null, "built-in", f.Length + 1);
            foreach (var k in SqlKeywords.All) Add(k, CompletionKind.Keyword, Case(k, prefix), 3);
            if (scope.Sources.Count == 0)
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

    static bool IsName(string sql, SqlToken t) => t.Kind == SqlTokenKind.QuotedName || t.Kind == SqlTokenKind.Word && !SqlKeywords.IsReserved(t.Text(sql));

    readonly record struct Col(string Name, string? Type);

    /// <summary>A FROM-list entry: a table or view (or a CTE, by name), or a derived table (<see cref="Body"/>).</summary>
    sealed record Source(string? Schema, string Name, string? Alias, Scope Owner, Scope? Body, List<string>? ColumnAliases)
    {
        public string Label => Alias ?? Name;
    }

    sealed record Cte(string Name, List<string>? Columns, Scope? Body);

    /// <summary>A query level: tokens [Start, End), characters [From, To]; the select list is tokens [SelectStart, SelectEnd).</summary>
    sealed class Scope(Scope? parent, int start, int end, int from, int to)
    {
        public Scope? Parent { get; } = parent;
        public int Start { get; } = start;
        public int End { get; } = end;
        public int From { get; } = from;
        public int To { get; } = to;
        public List<Source> Sources { get; } = [];
        public List<Cte> Ctes { get; } = [];
        public bool Recursive { get; set; }
        public bool Delete { get; set; }
        public int SelectStart { get; set; } = -1;
        public int SelectEnd { get; set; } = -1;
    }

    /// <summary>One pass over the statement's tokens (comments dropped) building the scope tree; columns resolve lazily.</summary>
    sealed class Parser
    {
        readonly SqlSchema _schema;
        readonly string _sql;
        readonly List<SqlToken> _t;
        readonly int[] _match; // for a "(" the index of its ")" (the token count when unclosed)
        readonly List<Scope> _scopes = [];
        readonly List<(int Open, int Close, Source Target)> _columnLists = [];

        public Parser(SqlSchema schema, string sql, List<SqlToken> tokens)
        {
            (_schema, _sql, _t) = (schema, sql, tokens);
            _match = new int[tokens.Count];
            Stack<int> open = new();
            for (var i = 0; i < tokens.Count; i++)
                if (P(i, '(')) open.Push(i);
                else if (P(i, ')') && open.Count > 0) _match[open.Pop()] = i;
            while (open.Count > 0) _match[open.Pop()] = tokens.Count;
            var root = new Scope(null, 0, tokens.Count, 0, int.MaxValue);
            _scopes.Add(root);
            Parse(root);
        }

        bool P(int i, char c) => (uint)i < (uint)_t.Count && _t[i].Kind == SqlTokenKind.Punct && _sql[_t[i].Start] == c;
        bool W(int i, string word) => (uint)i < (uint)_t.Count && SqlText.Is(_sql, _t[i], word);
        bool Name(int i) => i < _t.Count && IsName(_sql, _t[i]);
        string Text(int i) => SqlText.Unquote(_t[i].Text(_sql));
        bool QueryAt(int i) => W(i, "SELECT") || W(i, "WITH") || W(i, "VALUES");

        /// <summary>The innermost scope whose text holds <paramref name="offset"/> (children are created after their parents).</summary>
        public Scope ScopeAt(int offset) => _scopes.FindLast(s => s.From <= offset && offset <= s.To) ?? _scopes[0];

        public Source? ColumnListAt(int offset)
        {
            foreach (var (open, close, target) in _columnLists)
                if (_t[open].End <= offset && (close >= _t.Count || offset <= _t[close].Start)) return target;
            return null;
        }

        void Parse(Scope scope)
        {
            var i = scope.Start;
            if (W(i, "WITH")) i = With(scope, i + 1);
            scope.Delete = W(i, "DELETE");
            var (depth, inFrom) = (0, false);
            while (i < scope.End)
            {
                if (P(i, '('))
                {
                    if (QueryAt(i + 1)) { i = Sub(scope, i).Next; continue; }
                    depth++;
                }
                else if (P(i, ')')) depth = Math.Max(0, depth - 1);
                else if (depth == 0 && _t[i].Kind == SqlTokenKind.Word)
                {
                    var word = _t[i].Text(_sql);
                    if (W(i, "SELECT") && scope.SelectStart < 0) { scope.SelectStart = i + 1; i++; continue; }
                    var from = W(i, "FROM") || W(i, "JOIN") || scope.Delete && W(i, "USING");
                    if (from || TableWords.Contains(word))
                    {
                        EndSelect(scope, i);
                        inFrom = from;
                        i = FromItem(scope, i + 1, W(i, "INTO"));
                        continue;
                    }
                    if (SelectEnds.Contains(word)) EndSelect(scope, i);
                    if (ClauseWords.Contains(word)) inFrom = false;
                }
                else if (depth == 0 && inFrom && P(i, ',')) { i = FromItem(scope, i + 1, false); continue; }
                i++;
            }
            EndSelect(scope, scope.End);
        }

        static void EndSelect(Scope scope, int i)
        {
            if (scope.SelectStart >= 0 && scope.SelectEnd < 0) scope.SelectEnd = i;
        }

        /// <summary>A subquery or CTE body at the "(" <paramref name="open"/>; returns it and the index after its ")".</summary>
        (Scope Scope, int Next) Sub(Scope parent, int open)
        {
            var close = Math.Min(_match[open], parent.End);
            var sub = new Scope(parent, open + 1, close, _t[open].End, close < _t.Count ? _t[close].Start : int.MaxValue);
            _scopes.Add(sub);
            Parse(sub);
            return (sub, close + 1);
        }

        /// <summary>WITH [RECURSIVE] name [(cols)] AS [[NOT] MATERIALIZED] (body) [, …]; returns the index of the main statement.</summary>
        int With(Scope scope, int i)
        {
            if (W(i, "RECURSIVE")) { scope.Recursive = true; i++; }
            while (Name(i))
            {
                var name = Text(i);
                var k = i + 1;
                var cols = ColumnNames(ref k);
                if (W(k, "AS")) k++;
                if (W(k, "NOT")) k++;
                if (W(k, "MATERIALIZED")) k++;
                Scope? body = null;
                if (P(k, '(')) (body, k) = Sub(scope, k);
                scope.Ctes.Add(new(name, cols, body));
                i = k;
                if (body is null || !P(i, ',')) break;
                i++;
            }
            return i;
        }

        /// <summary>The FROM-list entry at <paramref name="j"/>, if any; returns where the main loop goes on.</summary>
        int FromItem(Scope scope, int j, bool into)
        {
            if (W(j, "ONLY") || W(j, "LATERAL")) j++;
            if (P(j, '('))
            {
                if (!QueryAt(j + 1)) return j; // ( a JOIN b ): the main loop walks it
                var (sub, k) = Sub(scope, j);
                var alias = Alias(ref k);
                var aliases = alias is null ? null : ColumnNames(ref k);
                scope.Sources.Add(new(null, alias ?? "", alias, scope, sub, aliases));
                return k;
            }
            if (!Name(j)) return j;
            string? schemaName = null;
            var name = Text(j);
            if (P(j + 1, '.') && Name(j + 2))
            {
                (schemaName, name) = (name, Text(j + 2));
                j += 2;
            }
            var next = j + 1;
            if (P(next, '(') && !into) return next; // a function: FROM generate_series(…)
            var a = into ? null : Alias(ref next);
            if (into && W(next, "AS")) { next++; if (Name(next)) a = Text(next++); }
            var src = new Source(schemaName, name, a, scope, null, into || a is null ? null : ColumnNames(ref next));
            scope.Sources.Add(src);
            if (into && P(next, '(') && !QueryAt(next + 1)) _columnLists.Add((next, _match[next], src));
            return next;
        }

        /// <summary>[AS] name: with AS any name, without it a word that isn't a keyword.</summary>
        string? Alias(ref int k)
        {
            var asWord = W(k, "AS");
            var at = asWord ? k + 1 : k;
            if (!Name(at) || !asWord && SqlKeywords.IsKeyword(_t[at].Text(_sql))) return null;
            k = at + 1;
            return Text(at);
        }

        /// <summary>A parenthesized name list at <paramref name="k"/> ("(a, b)"), moving past it; null when there is none.</summary>
        List<string>? ColumnNames(ref int k)
        {
            if (!P(k, '(')) return null;
            List<string> names = [];
            var close = _match[k];
            for (var i = k + 1; i < close; i++)
                if (Name(i) && (P(i + 1, ',') || i + 1 == close)) names.Add(Text(i));
            k = close + 1;
            return names;
        }

        /// <summary>The source <paramref name="name"/> stands for (an alias, or an unaliased table's name), innermost scope first.</summary>
        public Source? Resolve(Scope scope, string name)
        {
            for (var s = scope; s is not null; s = s.Parent)
                foreach (var src in s.Sources)
                    if (Same(src.Alias, name) || src.Alias is null && Same(src.Name, name)) return src;
            return null;
        }

        /// <summary>CTEs visible from <paramref name="from"/>: a body sees the CTEs before it (all of them under WITH RECURSIVE).</summary>
        public IEnumerable<Cte> VisibleCtes(Scope from)
        {
            Scope? child = null;
            for (var s = from; s is not null; child = s, s = s.Parent)
            {
                var limit = s.Ctes.Count;
                if (child is not null && s.Ctes.FindIndex(c => c.Body == child) is var k and >= 0) limit = s.Recursive ? s.Ctes.Count : k;
                for (var i = 0; i < limit; i++) yield return s.Ctes[i];
            }
        }

        /// <summary>A source's columns: its column aliases, a derived table's or CTE's output, or the schema's table.</summary>
        public List<Col> Columns(Source s, int depth)
        {
            if (depth > 8) return []; // a CTE selecting * from itself
            if (s.ColumnAliases is { Count: > 0 } aliases) return [.. aliases.Select(n => new Col(n, null))];
            if (s.Body is { } body) return Output(body, depth + 1);
            if (s.Schema is null && VisibleCtes(s.Owner).FirstOrDefault(c => Same(c.Name, s.Name)) is { } cte)
                return cte.Columns is { Count: > 0 } c ? [.. c.Select(n => new Col(n, null))] : cte.Body is { } b ? Output(b, depth + 1) : [];
            return Find(_schema, s.Schema, s.Name) is { } t ? [.. t.Columns.Select(c => new Col(c.Name, c.Type))] : [];
        }

        /// <summary>The output columns of a query: its (first) select list's items by alias or last name, stars expanded.</summary>
        List<Col> Output(Scope scope, int depth)
        {
            List<Col> cols = [];
            if (scope.SelectStart < 0 || depth > 8) return cols;
            var (i, end) = (scope.SelectStart, scope.SelectEnd);
            if (W(i, "DISTINCT") || W(i, "ALL"))
            {
                i++;
                if (W(i, "ON") && P(i + 1, '(')) i = _match[i + 1] + 1;
            }
            var a = i;
            while (true)
            {
                if (i >= end || P(i, ','))
                {
                    Item(scope, a, Math.Min(i, end), cols, depth);
                    if (i >= end) return cols;
                    a = ++i;
                    continue;
                }
                i = P(i, '(') ? _match[i] + 1 : i + 1;
            }
        }

        void Item(Scope scope, int a, int b, List<Col> cols, int depth)
        {
            if (b <= a) return;
            var last = b - 1;
            if (P(last, '*'))
            {
                if (last - 2 >= a && P(last - 1, '.'))
                {
                    if (Resolve(scope, Text(last - 2)) is { } s) cols.AddRange(Columns(s, depth));
                }
                else foreach (var s in scope.Sources) cols.AddRange(Columns(s, depth));
                return;
            }
            if (!Name(last)) return;
            var prev = last - 1;
            // col, t.col, expr AS alias, expr alias (after a ")", a literal, a name or END)
            if (last == a || P(prev, '.') || W(prev, "AS") || P(prev, ')') || W(prev, "END")
                || _t[prev].Kind is SqlTokenKind.Number or SqlTokenKind.String or SqlTokenKind.QuotedName || Name(prev) && !SqlKeywords.IsKeyword(_t[prev].Text(_sql)))
                cols.Add(new(Text(last), null));
        }

        /// <summary>
        /// Is <paramref name="offset"/> where a table name goes (right after FROM / JOIN / UPDATE / INTO / TABLE, or a comma of a FROM
        /// list, at the scope's own level), and is it inside JOIN … USING (…)?
        /// </summary>
        public (bool Table, bool Using) Position(Scope scope, int offset)
        {
            var (inFrom, prev) = (false, -1);
            List<int> open = []; // "(" not yet closed before the offset
            for (var i = scope.Start; i < scope.End && _t[i].End <= offset; i++)
            {
                if (P(i, '(') && QueryAt(i + 1) && _match[i] < scope.End) { prev = i = _match[i]; continue; } // a whole subquery
                if (P(i, '(')) open.Add(i);
                else if (P(i, ')') && open.Count > 0) open.RemoveAt(open.Count - 1);
                else if (open.Count == 0 && _t[i].Kind == SqlTokenKind.Word)
                {
                    if (W(i, "FROM") || W(i, "JOIN") || scope.Delete && W(i, "USING")) inFrom = true;
                    else if (ClauseWords.Contains(_t[i].Text(_sql))) inFrom = false;
                }
                prev = i;
            }
            var inUsing = open.Count > 0 && W(open[^1] - 1, "USING") && !scope.Delete;
            if (prev < 0 || open.Count > 0) return (false, inUsing);
            var table = _t[prev].Kind == SqlTokenKind.Word && (TableWords.Contains(_t[prev].Text(_sql)) || scope.Delete && W(prev, "USING"))
                || inFrom && P(prev, ',');
            return (table, false);
        }
    }
}
