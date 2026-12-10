using System.Text;
using System.Text.RegularExpressions;
using PostFree.Core.Model;

namespace PostFree.Core.Text;

/// <summary>Postman-style bulk edit text: one <c>key: value</c> per line, disabled rows prefixed with <c>//</c>.</summary>
public static partial class KeyValueText
{
    public static string Format(IEnumerable<KeyValue> rows)
    {
        var sb = new StringBuilder();
        foreach (var r in rows.Where(r => r.Key.Length > 0 || r.Value.Length > 0))
            sb.Append(r.Enabled ? "" : "//").Append(r.Key).Append(": ").Append(r.Value).Append('\n');
        return sb.ToString();
    }

    /// <summary>Blank lines are skipped; a line without ':' is a key with an empty value.</summary>
    public static List<KeyValue> Parse(string text)
    {
        List<KeyValue> rows = [];
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var enabled = !line.StartsWith("//", StringComparison.Ordinal);
            if (!enabled) line = line[2..].TrimStart();
            if (line.Length == 0) continue;
            var colon = line.IndexOf(':');
            rows.Add(colon < 0
                ? new KeyValue { Key = line, Enabled = enabled }
                : new KeyValue { Key = line[..colon].Trim(), Value = line[(colon + 1)..].Trim(), Enabled = enabled });
        }
        return rows;
    }

    /// <summary>
    /// A <c>.env</c> file's variables: <c>KEY=value</c> lines (<c>export</c> in front allowed), values bare (a <c> #</c> starts a
    /// comment), in single quotes (as written) or in double quotes (<c>\n</c>, <c>\"</c>, <c>\\</c> escapes); <c>#</c> lines and
    /// blank lines skipped. Null when a line is none of these, so the text is something else (key: value lines).
    /// </summary>
    // NOTE: a double-quoted value spanning several lines and ${VAR} expansion aren't read; a parser per dotenv flavour is the upgrade.
    public static List<KeyValue>? ParseDotEnv(string text)
    {
        List<KeyValue> rows = [];
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (DotEnvLine().Match(line) is not { Success: true } m) return null;
            var value = m.Groups[2].Value.Trim();
            if (value.Length >= 2 && value[0] == '\'' && value.IndexOf('\'', 1) is var end and > 0) value = value[1..end];
            else if (value.Length >= 2 && value[0] == '"' && ClosingQuote(value) is var close and > 0)
                value = value[1..close].Replace("\\\\", "\0", StringComparison.Ordinal).Replace("\\n", "\n", StringComparison.Ordinal)
                    .Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\0", "\\", StringComparison.Ordinal);
            else if (value.IndexOf(" #", StringComparison.Ordinal) is var hash and >= 0) value = value[..hash].TrimEnd();
            rows.Add(new KeyValue { Key = m.Groups[1].Value, Value = value });
        }
        return rows.Count > 0 ? rows : null;

        static int ClosingQuote(string v)
        {
            for (var i = 1; i < v.Length; i++)
                if (v[i] == '\\') i++;
                else if (v[i] == '"') return i;
            return -1;
        }
    }

    /// <summary>Enabled rows as <c>.env</c> lines; a value with spaces, quotes, <c>#</c> or line breaks goes in double quotes.</summary>
    public static string FormatDotEnv(IEnumerable<KeyValue> rows)
    {
        var sb = new StringBuilder();
        foreach (var r in rows.Where(r => r.Enabled && r.Key.Length > 0))
        {
            var v = r.Value;
            if (v.AsSpan().IndexOfAny(" \t#\"'\\\r\n") >= 0)
                v = "\"" + v.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
                    .Replace("\r", "", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal) + "\"";
            sb.Append(r.Key).Append('=').Append(v).Append('\n');
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"^(?:export\s+)?([A-Za-z_][A-Za-z0-9_.-]*)\s*=(.*)$")]
    private static partial Regex DotEnvLine();
}
