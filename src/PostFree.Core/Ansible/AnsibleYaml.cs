using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace PostFree.Core.Ansible;

/// <summary>
/// YAML text ↔ YamlDotNet nodes for Ansible files, with our own block-style writer so the bytes are deterministic and read the way
/// Ansible's own docs write YAML: <c>---</c> first, two-space indents, sequences indented under their key, long strings never folded,
/// multi-line strings as literal blocks, Jinja strings double-quoted. A scalar read from a file keeps its quoting style, so a file
/// read and written again is unchanged (apart from comments, see <see cref="Parse"/>).
/// </summary>
public static partial class AnsibleYaml
{
    /// <summary>
    /// Parses one YAML document. Returns its root (null for an empty file) and the comment block at the top of the file (the lines
    /// before the first content line, without <c>---</c>), which <see cref="Emit"/> writes back.
    /// </summary>
    /// <exception cref="YamlException">Not YAML; the message carries the line and column.</exception>
    // NOTE: comments inside the document, anchors and aliases are not kept (an alias is written out as a copy of its anchor's
    // content); only the file's leading comment block survives a rewrite. YamlDotNet's representation model drops the rest; a
    // comment-preserving round trip would need our own parser over its event stream.
    public static (YamlNode? Root, string Header) Parse(string text)
    {
        text = text.ReplaceLineEndings("\n");
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        var stream = new YamlStream();
        stream.Load(new StringReader(text));
        var root = stream.Documents.Count == 0 ? null : stream.Documents[0].RootNode;
        if (root is YamlScalarNode { Value: null or "" }) root = null;
        return (root, Header(text));
    }

    static string Header(string text)
    {
        var sb = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            var t = line.TrimStart();
            if (t.StartsWith('#')) sb.Append(line.TrimEnd()).Append('\n');
            else if (t.Length == 0 || t.StartsWith("---", StringComparison.Ordinal) && t.TrimEnd() == "---") continue;
            else break;
        }
        return sb.ToString();
    }

    /// <summary>The file: the header comment, <c>---</c>, then the root in block style; LF line endings, one final newline.</summary>
    public static string Emit(YamlNode? root, string header = "")
    {
        var sb = new StringBuilder(4096);
        if (header.Length > 0) sb.Append(header.EndsWith('\n') ? header : header + "\n");
        sb.Append("---\n");
        if (root is not null) WriteRoot(sb, root, 0);
        return sb.ToString();
    }

    /// <summary>A node on its own (no <c>---</c>): what an editor field shows for a list or mapping value.</summary>
    public static string EmitFragment(YamlNode node)
    {
        var sb = new StringBuilder();
        WriteRoot(sb, node, 0);
        return sb.ToString().TrimEnd('\n');
    }

    static void WriteRoot(StringBuilder sb, YamlNode node, int indent)
    {
        switch (node)
        {
            case YamlMappingNode { Children.Count: > 0 } m when m.Style != MappingStyle.Flow || !CanFlow(m): WriteMapping(sb, m, indent, inline: false); break;
            case YamlSequenceNode { Children.Count: > 0 } s when s.Style != SequenceStyle.Flow || !CanFlow(s): WriteSequence(sb, s, indent, inline: false); break;
            default:
                var start = sb.Length;
                WriteValue(sb, node, indent);
                if (sb.Length > start && sb[start] == ' ') sb.Remove(start, 1); // no key before it
                break;
        }
    }

    static void WriteMapping(StringBuilder sb, YamlMappingNode map, int indent, bool inline)
    {
        var first = true;
        foreach (var (key, value) in map.Children)
        {
            if (!(first && inline)) sb.Append(' ', indent);
            first = false;
            sb.Append(Inline(key as YamlScalarNode ?? new YamlScalarNode(EmitFragment(key)), flow: false)).Append(':');
            WriteValue(sb, value, indent);
        }
    }

    static void WriteSequence(StringBuilder sb, YamlSequenceNode seq, int indent, bool inline)
    {
        var first = true;
        foreach (var item in seq.Children)
        {
            if (!(first && inline)) sb.Append(' ', indent);
            first = false;
            sb.Append('-');
            switch (item)
            {
                case YamlMappingNode { Children.Count: > 0 } m when m.Style != MappingStyle.Flow || !CanFlow(m):
                    sb.Append(' ');
                    WriteMapping(sb, m, indent + 2, inline: true);
                    break;
                case YamlSequenceNode { Children.Count: > 0 } s when s.Style != SequenceStyle.Flow || !CanFlow(s):
                    sb.Append(' ');
                    WriteSequence(sb, s, indent + 2, inline: true);
                    break;
                default:
                    WriteValue(sb, item, indent);
                    break;
            }
        }
    }

    /// <summary>Writes what follows <c>key:</c> or <c>-</c> (a leading space included) through the end of its last line.</summary>
    static void WriteValue(StringBuilder sb, YamlNode node, int indent)
    {
        switch (node)
        {
            case YamlScalarNode s when IsNull(s):
                sb.Append('\n');
                break;
            case YamlScalarNode s when NeedsBlock(s):
                WriteLiteral(sb, s.Value!, indent + 2);
                break;
            case YamlScalarNode s:
                sb.Append(' ').Append(Inline(s, flow: false)).Append('\n');
                break;
            case YamlMappingNode { Children.Count: 0 }:
                sb.Append(" {}\n");
                break;
            case YamlSequenceNode { Children.Count: 0 }:
                sb.Append(" []\n");
                break;
            case YamlMappingNode m when m.Style == MappingStyle.Flow && CanFlow(m):
            case YamlSequenceNode s2 when s2.Style == SequenceStyle.Flow && CanFlow(s2):
                sb.Append(' ');
                WriteFlow(sb, node);
                sb.Append('\n');
                break;
            case YamlMappingNode m:
                sb.Append('\n');
                WriteMapping(sb, m, indent + 2, inline: false);
                break;
            case YamlSequenceNode s:
                sb.Append('\n');
                WriteSequence(sb, s, indent + 2, inline: false);
                break;
            default:
                sb.Append('\n');
                break;
        }
    }

    /// <summary>Plain empty or <c>~</c>-less null: written as nothing after the colon (<c>web1:</c>).</summary>
    static bool IsNull(YamlScalarNode s) => s.Value is null || s.Value.Length == 0 && s.Style is ScalarStyle.Plain or ScalarStyle.Any;

    static bool NeedsBlock(YamlScalarNode s) => s.Value is { } v && v.Contains('\n') && !HasUnprintable(v);

    static bool HasUnprintable(string v)
    {
        foreach (var c in v)
            if (char.IsControl(c) && c is not '\n' and not '\t') return true;
        return false;
    }

    /// <summary>A literal block (<c>|</c>, <c>|-</c> or <c>|+</c> by its trailing newlines), its lines at <paramref name="indent"/>.</summary>
    static void WriteLiteral(StringBuilder sb, string value, int indent)
    {
        var chomp = !value.EndsWith('\n') ? "-" : value.EndsWith("\n\n", StringComparison.Ordinal) ? "+" : "";
        var body = value.EndsWith('\n') ? value[..^1] : value;
        var lines = body.Split('\n');
        sb.Append(" |");
        if (lines[0].StartsWith(' ')) sb.Append('2'); // content starts indented: say how far the block is
        sb.Append(chomp).Append('\n');
        foreach (var line in lines)
        {
            if (line.Length > 0) sb.Append(' ', indent).Append(line);
            sb.Append('\n');
        }
    }

    static bool CanFlow(YamlNode node) => node switch
    {
        YamlScalarNode s => s.Value is not { } v || !v.Contains('\n'),
        YamlSequenceNode s => s.Children.All(CanFlow),
        YamlMappingNode m => m.Children.All(kv => CanFlow(kv.Key) && CanFlow(kv.Value)),
        _ => false,
    };

    static void WriteFlow(StringBuilder sb, YamlNode node)
    {
        switch (node)
        {
            case YamlScalarNode s:
                sb.Append(IsNull(s) ? "null" : Inline(s, flow: true));
                break;
            case YamlSequenceNode seq:
                sb.Append('[');
                for (var i = 0; i < seq.Children.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    WriteFlow(sb, seq.Children[i]);
                }
                sb.Append(']');
                break;
            case YamlMappingNode map:
                sb.Append('{');
                var first = true;
                foreach (var (k, v) in map.Children)
                {
                    if (!first) sb.Append(", ");
                    first = false;
                    WriteFlow(sb, k);
                    sb.Append(": ");
                    WriteFlow(sb, v);
                }
                sb.Append('}');
                break;
        }
    }

    /// <summary>A scalar on one line in its style; a plain or unstyled one that can't stay plain is double-quoted.</summary>
    static string Inline(YamlScalarNode s, bool flow)
    {
        var v = s.Value ?? "";
        switch (s.Style)
        {
            case ScalarStyle.SingleQuoted when !v.Contains('\n') && !HasUnprintable(v):
                return "'" + v.Replace("'", "''", StringComparison.Ordinal) + "'";
            case ScalarStyle.DoubleQuoted:
            case ScalarStyle.SingleQuoted:
                return DoubleQuote(v);
            case ScalarStyle.Plain when IsPlainSafe(v, flow):
                return v;
            case ScalarStyle.Any when IsPlainSafe(v, flow) && !LooksTyped(v):
                return v;
            default:
                return DoubleQuote(v);
        }
    }

    static string DoubleQuote(string v)
    {
        var sb = new StringBuilder(v.Length + 2).Append('"');
        foreach (var c in v)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\r': sb.Append("\\r"); break;
                case '\0': sb.Append("\\0"); break;
                default:
                    if (char.IsControl(c)) sb.Append("\\x").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    /// <summary>Can <paramref name="v"/> be written without quotes and read back as the same text (not as a mapping, comment, alias…)?</summary>
    public static bool IsPlainSafe(string v, bool flow = false)
    {
        if (v.Length == 0 || char.IsWhiteSpace(v[0]) || char.IsWhiteSpace(v[^1])) return false;
        foreach (var c in v)
            if (char.IsControl(c)) return false;
        if ("?:,[]{}#&*!|>'\"%@`".Contains(v[0], StringComparison.Ordinal)) return false;
        if (v[0] == '-' && (v.Length == 1 || v[1] == ' ' || v.StartsWith("---", StringComparison.Ordinal))) return false;
        if (v.Contains(": ", StringComparison.Ordinal) || v.Contains(" #", StringComparison.Ordinal) || v.EndsWith(':')) return false;
        return !flow || v.IndexOfAny([',', '[', ']', '{', '}']) < 0;
    }

    /// <summary>Would YAML 1.1 (PyYAML, which Ansible uses) read the plain text as a bool, null, number or date rather than a string?</summary>
    public static bool LooksTyped(string v) => v.Length == 0 || TypedRegex().IsMatch(v);

    [GeneratedRegex(@"^(?:[yY]|[yY]es|YES|[nN]|[nN]o|NO|[tT]rue|TRUE|[fF]alse|FALSE|[oO]n|ON|[oO]ff|OFF|~|[nN]ull|NULL|<<|=|[-+]?(?:0b[01_]+|0o?[0-7_]+|0x[0-9a-fA-F_]+|[0-9][0-9_]*(?::[0-5]?[0-9])*(?:\.[0-9_]*)?(?:[eE][-+]?[0-9]+)?|\.[0-9_]+(?:[eE][-+]?[0-9]+)?|\.(?:inf|Inf|INF))|\.(?:nan|NaN|NAN)|[0-9]{4}-[0-9]{1,2}-[0-9]{1,2}.*)$")]
    private static partial Regex TypedRegex();

    // ---- Values the editors create ----

    /// <summary>A string value: plain when that reads back as the same string, a literal block when it has lines, else double-quoted.</summary>
    public static YamlScalarNode Str(string value) => new(value)
    {
        Style = value.Contains('\n') ? ScalarStyle.Literal : IsPlainSafe(value) && !LooksTyped(value) ? ScalarStyle.Plain : ScalarStyle.DoubleQuoted,
    };

    /// <summary>A value as typed: plain (so YAML types it: <c>8080</c> a number, <c>true</c> a bool) when it can be, else a string.</summary>
    public static YamlScalarNode Plain(string value) => IsPlainSafe(value) ? new(value) { Style = ScalarStyle.Plain } : Str(value);

    /// <summary>
    /// What a free-form value field means, read as YAML: <c>[a, b]</c> and <c>{k: v}</c> are a list and a mapping, several lines
    /// that form a YAML list or mapping are one, a quoted scalar keeps its quotes' meaning, anything else is the text (plain when
    /// it can be, so <c>8080</c> stays a number). Null for empty text.
    /// </summary>
    public static YamlNode? FromText(string text)
    {
        var t = text.Trim();
        if (t.Length == 0) return null;
        var multiline = text.Contains('\n');
        if (t[0] is '[' or '{' && !t.StartsWith("{{", StringComparison.Ordinal) || t[0] is '"' or '\'' || multiline)
        {
            try
            {
                var (root, _) = Parse(text);
                if (root is YamlSequenceNode or YamlMappingNode) return root;
                if (root is YamlScalarNode s && !multiline && s.Style is ScalarStyle.DoubleQuoted or ScalarStyle.SingleQuoted) return s;
            }
            catch (YamlException) { /* not YAML: the text itself */ }
        }
        return multiline ? Str(text.ReplaceLineEndings("\n")) : Plain(t);
    }

    /// <summary>The text a free-form field shows for <paramref name="node"/>: what <see cref="FromText"/> reads back as the same value.</summary>
    public static string ToText(YamlNode? node) => node switch
    {
        null => "",
        YamlScalarNode s when IsNull(s) => "",
        YamlScalarNode s when s.Style is ScalarStyle.Plain || s.Style is ScalarStyle.Any && IsPlainSafe(s.Value ?? "") && !LooksTyped(s.Value ?? "") => s.Value ?? "",
        YamlScalarNode s when s.Value!.Contains('\n') => s.Value,
        YamlScalarNode s when s.Style is ScalarStyle.Literal or ScalarStyle.Folded && IsPlainSafe(s.Value!) && !LooksTyped(s.Value!) => s.Value!,
        YamlScalarNode s => DoubleQuote(s.Value ?? ""),
        _ when CanFlow(node) && Flow(node) is { Length: <= 80 } flow => flow,
        _ => EmitFragment(node),
    };

    static string Flow(YamlNode node)
    {
        var sb = new StringBuilder();
        WriteFlow(sb, node);
        return sb.ToString();
    }

    /// <summary>A scalar's text (null for collections and nulls).</summary>
    public static string? Scalar(YamlNode? node) => node is YamlScalarNode s && !IsNull(s) ? s.Value : null;

    /// <summary>A YAML 1.1 boolean (<c>true</c>, <c>yes</c>, <c>on</c>…) as a bool; null when it isn't one.</summary>
    public static bool? Bool(string? v) => v?.Trim().ToLowerInvariant() switch
    {
        "true" or "yes" or "on" or "y" => true,
        "false" or "no" or "off" or "n" => false,
        _ => null,
    };

    /// <summary>A deep copy (nodes are mutable and may sit in one tree only once).</summary>
    public static YamlNode Clone(YamlNode node) => node switch
    {
        YamlScalarNode s => new YamlScalarNode(s.Value) { Style = s.Style, Tag = s.Tag },
        YamlSequenceNode q => new YamlSequenceNode(q.Children.Select(Clone)) { Style = q.Style },
        YamlMappingNode m => CloneMap(m),
        _ => new YamlScalarNode(null),
    };

    static YamlMappingNode CloneMap(YamlMappingNode m)
    {
        var copy = new YamlMappingNode { Style = m.Style };
        foreach (var (k, v) in m.Children) copy.Add(Clone(k), Clone(v));
        return copy;
    }

    /// <summary>The value as JSON (extra-vars files): plain scalars typed the YAML 1.1 way, everything else a string.</summary>
    public static void WriteJson(System.Text.Json.Utf8JsonWriter w, YamlNode? node)
    {
        switch (node)
        {
            case null:
                w.WriteNullValue();
                break;
            case YamlScalarNode s when IsNull(s) || s.Style == ScalarStyle.Plain && s.Value is "~" or "null" or "Null" or "NULL":
                w.WriteNullValue();
                break;
            case YamlScalarNode s when s.Style == ScalarStyle.Plain && Bool(s.Value) is { } b && s.Value!.Length > 1:
                w.WriteBooleanValue(b);
                break;
            case YamlScalarNode s when s.Style == ScalarStyle.Plain && long.TryParse(s.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l):
                w.WriteNumberValue(l);
                break;
            case YamlScalarNode s when s.Style == ScalarStyle.Plain && double.TryParse(s.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d):
                w.WriteNumberValue(d);
                break;
            case YamlScalarNode s:
                w.WriteStringValue(s.Value);
                break;
            case YamlSequenceNode q:
                w.WriteStartArray();
                foreach (var item in q.Children) WriteJson(w, item);
                w.WriteEndArray();
                break;
            case YamlMappingNode m:
                w.WriteStartObject();
                foreach (var (k, v) in m.Children)
                {
                    w.WritePropertyName(Scalar(k) ?? "");
                    WriteJson(w, v);
                }
                w.WriteEndObject();
                break;
        }
    }
}
