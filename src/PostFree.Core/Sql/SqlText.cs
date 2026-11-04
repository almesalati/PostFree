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
/// semicolons (a CREATE TRIGGER body's BEGIN … END stays whole); the statement at the caret; a formatter; identifier quoting.
/// </summary>
public static partial class SqlText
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
    public static (int Start, int Length)? StatementAt(string sql, int caret) => StatementAt(Split(sql), caret);

    /// <summary>The statement at the caret among <paramref name="statements"/> (<see cref="Split"/>'s result).</summary>
    public static (int Start, int Length)? StatementAt(List<(int Start, int Length)> statements, int caret)
    {
        (int, int)? before = null;
        foreach (var (start, length) in statements)
        {
            if (caret < start) return before ?? (start, length);
            if (caret <= start + length + 1) return (start, length); // +1: right after its semicolon
            before = (start, length);
        }
        return before;
    }

    /// <summary>
    /// What to underline for an error in <paramref name="statement"/>: the token at <paramref name="position"/> (a <c>{{prompt}}</c>
    /// whole), or the whole statement when the server didn't say where.
    /// </summary>
    public static (int Start, int Length) ErrorSpan(string statement, int? position)
    {
        if (position is not int at || at < 0 || at >= statement.Length) return (0, statement.Length);
        if (statement.AsSpan(at).StartsWith("{{") && statement.IndexOf("}}", at, StringComparison.Ordinal) is var close and > 0) return (at, close + 2 - at);
        foreach (var t in Tokens(statement))
            if (t.Start <= at && at < t.End) return (t.Start, t.Length);
        return (at, 1);
    }

    /// <summary>
    /// Where a SQLite error points in <paramref name="statement"/> (SQLite gives no offset): the token its message quotes after
    /// "near", or the missing table, column or function, found as a whole word; null when the message names nothing.
    /// </summary>
    // NOTE: the first whole-word match wins, so a name that also appears earlier (in a comment, a string) points there.
    public static int? SqlitePosition(string message, string statement)
    {
        if (SqliteErrorRegex().Match(message) is not { Success: true } m) return null;
        var name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
        for (var at = statement.IndexOf(name, StringComparison.OrdinalIgnoreCase); at >= 0; at = statement.IndexOf(name, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = at + name.Length;
            var wordy = IsWordChar(name[0]);
            if (!wordy || (at == 0 || !IsWordChar(statement[at - 1])) && (end >= statement.Length || !IsWordChar(statement[end]))) return at;
        }
        return null;
    }

    [System.Text.RegularExpressions.GeneratedRegex("""near "([^"]+)"|no such (?:table|column|function): ([\w.$]+)""")]
    private static partial System.Text.RegularExpressions.Regex SqliteErrorRegex();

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

    static readonly HashSet<string> BreakBefore = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "GROUP BY", "ORDER BY", "HAVING", "LIMIT", "OFFSET", "UNION", "UNION ALL", "INTERSECT", "EXCEPT",
        "VALUES", "SET", "RETURNING", "JOIN", "INNER JOIN", "LEFT JOIN", "RIGHT JOIN", "FULL JOIN", "CROSS JOIN", "NATURAL JOIN",
        "LEFT OUTER JOIN", "RIGHT OUTER JOIN", "FULL OUTER JOIN", "WINDOW", "ON CONFLICT", "INSERT INTO", "UPDATE", "DELETE FROM", "WITH",
    };

    /// <summary>
    /// Pretty-prints SQL: one clause per line (SELECT, FROM, JOIN … ON, WHERE…), the AND / OR of WHERE, HAVING and ON on lines of
    /// their own, subqueries and CTE bodies indented inside their parentheses, a select list on one line when it fits in 80 columns
    /// (else one item per line), CASE with WHEN / ELSE indented and END under it. Strings, dollar-quoted bodies, quoted names and
    /// comments are kept byte for byte. Statements end with a semicolon, a blank line apart. Formatting formatted SQL changes nothing.
    /// </summary>
    // NOTE: token-driven, not a grammar: comma lists other than the select list (GROUP BY, VALUES, SET, column definitions) stay on one
    // line, and a comment keeps its place among the tokens, not its line. A per-dialect parser would lift both.
    /// <param name="upper">Keywords upper-case (true), lower-case (false) or as typed (null).</param>
    public static string Format(string sql, bool? upper = true) => new Formatter(sql, upper).Run();

    /// <summary>Writes the tokens with line breaks and indentation decided by a walk over the statement's nesting.</summary>
    sealed class Formatter(string sql, bool? upper)
    {
        const int Width = 80;
        readonly List<SqlToken> _t = Tokens(sql);
        readonly StringBuilder _sb = new(sql.Length + sql.Length / 4 + 16);
        readonly List<int> _cases = []; // the line indent of each open CASE
        int[] _match = []; // for a "(" the index of its ")" (the statement's end when unclosed)
        int _lineBegin;
        bool _atLineStart = true;

        public string Run()
        {
            _match = new int[_t.Count];
            var next = 0; // the first token not written yet
            foreach (var (start, length) in Split(sql))
            {
                var first = next;
                while (_t[first].Start < start) first++;
                var end = first;
                while (end < _t.Count && _t[end].End <= start + length) end++;
                Separate();
                Comments(next, first); // the comments before the statement
                Match(first, end);
                Block(first, end, 0);
                if (_atLineStart) _sb.Length = _lineBegin;
                _sb.Append(';');
                _atLineStart = false;
                next = end;
            }
            if (_t.Skip(next).Any(t => t.Kind == SqlTokenKind.Comment))
            {
                Separate();
                Comments(next, _t.Count);
            }
            TrimEnd();
            return _sb.ToString();
        }

        void TrimEnd()
        {
            if (_atLineStart) _sb.Length = _lineBegin;
            while (_sb.Length > 0 && _sb[^1] == '\n') _sb.Length--;
        }

        void Separate()
        {
            if (_sb.Length == 0) return;
            TrimEnd();
            _sb.Append("\n\n");
            (_lineBegin, _atLineStart) = (_sb.Length, true);
        }

        void Comments(int from, int to)
        {
            for (var i = from; i < to; i++)
                if (_t[i].Kind == SqlTokenKind.Comment) Token(i);
        }

        void Match(int from, int to)
        {
            Stack<int> open = new();
            for (var i = from; i < to; i++)
                if (P(i, '(')) open.Push(i);
                else if (P(i, ')') && open.Count > 0) _match[open.Pop()] = i;
            while (open.Count > 0) _match[open.Pop()] = to;
        }

        bool P(int i, char c) => (uint)i < (uint)_t.Count && _t[i].Kind == SqlTokenKind.Punct && sql[_t[i].Start] == c;
        bool W(int i, string word) => (uint)i < (uint)_t.Count && Is(sql, _t[i], word);
        bool LineComment(int i) => _t[i].Kind == SqlTokenKind.Comment && sql[_t[i].Start] == '-';

        /// <summary>A query starts at <paramref name="i"/> (comments skipped): the parenthesis it follows holds a subquery.</summary>
        bool IsQuery(int i, int to)
        {
            while (i < to && _t[i].Kind == SqlTokenKind.Comment) i++;
            return i < to && (W(i, "SELECT") || W(i, "WITH") || W(i, "VALUES"));
        }

        /// <summary>A statement or (sub)query: clauses start lines at <paramref name="indent"/>, their AND / OR one deeper.</summary>
        void Block(int from, int to, int indent)
        {
            var caseBase = _cases.Count;
            var clause = "";
            for (var i = from; i < to;)
            {
                if (P(i, '(')) { i = Paren(i, to); continue; }
                var top = _cases.Count == caseBase; // not inside a CASE of this block
                if (top && _t[i].Kind == SqlTokenKind.Word)
                {
                    if (ClauseLength(i, to) is var n and > 0)
                    {
                        Newline(indent);
                        clause = string.Join(' ', Enumerable.Range(i, n).Select(k => _t[k].Text(sql).ToUpperInvariant()));
                        for (var k = 0; k < n; k++) Emit(i + k);
                        i += n;
                        if (clause == "SELECT") i = SelectList(i, to, indent);
                        continue;
                    }
                    if ((W(i, "AND") || W(i, "OR")) && (clause is "WHERE" or "HAVING" || clause.EndsWith("JOIN", StringComparison.Ordinal)) && !IsBetweenAnd(i))
                    {
                        Newline(indent + 1);
                        Emit(i++);
                        continue;
                    }
                }
                if (top && clause == "WITH" && P(i, ','))
                {
                    Emit(i++);
                    Newline(indent);
                    continue;
                }
                Token(i++);
            }
            _cases.RemoveRange(caseBase, _cases.Count - caseBase);
        }

        /// <summary>A parenthesis: a subquery goes on its own lines, one level deeper; anything else stays inline.</summary>
        int Paren(int i, int to)
        {
            var close = Math.Min(_match[i], to);
            var query = IsQuery(i + 1, close);
            var indent = LineIndent();
            Emit(i);
            if (query) Block(i + 1, close, indent + 1);
            else Inline(i + 1, close);
            if (close >= to) return to;
            if (query) Newline(indent);
            Emit(close);
            return close + 1;
        }

        void Inline(int from, int to)
        {
            for (var i = from; i < to;)
                if (P(i, '(') && IsQuery(i + 1, Math.Min(_match[i], to))) i = Paren(i, to);
                else Token(i++);
        }

        /// <summary>The items after SELECT up to the next clause: on the SELECT line when short, else one per line.</summary>
        int SelectList(int i, int to, int indent)
        {
            if (W(i, "DISTINCT") || W(i, "ALL"))
            {
                Emit(i++);
                if (W(i, "ON") && P(i + 1, '(')) { Emit(i++); i = Paren(i, to); }
            }
            List<(int From, int To)> items = [];
            var (a, j, multi) = (i, i, false);
            while (j < to)
            {
                if (_t[j].Kind == SqlTokenKind.Word && (ClauseLength(j, to) > 0 || W(j, "INTO"))) break;
                if (P(j, ',')) { items.Add((a, j)); a = ++j; continue; }
                if (P(j, '('))
                {
                    var close = Math.Min(_match[j], to);
                    multi |= IsQuery(j + 1, close);
                    j = close + 1;
                    continue;
                }
                multi |= W(j, "CASE") || LineComment(j);
                j++;
            }
            j = Math.Min(j, to);
            items.Add((a, j));
            if (items is [var only] && only.From == only.To) return j;
            if (!multi)
            {
                var (length, lineBegin, cases) = (_sb.Length, _lineBegin, _cases.Count);
                Items(items, -1);
                if (_lineBegin == lineBegin && _sb.Length - _lineBegin <= Width && !HasNewline(length)) return j;
                (_sb.Length, _lineBegin, _atLineStart) = (length, lineBegin, false);
                _cases.RemoveRange(cases, _cases.Count - cases);
            }
            Items(items, indent + 1);
            return j;
        }

        void Items(List<(int From, int To)> items, int indent)
        {
            for (var k = 0; k < items.Count; k++)
            {
                if (indent >= 0) Newline(indent);
                Inline(items[k].From, items[k].To);
                if (k < items.Count - 1) Emit(items[k].To);
            }
        }

        bool HasNewline(int from)
        {
            for (var i = from; i < _sb.Length; i++)
                if (_sb[i] == '\n') return true;
            return false;
        }

        /// <summary>One token, with CASE … WHEN / ELSE … END laid out and a line break after a -- comment.</summary>
        void Token(int i)
        {
            if (W(i, "CASE")) { _cases.Add(LineIndent() + (_atLineStart ? 0 : 1)); Emit(i); return; }
            if (_cases.Count > 0 && (W(i, "WHEN") || W(i, "ELSE"))) { Newline(_cases[^1] + 1); Emit(i); return; }
            if (_cases.Count > 0 && W(i, "END")) { Newline(_cases[^1]); Emit(i); _cases.RemoveAt(_cases.Count - 1); return; }
            Emit(i);
            if (LineComment(i)) Newline(LineIndent());
        }

        void Emit(int i)
        {
            if (!_atLineStart && NeedsSpace(sql, _t, i)) _sb.Append(' ');
            var tok = _t[i];
            var s = tok.Text(sql);
            if (upper is { } u && tok.Kind == SqlTokenKind.Word && SqlKeywords.IsKeyword(s) && !P(i - 1, '.'))
                s = u ? s.ToUpperInvariant() : s.ToLowerInvariant();
            _sb.Append(s);
            _atLineStart = false;
        }

        void Newline(int indent)
        {
            if (_atLineStart) _sb.Length = _lineBegin;
            else
            {
                _sb.Append('\n');
                _lineBegin = _sb.Length;
            }
            _sb.Append(' ', indent * 2);
            _atLineStart = true;
        }

        int LineIndent()
        {
            var n = 0;
            while (_lineBegin + n < _sb.Length && _sb[_lineBegin + n] == ' ') n++;
            return n / 2;
        }

        /// <summary>How many words of the clause keyword at <paramref name="i"/> ("LEFT OUTER JOIN" 3), 0 when it starts none.</summary>
        int ClauseLength(int i, int to)
        {
            var phrase = _t[i].Text(sql);
            if (!SqlKeywords.IsKeyword(phrase)) return 0;
            var n = BreakBefore.Contains(phrase) ? 1 : 0;
            for (var k = 1; k < 3 && i + k < to && _t[i + k].Kind == SqlTokenKind.Word; k++)
                if (BreakBefore.Contains(phrase += " " + _t[i + k].Text(sql))) n = k + 1;
            if (n != 1) return n;
            // Not a clause: IS DISTINCT FROM, DO / FOR / ON UPDATE, DEFAULT VALUES, GRANT SELECT, WITH TIME ZONE / ORDINALITY / (options).
            if (W(i, "FROM") && W(i - 1, "DISTINCT")) return 0;
            if (W(i, "UPDATE") && (W(i - 1, "DO") || W(i - 1, "FOR") || W(i - 1, "KEY") || W(i - 1, "ON"))) return 0;
            if (W(i, "VALUES") && W(i - 1, "DEFAULT")) return 0;
            if (W(i, "SELECT") && (W(i - 1, "GRANT") || W(i - 1, "REVOKE") || P(i - 1, ','))) return 0;
            if (W(i, "WITH") && !W(i + 1, "RECURSIVE")
                && !(i + 2 < to && (_t[i + 1].Kind == SqlTokenKind.QuotedName || _t[i + 1].Kind == SqlTokenKind.Word && !W(i + 1, "ORDINALITY"))
                     && (W(i + 2, "AS") || P(i + 2, '(')))) return 0;
            return 1;
        }

        /// <summary>The AND of BETWEEN … AND (looking back to the condition's start).</summary>
        bool IsBetweenAnd(int i)
        {
            if (!W(i, "AND")) return false;
            for (var k = i - 1; k >= 0 && k >= i - 12; k--)
            {
                if (W(k, "BETWEEN")) return true;
                if (W(k, "AND") || W(k, "OR") || W(k, "WHERE") || W(k, "ON") || W(k, "HAVING") || W(k, "WHEN") || P(k, ',') || P(k, ';')) return false;
            }
            return false;
        }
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
        if (cur.Kind == SqlTokenKind.Punct && c == '(' && prev.Kind is SqlTokenKind.Word or SqlTokenKind.QuotedName && !SqlKeywords.IsKeyword(prev.Text(text))
            && !(t >= 2 && (Is(text, tokens[t - 2], "INTO") || Is(text, tokens[t - 2], "TABLE")))) return false; // f(x), but INTO t (a)
        // Kept together as typed: multi-character operators (>=, ||, ->>), parameters ($1, @id, ?1) and a sign (= -1, (-2)).
        if (prev.End == cur.Start && prev.Kind == SqlTokenKind.Punct && p is not (')' or ','))
        {
            if (cur.Kind == SqlTokenKind.Punct && c != '(' || p is '$' or '@' or '?' or '#') return false;
            if (p is '-' or '+' && cur.Kind == SqlTokenKind.Number
                && (t < 2 || tokens[t - 2] is var b && (b.Kind == SqlTokenKind.Punct && text[b.Start] != ')' || b.Kind == SqlTokenKind.Word && SqlKeywords.IsKeyword(b.Text(text)))))
                return false;
        }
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
