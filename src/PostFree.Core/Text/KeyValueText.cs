using System.Text;
using PostFree.Core.Model;

namespace PostFree.Core.Text;

/// <summary>Postman-style bulk edit text: one <c>key: value</c> per line, disabled rows prefixed with <c>//</c>.</summary>
public static class KeyValueText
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
}
