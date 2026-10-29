using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using PostFree.Core.Text;

namespace PostFree.Core.Tools;

/// <summary>The text tools: regex, line diff, case conversion, line operations, statistics and string escaping.</summary>
static class TextTools
{
    // ---- regex ----

    internal static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);
    const int MaxMatches = 1_000;

    sealed record CachedRegex(string Pattern, string Flags, Regex Regex);
    /// <summary>The last pattern built: typing in the input re-runs the tool with the same pattern, and building one (the
    /// linear-time engine especially) costs far more than a typical match.</summary>
    static CachedRegex? _lastRegex;

    /// <summary>The linear-time engine when the pattern allows it (no backreferences, lookarounds or atomic groups), else the
    /// backtracking one with a <see cref="RegexTimeout"/> so a catastrophic pattern can't hang.</summary>
    internal static Regex BuildRegex(string pattern, string flags)
    {
        if (_lastRegex is { } c && c.Pattern == pattern && c.Flags == flags) return c.Regex;
        var options = RegexOptions.CultureInvariant;
        foreach (var f in flags)
            options |= f switch
            {
                'i' => RegexOptions.IgnoreCase,
                'm' => RegexOptions.Multiline,
                's' => RegexOptions.Singleline,
                'x' => RegexOptions.IgnorePatternWhitespace,
                'n' => RegexOptions.ExplicitCapture,
                ' ' or ',' or 'g' => RegexOptions.None, // "g" is implied: every match is listed
                _ => throw new FormatException($"Unknown flag '{f}': use i, m, s, x or n."),
            };
        Regex regex;
        try { regex = new Regex(pattern, options | RegexOptions.NonBacktracking); }
        catch (NotSupportedException) { regex = new Regex(pattern, options, RegexTimeout); }
        _lastRegex = new(pattern, flags, regex);
        return regex;
    }

    internal static ToolResult Match(string input, ToolArgs args)
    {
        var pattern = args["pattern"];
        if (pattern.Length == 0) return ToolResult.Text("");
        var regex = BuildRegex(pattern, args["flags"]);
        try
        {
            if (args["mode"] == "Replace") return ToolResult.Text(regex.Replace(input, args["replacement"]));

            var fields = new List<KeyValuePair<string, string>>();
            var sb = new StringBuilder();
            var count = 0;
            for (var m = regex.Match(input); m.Success; m = m.NextMatch())
            {
                if (++count > MaxMatches) break;
                fields.Add(new($"#{count} at {m.Index}", m.Value));
                sb.Append('#').Append(count).Append(" at ").Append(m.Index).Append(": ").Append(m.Value).Append('\n');
                for (var g = 1; g < m.Groups.Count; g++)
                {
                    var group = m.Groups[g];
                    var label = char.IsAsciiDigit(group.Name[0]) ? "$" + group.Name : group.Name;
                    var value = group.Success ? group.Value : "(no match)";
                    fields.Add(new($"#{count} {label}", value));
                    sb.Append("  ").Append(label).Append(": ").Append(value).Append('\n');
                }
            }
            var header = count == 0 ? "No matches." : count > MaxMatches ? $"More than {MaxMatches} matches; the first {MaxMatches} are shown." : count == 1 ? "1 match" : $"{count} matches";
            return new(header + "\n" + sb.ToString().TrimEnd('\n'), fields);
        }
        catch (RegexMatchTimeoutException)
        {
            return ToolResult.Fail($"Matching took longer than {RegexTimeout.TotalSeconds:0} s (catastrophic backtracking). Simplify the pattern, "
                + "or drop backreferences, lookarounds and atomic groups so it runs on the linear-time engine.");
        }
    }

    // ---- diff ----

    internal static ToolResult Diff(string input, ToolArgs args)
    {
        var other = args["other"];
        if (other.Length > DataTools.MaxInput) return DataTools.TooLarge();
        var ignore = args.Flag("ignoreWhitespace");
        string[] a = SplitLines(input), b = SplitLines(other);
        var hunks = ignore ? TextDiff.Lines(NoWhitespace(a), NoWhitespace(b)) : TextDiff.Lines(input, other);
        if (hunks.Count == 0) return new("No differences.", [new("Added lines", "0"), new("Removed lines", "0")]);

        var sb = new StringBuilder("--- input\n+++ other\n");
        int added = 0, removed = 0;
        foreach (var h in hunks)
        {
            // unified diff: an empty side's start is the line before it
            sb.Append("@@ -").Append(h.OldCount == 0 ? h.OldStart - 1 : h.OldStart).Append(',').Append(h.OldCount)
              .Append(" +").Append(h.NewCount == 0 ? h.NewStart - 1 : h.NewStart).Append(',').Append(h.NewCount).Append(" @@\n");
            foreach (var line in h.Lines)
            {
                var text = !ignore ? line.Text : line.Kind == DiffLineKind.Added ? b[line.NewLine - 1] : a[line.OldLine - 1];
                sb.Append(line.Kind switch { DiffLineKind.Added => '+', DiffLineKind.Removed => '-', _ => ' ' }).Append(text).Append('\n');
                if (line.Kind == DiffLineKind.Added) added++;
                else if (line.Kind == DiffLineKind.Removed) removed++;
            }
        }
        return new(sb.ToString().TrimEnd('\n'), [new("Added lines", added.ToString(CultureInfo.InvariantCulture)),
            new("Removed lines", removed.ToString(CultureInfo.InvariantCulture)), new("Hunks", hunks.Count.ToString(CultureInfo.InvariantCulture))]);

        // like git diff -w: lines that differ only in whitespace compare equal; the original lines are shown
        static string NoWhitespace(string[] lines)
        {
            var sb = new StringBuilder();
            foreach (var line in lines)
            {
                foreach (var c in line) if (!char.IsWhiteSpace(c)) sb.Append(c);
                sb.Append('\n');
            }
            return sb.ToString(0, Math.Max(0, sb.Length - 1));
        }
    }

    static string[] SplitLines(string text)
    {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++) if (lines[i].EndsWith('\r')) lines[i] = lines[i][..^1];
        return lines;
    }

    // ---- case ----

    public static readonly string[] Cases = ["camelCase", "PascalCase", "snake_case", "SCREAMING_SNAKE", "kebab-case", "Title Case",
        "Sentence case", "lower case", "UPPER CASE", "dot.case", "path/case"];

    /// <summary>
    /// The words of an identifier or phrase: split on anything but letters and digits, at lower-to-upper changes and before the
    /// last capital of an acronym (<c>HTTPServerID</c>: HTTP, Server, ID). Digits stay with the word before them (<c>base64</c>).
    /// </summary>
    internal static List<string> Words(string s)
    {
        var words = new List<string>();
        for (var i = 0; i < s.Length;)
        {
            while (i < s.Length && !char.IsLetterOrDigit(s[i])) i++;
            var start = i;
            for (; i < s.Length && char.IsLetterOrDigit(s[i]); i++)
            {
                if (i == start || !char.IsUpper(s[i])) continue;
                var p = s[i - 1];
                if (char.IsLower(p) || char.IsDigit(p) || (char.IsUpper(p) && i + 1 < s.Length && char.IsLower(s[i + 1])))
                {
                    words.Add(s[start..i]);
                    start = i;
                }
            }
            if (i > start) words.Add(s[start..i]);
        }
        return words;
    }

    internal static string Capitalize(string word) =>
        word.Length == 0 ? word : char.ToUpperInvariant(word[0]) + word[1..].ToLowerInvariant();

    internal static string ToCase(string text, string mode)
    {
        if (mode == "lower case") return text.ToLowerInvariant();
        if (mode == "UPPER CASE") return text.ToUpperInvariant();
        // one identifier or phrase per line
        return string.Join('\n', SplitLines(text).Select(line =>
        {
            var w = Words(line);
            if (w.Count == 0) return line;
            return mode switch
            {
                "camelCase" => w[0].ToLowerInvariant() + string.Concat(w.Skip(1).Select(Capitalize)),
                "PascalCase" => string.Concat(w.Select(Capitalize)),
                "snake_case" => string.Join('_', w).ToLowerInvariant(),
                "SCREAMING_SNAKE" => string.Join('_', w).ToUpperInvariant(),
                "kebab-case" => string.Join('-', w).ToLowerInvariant(),
                "Title Case" => string.Join(' ', w.Select(Capitalize)),
                "Sentence case" => Capitalize(w[0]) + (w.Count > 1 ? " " + string.Join(' ', w.Skip(1)).ToLowerInvariant() : ""),
                "dot.case" => string.Join('.', w).ToLowerInvariant(),
                "path/case" => string.Join('/', w).ToLowerInvariant(),
                _ => throw new ArgumentException($"Unknown case '{mode}'."),
            };
        }));
    }

    // ---- lines ----

    public static readonly string[] LineOps = ["Sort", "Dedupe", "Reverse", "Shuffle", "Trim", "Remove empty", "Number", "Join", "Split"];

    internal static ToolResult Lines(string input, ToolArgs args)
    {
        var op = args.Get("op", "Sort");
        var separator = args.Get("separator", ", ").Replace("\\n", "\n", StringComparison.Ordinal).Replace("\\t", "\t", StringComparison.Ordinal);
        if (op == "Split") return ToolResult.Text(input.Replace(separator, "\n", StringComparison.Ordinal));

        var trailingNewline = input.EndsWith('\n');
        var lines = SplitLines(trailingNewline ? input.TrimEnd('\n').TrimEnd('\r') : input).ToList();
        var compare = args.Get("compare", "Text");
        var ignoreCase = compare == "Ignore case";
        switch (op)
        {
            case "Sort":
                IComparer<string> comparer = compare switch
                {
                    "Natural" => NaturalComparer.Instance,
                    "Numeric" => Comparer<string>.Create(CompareNumeric),
                    _ => ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal,
                };
                lines = args["order"] == "Descending" ? [.. lines.OrderByDescending(l => l, comparer)] : [.. lines.OrderBy(l => l, comparer)];
                break;
            case "Dedupe": lines = [.. lines.Distinct(ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)]; break;
            case "Reverse": lines.Reverse(); break;
            case "Shuffle": Random.Shared.Shuffle(CollectionsMarshal.AsSpan(lines)); break;
            case "Trim": lines = [.. lines.Select(l => l.Trim())]; break;
            case "Remove empty": lines.RemoveAll(string.IsNullOrWhiteSpace); break;
            case "Number":
                var width = lines.Count.ToString(CultureInfo.InvariantCulture).Length;
                lines = [.. lines.Select((l, i) => (i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(width) + ". " + l)];
                break;
            case "Join": return ToolResult.Text(string.Join(separator, lines));
            default: return ToolResult.Fail($"Unknown operation '{op}'.");
        }
        return ToolResult.Text(string.Join('\n', lines) + (trailingNewline ? "\n" : ""));
    }

    /// <summary>By the number a line starts with; lines without one go last.</summary>
    static int CompareNumeric(string? a, string? b)
    {
        var c = LeadingNumber(a).CompareTo(LeadingNumber(b));
        return c != 0 ? c : string.CompareOrdinal(a, b);

        static double LeadingNumber(string? s)
        {
            var span = s.AsSpan().TrimStart();
            var end = 0;
            while (end < span.Length && (char.IsAsciiDigit(span[end]) || span[end] is '.' or ',' or 'e' or 'E' || (span[end] is '-' or '+' && (end == 0 || span[end - 1] is 'e' or 'E')))) end++;
            for (; end > 0; end--)
                if (double.TryParse(span[..end], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var d)) return d;
            return double.PositiveInfinity;
        }
    }

    /// <summary>Text with digit runs compared by value: file2 before file10. Letters compare case-insensitively.</summary>
    sealed class NaturalComparer : IComparer<string>
    {
        public static readonly NaturalComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            ReadOnlySpan<char> a = x, b = y;
            while (a.Length > 0 && b.Length > 0)
            {
                bool da = char.IsAsciiDigit(a[0]), db = char.IsAsciiDigit(b[0]);
                int la = Run(a, da), lb = Run(b, db);
                int c;
                if (da && db)
                {
                    ReadOnlySpan<char> na = a[..la].TrimStart('0'), nb = b[..lb].TrimStart('0');
                    c = na.Length != nb.Length ? na.Length.CompareTo(nb.Length) : na.SequenceCompareTo(nb);
                }
                else c = a[..la].CompareTo(b[..lb], StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
                a = a[la..];
                b = b[lb..];
            }
            return a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(x, y);

            static int Run(ReadOnlySpan<char> s, bool digits)
            {
                var i = 1;
                while (i < s.Length && char.IsAsciiDigit(s[i]) == digits) i++;
                return i;
            }
        }
    }

    // ---- stats ----

    const int WordsPerMinute = 200;

    internal static ToolResult Stats(string input)
    {
        int runes = 0, nonSpace = 0, words = 0, lines = input.Length == 0 ? 0 : 1;
        var inWord = false;
        foreach (var r in input.EnumerateRunes())
        {
            runes++;
            if (r.Value == '\n') lines++;
            var space = Rune.IsWhiteSpace(r);
            if (!space) nonSpace++;
            if (!space && !inWord) words++;
            inWord = !space;
        }

        // most common words: letters, digits and apostrophes, case-insensitive; a key is only allocated per distinct word
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var lookup = counts.GetAlternateLookup<ReadOnlySpan<char>>();
        var text = input.AsSpan();
        for (var i = 0; i < text.Length;)
        {
            while (i < text.Length && !char.IsLetterOrDigit(text[i])) i++;
            var start = i;
            while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '\'')) i++;
            if (i > start) lookup[text[start..i]] = lookup.TryGetValue(text[start..i], out var n) ? n + 1 : 1;
        }
        var top = counts.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Take(10)
            .Select(p => $"{p.Key.ToLowerInvariant()} ({p.Value})");

        var minutes = words / (double)WordsPerMinute;
        string Num(long n) => n.ToString("N0", CultureInfo.InvariantCulture);
        List<KeyValuePair<string, string>> fields =
        [
            new("Characters", Num(runes)),
            new("Characters (no whitespace)", Num(nonSpace)),
            new("Graphemes", Num(new StringInfo(input).LengthInTextElements)),
            new("Words", Num(words)),
            new("Lines", Num(lines)),
            new("UTF-8 bytes", Num(Encoding.UTF8.GetByteCount(input))),
            new("UTF-16 bytes", Num(input.Length * 2L)),
            new("Reading time", words == 0 ? "0 min" : minutes < 1 ? "< 1 min" : $"{Math.Ceiling(minutes):0} min"),
            new("Most common words", string.Join(", ", top)),
        ];
        return new(string.Join('\n', fields.Select(f => $"{f.Key}: {f.Value}")), fields);
    }

    // ---- escape ----

    public static readonly string[] EscapeLanguages = ["C#", "Java", "JavaScript", "SQL", "Shell (POSIX)", "PowerShell", "CSV field", "Regex", "XML/HTML"];

    internal static ToolResult Escape(string input, ToolArgs args)
    {
        var lang = args.Get("lang", "C#");
        var unescape = args["mode"] == "Unescape";
        return ToolResult.Text(lang switch
        {
            "C#" or "Java" or "JavaScript" => unescape ? CUnescape(input, lang) : CEscape(input, lang),
            "SQL" => unescape ? input.Replace("''", "'", StringComparison.Ordinal) : input.Replace("'", "''", StringComparison.Ordinal),
            "Shell (POSIX)" => unescape ? ShellUnquote(input) : "'" + input.Replace("'", "'\\''", StringComparison.Ordinal) + "'",
            "PowerShell" => unescape ? PowerShellUnquote(input) : PowerShellQuote(input),
            "CSV field" => unescape ? CsvUnquote(input) : CsvQuote(input, ','),
            "Regex" => unescape ? Regex.Unescape(input) : Regex.Escape(input),
            "XML/HTML" => unescape ? WebUtility.HtmlDecode(input) : SecurityElement.Escape(input),
            _ => throw new ArgumentException($"Unknown language '{lang}'."),
        });
    }

    /// <summary>The body of a double-quoted string literal. Java gets octal escapes for control characters: a <c>\u000a</c>
    /// there is translated before lexing and breaks the literal.</summary>
    static string CEscape(string s, string lang)
    {
        var sb = new StringBuilder(s.Length + 16);
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case < ' ' or '\x7f' when lang == "Java": sb.Append('\\').Append(Convert.ToString(c, 8).PadLeft(3, '0')); break;
                case < ' ' or '\x7f' or (char)0x2028 or (char)0x2029: sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    static string CUnescape(string s, string lang)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\') { sb.Append(s[i]); continue; }
            if (++i == s.Length) throw new FormatException("The text ends with a lone backslash.");
            var c = s[i];
            switch (c)
            {
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'v': sb.Append('\v'); break;
                case 'a' when lang == "C#": sb.Append('\a'); break;
                case 'e' when lang == "C#": sb.Append('\x1b'); break;
                case '\\' or '"' or '\'' or '/' or '`' or '$': sb.Append(c); break;
                case '\n' when lang == "JavaScript": break; // line continuation
                case >= '0' and <= '7' when lang != "C#":
                    {
                        var start = i;
                        var max = s[start] <= '3' ? 3 : 2; // octal escapes go up to 0377
                        while (i + 1 < s.Length && i + 1 - start < max && s[i + 1] is >= '0' and <= '7') i++;
                        sb.Append((char)Convert.ToInt32(s[start..(i + 1)], 8));
                        break;
                    }
                case '0': sb.Append('\0'); break;
                case 'x':
                    {
                        var max = lang == "C#" ? 4 : 2;
                        var len = 0;
                        while (len < max && i + 1 + len < s.Length && char.IsAsciiHexDigit(s[i + 1 + len])) len++;
                        if (len == 0 || (lang != "C#" && len != 2)) throw new FormatException($"Bad \\x escape at {i - 1}.");
                        sb.Append((char)Convert.ToInt32(s.Substring(i + 1, len), 16));
                        i += len;
                        break;
                    }
                case 'u' when lang == "JavaScript" && i + 1 < s.Length && s[i + 1] == '{':
                    {
                        var close = s.IndexOf('}', i);
                        if (close < 0) throw new FormatException($"Unterminated \\u{{ escape at {i - 1}.");
                        sb.Append(char.ConvertFromUtf32(Convert.ToInt32(s[(i + 2)..close], 16)));
                        i = close;
                        break;
                    }
                case 'u' or 'U':
                    {
                        var len = c == 'u' ? 4 : 8;
                        if (lang == "Java") while (i + 1 < s.Length && s[i + 1] == 'u') i++; // Java allows \uuuu0041
                        if (i + len >= s.Length || s.AsSpan(i + 1, len).ContainsAnyExcept(HexDigits))
                            throw new FormatException($"Bad \\{c} escape at {i - 1}: expected {len} hex digits.");
                        sb.Append(char.ConvertFromUtf32(Convert.ToInt32(s.Substring(i + 1, len), 16)));
                        i += len;
                        break;
                    }
                default: throw new FormatException($"Unknown escape \\{c} at {i - 1}.");
            }
        }
        return sb.ToString();
    }

    static readonly System.Buffers.SearchValues<char> HexDigits = System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");

    /// <summary>A POSIX shell word: '…' is literal, "…" keeps backslash escapes of $ ` " \ and newline, \x outside quotes is x.</summary>
    static string ShellUnquote(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\'')
            {
                var close = s.IndexOf('\'', i + 1);
                if (close < 0) throw new FormatException("Unterminated single quote.");
                sb.Append(s, i + 1, close - i - 1);
                i = close;
            }
            else if (c == '"')
            {
                for (i++; ; i++)
                {
                    if (i >= s.Length) throw new FormatException("Unterminated double quote.");
                    if (s[i] == '"') break;
                    if (s[i] == '\\' && i + 1 < s.Length && s[i + 1] is '$' or '`' or '"' or '\\' or '\n')
                    {
                        if (s[++i] != '\n') sb.Append(s[i]);
                    }
                    else sb.Append(s[i]);
                }
            }
            else if (c == '\\' && i + 1 < s.Length)
            {
                if (s[++i] != '\n') sb.Append(s[i]);
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>PowerShell also treats the typographic single quotes as quotes, so those are doubled too.</summary>
    static bool IsPsQuote(char c) => c is '\'' or (char)0x2018 or (char)0x2019 or (char)0x201A or (char)0x201B;

    static string PowerShellQuote(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('\'');
        foreach (var c in s) { sb.Append(c); if (IsPsQuote(c)) sb.Append(c); }
        return sb.Append('\'').ToString();
    }

    // NOTE: only quoted strings: '…' with doubled quotes, "…" with backtick escapes; no variable expansion or subexpressions.
    static string PowerShellUnquote(string s)
    {
        var t = s.Trim();
        if (t.Length >= 2 && IsPsQuote(t[0]) && IsPsQuote(t[^1]))
        {
            var sb = new StringBuilder(t.Length);
            for (var i = 1; i < t.Length - 1; i++)
            {
                sb.Append(t[i]);
                if (IsPsQuote(t[i]) && i + 1 < t.Length - 1 && IsPsQuote(t[i + 1])) i++;
            }
            return sb.ToString();
        }
        if (t.Length >= 2 && t[0] == '"' && t[^1] == '"')
        {
            var sb = new StringBuilder(t.Length);
            for (var i = 1; i < t.Length - 1; i++)
            {
                var c = t[i];
                if (c == '"' && i + 1 < t.Length - 1 && t[i + 1] == '"') { sb.Append('"'); i++; }
                else if (c == '`' && i + 1 < t.Length - 1)
                {
                    var e = t[++i];
                    sb.Append(e switch { 'n' => '\n', 'r' => '\r', 't' => '\t', '0' => '\0', 'a' => '\a', 'b' => '\b', 'f' => '\f', 'v' => '\v', 'e' => '\x1b', _ => e });
                }
                else sb.Append(c);
            }
            return sb.ToString();
        }
        return s;
    }

    /// <summary>RFC 4180: quoted (with "" for ") only when it holds the delimiter, a quote or a line break.</summary>
    internal static string CsvQuote(string field, char delimiter) =>
        field.AsSpan().IndexOfAny(delimiter, '"', '\n') < 0 && !field.Contains('\r')
            ? field
            : "\"" + field.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    static string CsvUnquote(string s)
    {
        var t = s.Trim();
        return t.Length >= 2 && t[0] == '"' && t[^1] == '"' ? t[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal) : s;
    }
}
