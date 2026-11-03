using System.Text;

namespace PostFree.Core.Sql;

public enum SqlTokenKind { Word, QuotedName, String, Number, Punct, Comment }

/// <summary>A token of SQL text: <see cref="Start"/> and <see cref="Length"/> index the source.</summary>
public readonly record struct SqlToken(SqlTokenKind Kind, int Start, int Length)
{
    public int End => Start + Length;
    public string Text(string source) => source.Substring(Start, Length);
}

/// <summary>
/// SQL text handling shared by the editor and the runner: a lexer that knows strings ('' escapes, E'…' backslashes), quoted names
/// ("…", `…`, […]), -- and nested /* */ comments and PostgreSQL dollar quoting ($tag$…$tag$); statement splitting on top-level
/// semicolons (a CREATE TRIGGER body's BEGIN … END stays whole); the statement at the caret; a minimal formatter; identifier quoting.
/// </summary>
public static class SqlText
{
    /// <summary>Every token, comments included (whitespace skipped). An unterminated string or comment runs to the end.</summary>
    public static List<SqlToken> Tokens(string sql)
    {
        List<SqlToken> tokens = [];
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            var start = i;
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '-' && At(sql, i + 1) == '-')
            {
                while (i < sql.Length && sql[i] != '\n') i++;
                tokens.Add(new(SqlTokenKind.Comment, start, i - start));
                continue;
            }
            if (c == '/' && At(sql, i + 1) == '*')
            {
                var depth = 0;
                while (i < sql.Length)
                {
                    if (sql[i] == '/' && At(sql, i + 1) == '*') { depth++; i += 2; }
                    else if (sql[i] == '*' && At(sql, i + 1) == '/') { i += 2; if (--depth == 0) break; }
                    else i++;
                }
                tokens.Add(new(SqlTokenKind.Comment, start, i - start));
                continue;
            }
            if (c == '\'')
            {
                var backslash = start > 0 && sql[start - 1] is 'E' or 'e' && (start < 2 || !IsWordChar(sql[start - 2]));
                if (backslash) start--; // E'…' is one string token
                i = Quoted(sql, i, '\'', backslash);
                if (backslash && tokens.Count > 0 && tokens[^1] is { Kind: SqlTokenKind.Word, Length: 1 } e && e.Start == start) tokens.RemoveAt(tokens.Count - 1);
                tokens.Add(new(SqlTokenKind.String, start, i - start));
                continue;
            }
            if (c is '"' or '`')
            {
                i = Quoted(sql, i, c, false);
                tokens.Add(new(SqlTokenKind.QuotedName, start, i - start));
                continue;
            }
            if (c == '[')
            {
                var close = sql.IndexOf(']', i + 1);
                i = close < 0 ? sql.Length : close + 1;
                tokens.Add(new(SqlTokenKind.QuotedName, start, i - start));
                continue;
            }
            if (c == '$' && DollarTag(sql, i) is { } tag)
            {
                var close = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                i = close < 0 ? sql.Length : close + tag.Length;
                tokens.Add(new(SqlTokenKind.String, start, i - start));
                continue;
            }
            if (char.IsDigit(c) || c == '.' && char.IsDigit(At(sql, i + 1)))
            {
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '.')) i++;
                tokens.Add(new(SqlTokenKind.Number, start, i - start));
                continue;
            }
            if (IsWordStart(c))
            {
                while (i < sql.Length && IsWordChar(sql[i])) i++;
                tokens.Add(new(SqlTokenKind.Word, start, i - start));
                continue;
            }
            i++;
            tokens.Add(new(SqlTokenKind.Punct, start, 1));
        }
        return tokens;
    }

    static char At(string s, int i) => i < s.Length ? s[i] : '\0';

    public static bool IsWordStart(char c) => char.IsLetter(c) || c == '_';

    public static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';

    /// <summary>Index after the closing quote; a doubled quote is an escaped one (and a backslash escapes in E'…').</summary>
    static int Quoted(string s, int i, char quote, bool backslash)
    {
        i++;
        while (i < s.Length)
        {
            if (backslash && s[i] == '\\') { i += 2; continue; }
            if (s[i] == quote)
            {
                if (At(s, i + 1) == quote) { i += 2; continue; }
                return i + 1;
            }
            i++;
        }
        return s.Length;
    }

    /// <summary>"$$" or "$tag$" starting at <paramref name="i"/>, else null ($1 parameters are not tags).</summary>
    static string? DollarTag(string s, int i)
    {
        var j = i + 1;
        while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '_')) j++;
        if (j >= s.Length || s[j] != '$') return null;
        if (j > i + 1 && char.IsDigit(s[i + 1])) return null;
        return s[i..(j + 1)];
    }

    /// <summary>The statements of <paramref name="sql"/> as (start, length), trimmed, comments-only pieces dropped.</summary>
    public static List<(int Start, int Length)> Split(string sql)
    {
        List<(int, int)> result = [];
        var tokens = Tokens(sql);
        var first = -1; // first token of the current statement
        var depth = 0; // BEGIN … END nesting inside CREATE TRIGGER (and BEGIN ATOMIC function bodies)
        var trigger = false;
        for (var t = 0; t < tokens.Count; t++)
        {
            var tok = tokens[t];
            if (tok.Kind == SqlTokenKind.Comment) continue;
            if (first < 0)
            {
                first = t;
                trigger = IsTriggerOrAtomic(sql, tokens, t);
                depth = 0;
            }
            if (trigger && tok.Kind == SqlTokenKind.Word)
            {
                if (Is(sql, tok, "BEGIN") || Is(sql, tok, "CASE")) depth++;
                else if (Is(sql, tok, "END") && depth > 0) depth--;
            }
            if (tok.Kind == SqlTokenKind.Punct && sql[tok.Start] == ';' && depth == 0)
            {
                if (t > first) result.Add((tokens[first].Start, tokens[t - 1].End - tokens[first].Start));
                first = -1;
            }
        }
        if (first >= 0)
        {
            var last = tokens.Count - 1;
            while (last > first && tokens[last].Kind == SqlTokenKind.Comment) last--;
            result.Add((tokens[first].Start, tokens[last].End - tokens[first].Start));
        }
        return result;
    }

    /// <summary>CREATE [OR REPLACE] [TEMP|TEMPORARY] TRIGGER, or a statement with BEGIN ATOMIC (SQL-standard function bodies).</summary>
    static bool IsTriggerOrAtomic(string sql, List<SqlToken> tokens, int t)
    {
        if (!Is(sql, tokens[t], "CREATE")) return false;
        for (var i = t + 1; i < tokens.Count && i < t + 6; i++)
        {
            if (tokens[i].Kind != SqlTokenKind.Word) return false;
            if (Is(sql, tokens[i], "TRIGGER")) return true;
            if (!(Is(sql, tokens[i], "OR") || Is(sql, tokens[i], "REPLACE") || Is(sql, tokens[i], "TEMP") || Is(sql, tokens[i], "TEMPORARY"))) break;
        }
        for (var i = t + 1; i + 1 < tokens.Count; i++)
        {
            if (tokens[i].Kind == SqlTokenKind.Punct && sql[tokens[i].Start] == ';') return false;
            if (Is(sql, tokens[i], "BEGIN") && Is(sql, tokens[i + 1], "ATOMIC")) return true;
        }
        return false;
    }

    public static bool Is(string sql, SqlToken token, string word) =>
        token.Kind == SqlTokenKind.Word && token.Length == word.Length && sql.AsSpan(token.Start, token.Length).Equals(word, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The statement the caret is in; in the blank space between two statements, the one before it (the one just typed). Null when
    /// there is none.
    /// </summary>
    public static (int Start, int Length)? StatementAt(string sql, int caret)
    {
        (int, int)? before = null;
        foreach (var (start, length) in Split(sql))
        {
            if (caret < start) return before ?? (start, length);
            if (caret <= start + length + 1) return (start, length); // +1: right after its semicolon
            before = (start, length);
        }
        return before;
    }

    /// <summary>
    /// DROP, TRUNCATE, or a DELETE / UPDATE with no WHERE at its top level: what "Confirm destructive statements" asks about.
    /// </summary>
    public static bool IsDestructive(string statement)
    {
        var tokens = Tokens(statement).Where(t => t.Kind != SqlTokenKind.Comment).ToList();
        if (tokens.Count == 0) return false;
        var first = tokens[0];
        if (Is(statement, first, "DROP") || Is(statement, first, "TRUNCATE")) return true;
        if (!Is(statement, first, "DELETE") && !Is(statement, first, "UPDATE")) return false;
        var depth = 0;
        foreach (var t in tokens)
        {
            if (t.Kind == SqlTokenKind.Punct) depth += statement[t.Start] == '(' ? 1 : statement[t.Start] == ')' ? -1 : 0;
            else if (depth == 0 && Is(statement, t, "WHERE")) return false;
        }
        return true;
    }

    // ---- Formatting ----

    static readonly string[] BreakBefore =
    [
        "SELECT", "FROM", "WHERE", "GROUP BY", "ORDER BY", "HAVING", "LIMIT", "OFFSET", "UNION", "UNION ALL", "INTERSECT", "EXCEPT",
        "VALUES", "SET", "RETURNING", "JOIN", "INNER JOIN", "LEFT JOIN", "RIGHT JOIN", "FULL JOIN", "CROSS JOIN", "LEFT OUTER JOIN",
        "RIGHT OUTER JOIN", "FULL OUTER JOIN", "WINDOW", "ON CONFLICT", "INSERT INTO", "UPDATE", "DELETE FROM", "WITH",
    ];

    /// <summary>
    /// A minimal formatter: keywords upper-cased, one clause per line (SELECT, FROM, WHERE, JOIN…), AND / OR of a WHERE indented,
    /// whitespace collapsed; strings, quoted names and comments untouched; statements separated by a blank line.
    /// </summary>
    // NOTE: no select-list wrapping or nesting-aware indentation; a full pretty-printer would need a parser per dialect.
    /// <param name="upper">Keywords upper-case (else lower-case).</param>
    public static string Format(string sql, bool upper = true)
    {
        var sb = new StringBuilder(sql.Length + 16);
        foreach (var (start, length) in Split(sql))
        {
            if (sb.Length > 0) sb.Append("\n\n");
            var text = sql.Substring(start, length);
            var tokens = Tokens(text);
            var (parens, skip) = (0, -1); // skip: the other words of a clause that already broke the line ("LEFT JOIN")
            for (var t = 0; t < tokens.Count; t++)
            {
                var tok = tokens[t];
                var s = tok.Text(text);
                if (tok.Kind == SqlTokenKind.Word && SqlKeywords.IsKeyword(s)) s = s.ToUpperInvariant();
                var shown = upper || tok.Kind != SqlTokenKind.Word || !SqlKeywords.IsKeyword(s) ? s : s.ToLowerInvariant();
                var two = t + 1 < tokens.Count && tokens[t + 1].Kind == SqlTokenKind.Word ? s + " " + tokens[t + 1].Text(text).ToUpperInvariant() : null;
                var three = two is not null && t + 2 < tokens.Count && tokens[t + 2].Kind == SqlTokenKind.Word ? two + " " + tokens[t + 2].Text(text).ToUpperInvariant() : null;
                var words = tok.Kind != SqlTokenKind.Word || parens > 0 || t <= skip ? 0
                    : three is not null && BreakBefore.Contains(three) ? 3 : two is not null && BreakBefore.Contains(two) ? 2 : BreakBefore.Contains(s) ? 1 : 0;
                var clause = words > 0;
                if (clause) skip = t + words - 1;
                var logic = tok.Kind == SqlTokenKind.Word && parens == 0 && s is "AND" or "OR" && !IsBetweenAnd(text, tokens, t);
                if (sb.Length > 0 && sb[^1] != '\n')
                {
                    if (clause && t > 0) sb.Append('\n');
                    else if (logic) sb.Append("\n  ");
                    else if (NeedsSpace(text, tokens, t)) sb.Append(' ');
                }
                sb.Append(shown);
                if (tok.Kind == SqlTokenKind.Comment && s.StartsWith("--", StringComparison.Ordinal)) sb.Append('\n');
                if (tok.Kind == SqlTokenKind.Punct) parens += s == "(" ? 1 : s == ")" ? -1 : 0;
            }
            sb.Append(';');
        }
        return sb.ToString();
    }

    static bool IsBetweenAnd(string text, List<SqlToken> tokens, int t)
    {
        for (var i = t - 1; i >= 0 && i >= t - 4; i--)
            if (Is(text, tokens[i], "BETWEEN")) return true;
        return false;
    }

    static bool NeedsSpace(string text, List<SqlToken> tokens, int t)
    {
        if (t == 0) return false;
        var prev = tokens[t - 1];
        var cur = tokens[t];
        var p = text[prev.Start];
        var c = text[cur.Start];
        if (cur.Kind == SqlTokenKind.Punct && c is ',' or ')' or ';' or '.' or ':' or '[' or ']') return false;
        if (prev.Kind == SqlTokenKind.Punct && p is '(' or '.' or ':' or '[') return false;
        if (cur.Kind == SqlTokenKind.Punct && c == '(' && prev.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName && !SqlKeywords.IsKeyword(prev.Text(text))) return false;
        return true;
    }

    // ---- Identifiers ----

    /// <summary>PostgreSQL: a name that folds to itself (lower case, no specials, not reserved) stays bare; others are double-quoted.</summary>
    public static string QuotePostgres(string name) =>
        name.Length > 0 && (char.IsAsciiLetterLower(name[0]) || name[0] == '_') && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '$')
            && !SqlKeywords.IsReserved(name) ? name : "\"" + name.Replace("\"", "\"\"") + "\"";

    /// <summary>SQLite: bare when a plain identifier that isn't reserved, else double-quoted.</summary>
    public static string QuoteSqlite(string name) =>
        name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_') && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            && !SqlKeywords.IsReserved(name) ? name : "\"" + name.Replace("\"", "\"\"") + "\"";

    /// <summary>A quoted name's text ("My ""T""" → My "T"); a bare word as-is.</summary>
    public static string Unquote(string token) => token.Length >= 2 && token[0] is '"' or '`' or '[' ? token[1..^1].Replace("\"\"", "\"") : token;

    /// <summary>A literal for previews of generated SQL (the statements themselves run with parameters).</summary>
    public static string Literal(object? value) => value switch
    {
        null or DBNull => "NULL",
        bool b => b ? "TRUE" : "FALSE",
        sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal => SqlEngines.S(value),
        byte[] bytes => "'\\x" + Convert.ToHexString(bytes).ToLowerInvariant() + "'",
        DateTime d => "'" + d.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", System.Globalization.CultureInfo.InvariantCulture) + "'",
        _ => "'" + SqlEngines.S(value).Replace("'", "''") + "'",
    };
}

/// <summary>SQL keywords for highlighting-independent tasks: completion, the formatter, quoting.</summary>
public static class SqlKeywords
{
    /// <summary>Common keywords of PostgreSQL and SQLite, offered by autocomplete.</summary>
    public static readonly string[] All =
    [
        "SELECT", "FROM", "WHERE", "AND", "OR", "NOT", "NULL", "IS", "IN", "LIKE", "ILIKE", "BETWEEN", "EXISTS", "AS", "ON", "USING",
        "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "NATURAL", "GROUP", "BY", "ORDER", "HAVING", "LIMIT", "OFFSET",
        "ASC", "DESC", "NULLS", "FIRST", "LAST", "DISTINCT", "ALL", "UNION", "INTERSECT", "EXCEPT", "CASE", "WHEN", "THEN", "ELSE",
        "END", "INSERT", "INTO", "VALUES", "DEFAULT", "UPDATE", "SET", "DELETE", "RETURNING", "WITH", "RECURSIVE", "CREATE", "ALTER",
        "DROP", "TABLE", "VIEW", "MATERIALIZED", "INDEX", "UNIQUE", "PRIMARY", "KEY", "FOREIGN", "REFERENCES", "CONSTRAINT", "CHECK",
        "SCHEMA", "SEQUENCE", "FUNCTION", "TRIGGER", "TYPE", "IF", "CASCADE", "RESTRICT", "BEGIN", "COMMIT", "ROLLBACK", "TRANSACTION",
        "EXPLAIN", "ANALYZE", "VACUUM", "TRUNCATE", "GRANT", "REVOKE", "TRUE", "FALSE", "CAST", "OVER", "PARTITION", "WINDOW", "FILTER",
        "LATERAL", "CONFLICT", "DO", "NOTHING", "REPLACE", "TEMP", "TEMPORARY", "COLUMN", "ADD", "RENAME", "TO", "PRAGMA", "WITHOUT",
        "ROWID", "AUTOINCREMENT", "SERIAL", "GENERATED", "ALWAYS", "IDENTITY", "COLLATE", "ESCAPE", "ANY", "SOME", "FETCH", "NEXT", "ROWS",
        "ONLY", "FOR", "SHOW", "COPY", "LOCK",
    ];

    static readonly HashSet<string> Set = new(All, StringComparer.OrdinalIgnoreCase);

    /// <summary>Words that can't be bare identifiers in either dialect (subset that matters for quoting).</summary>
    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "all", "and", "any", "as", "asc", "between", "both", "case", "cast", "check", "collate", "column", "constraint", "create", "cross",
        "default", "delete", "desc", "distinct", "do", "drop", "else", "end", "except", "exists", "false", "fetch", "for", "foreign", "from",
        "full", "grant", "group", "having", "in", "index", "inner", "insert", "intersect", "into", "is", "join", "left", "like", "limit",
        "natural", "not", "null", "offset", "on", "only", "or", "order", "outer", "primary", "references", "returning", "right", "select",
        "set", "some", "table", "then", "to", "true", "union", "unique", "update", "user", "using", "values", "when", "where", "window", "with",
    };

    public static bool IsKeyword(string word) => Set.Contains(word);

    public static bool IsReserved(string word) => Reserved.Contains(word);

    /// <summary>Built-in functions offered by autocomplete (beside the database's own).</summary>
    public static readonly string[] Functions =
    [
        "count", "sum", "avg", "min", "max", "coalesce", "nullif", "greatest", "least", "lower", "upper", "length", "substring", "substr",
        "trim", "ltrim", "rtrim", "replace", "concat", "abs", "round", "floor", "ceil", "now", "current_date", "current_timestamp",
        "date_trunc", "extract", "to_char", "to_date", "to_timestamp", "string_agg", "array_agg", "json_agg", "jsonb_agg",
        "json_build_object", "jsonb_build_object", "row_number", "rank", "dense_rank", "lag", "lead", "random", "gen_random_uuid",
        "datetime", "date", "time", "strftime", "julianday", "ifnull", "instr", "printf", "group_concat", "total", "typeof", "json_extract",
    ];
}
