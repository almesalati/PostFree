using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using PostFree.Core.Import;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace PostFree.Core.Tools;

/// <summary>JSON formatting, JSON ↔ YAML / XML / CSV / query string conversion, and a structural JSON diff.</summary>
static partial class Converters
{
    const int MaxDepth = 256;
    internal static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = MaxDepth };
    internal static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true, NewLine = "\n", MaxDepth = MaxDepth, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static JsonDocument Parse(string json) => JsonDocument.Parse(json, Lenient);
    static string Show(JsonNode? node) => node?.ToJsonString(Indented) ?? "null";

    // ---- format ----

    /// <summary>Re-writes JSON: indented with <paramref name="indent"/> (0: minified, '\t' indents with tabs), keys optionally
    /// sorted (ordinal). Numbers keep their original text.</summary>
    internal static string Format(string json, int indent, char indentChar = ' ', bool sort = false)
    {
        using var doc = Parse(json);
        return Format(doc.RootElement, indent, indentChar, sort, json.Length + 256);
    }

    internal static string Format(JsonElement e, int indent, char indentChar = ' ', bool sort = false, int capacity = 256)
    {
        var buffer = new ArrayBufferWriter<byte>(capacity);
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = indent > 0, IndentSize = Math.Max(1, indent), IndentCharacter = indentChar, NewLine = "\n",
            MaxDepth = MaxDepth, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            if (sort) WriteSorted(w, e);
            else e.WriteTo(w);
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);

        static void WriteSorted(Utf8JsonWriter w, JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    w.WriteStartObject();
                    foreach (var p in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        w.WritePropertyName(p.Name);
                        WriteSorted(w, p.Value);
                    }
                    w.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    w.WriteStartArray();
                    foreach (var item in e.EnumerateArray()) WriteSorted(w, item);
                    w.WriteEndArray();
                    break;
                default:
                    e.WriteTo(w);
                    break;
            }
        }
    }

    /// <summary>Text as a JSON string literal, quotes included.</summary>
    internal static string Quote(string text)
    {
        var buffer = new ArrayBufferWriter<byte>(text.Length + 16);
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            w.WriteStringValue(text);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>The text of a JSON string literal; the surrounding quotes are optional.</summary>
    internal static string Unquote(string literal)
    {
        var t = literal.Trim();
        if (t.Length < 2 || t[0] != '"' || t[^1] != '"') t = "\"" + t + "\"";
        using var doc = JsonDocument.Parse(t);
        return doc.RootElement.GetString() ?? "";
    }

    // ---- YAML ----

    internal static string JsonToYaml(string json)
    {
        using var doc = Parse(json);
        var sw = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var emitter = new Emitter(sw, 2, int.MaxValue);
        emitter.Emit(new StreamStart());
        emitter.Emit(new DocumentStart());
        Emit(emitter, doc.RootElement);
        emitter.Emit(new DocumentEnd(isImplicit: true));
        emitter.Emit(new StreamEnd());
        return sw.ToString().TrimEnd('\n');

        static void Emit(IEmitter e, JsonElement v)
        {
            switch (v.ValueKind)
            {
                case JsonValueKind.Object:
                    var emptyObject = !v.EnumerateObject().Any();
                    e.Emit(new MappingStart(AnchorName.Empty, TagName.Empty, true, emptyObject ? MappingStyle.Flow : MappingStyle.Block));
                    foreach (var p in v.EnumerateObject())
                    {
                        e.Emit(String(p.Name));
                        Emit(e, p.Value);
                    }
                    e.Emit(new MappingEnd());
                    break;
                case JsonValueKind.Array:
                    e.Emit(new SequenceStart(AnchorName.Empty, TagName.Empty, true, v.GetArrayLength() == 0 ? SequenceStyle.Flow : SequenceStyle.Block));
                    foreach (var item in v.EnumerateArray()) Emit(e, item);
                    e.Emit(new SequenceEnd());
                    break;
                case JsonValueKind.String:
                    e.Emit(String(v.GetString()!));
                    break;
                default: // numbers keep their text; true, false, null
                    e.Emit(new Scalar(AnchorName.Empty, TagName.Empty, v.GetRawText(), ScalarStyle.Plain, true, false));
                    break;
            }
        }

        // the emitter quotes what can't be plain (": ", a leading "#"...); strings that would read back as another type are quoted here
        static Scalar String(string s) => new(AnchorName.Empty, TagName.Empty, s,
            ReadsAsNonString(s) ? ScalarStyle.DoubleQuoted : s.Contains('\n') ? ScalarStyle.Literal : ScalarStyle.Any, true, true);
    }

    /// <summary>Whether a plain scalar would be read as null, a bool or a number (YAML 1.2 core schema, plus the 1.1 booleans
    /// older parsers still apply).</summary>
    static bool ReadsAsNonString(string s)
    {
        if (s.Length == 0) return true;
        if (s.Length <= 5 && s.ToLowerInvariant() is "~" or "null" or "true" or "false" or "yes" or "no" or "on" or "off" or "y" or "n"
            or ".inf" or "-.inf" or "+.inf" or ".nan") return true;
        var c = s[0];
        return (char.IsAsciiDigit(c) || c is '-' or '+' or '.')
            && (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _) || s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || s.StartsWith("0o", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>YAML (core schema) as JSON, key order kept; a multi-document stream becomes an array of its documents.</summary>
    internal static string YamlToJson(string yaml)
    {
        try
        {
            var docs = Documents(yaml);
            return docs.Count == 1 ? Show(Yaml.ToJson(docs[0])) : Show(new JsonArray([.. docs.Select(Yaml.ToJson)]));
        }
        catch (YamlException ex) { throw new FormatException($"Invalid YAML (line {ex.Start.Line}): {ex.Message}", ex); }
        // the scanner throws this, without a position, on some malformed flow collections
        catch (InvalidOperationException ex) { throw new FormatException("Invalid YAML: check for an unclosed bracket, brace or quote.", ex); }
    }

    /// <summary>The text of each document. <see cref="Yaml.ToJson"/> reads only the first one, so a stream is cut at the
    /// document boundaries the parser reports.</summary>
    // NOTE: a document's %TAG directives are not carried into the cut-out text, so custom tag handles in a later document
    // fail to resolve; read all documents with one parser if that matters.
    static List<string> Documents(string yaml)
    {
        // one document unless a line starts a new one ("---" after the start, or "..." ending one)
        if (!yaml.AsSpan(Math.Min(1, yaml.Length)).Contains("\n---", StringComparison.Ordinal) && !yaml.Contains("\n...", StringComparison.Ordinal)) return [yaml];
        var parser = new Parser(new StringReader(yaml));
        parser.Consume<StreamStart>();
        var docs = new List<string>();
        while (parser.TryConsume<DocumentStart>(out var start))
        {
            parser.SkipThisAndNestedEvents();
            var end = parser.Consume<DocumentEnd>();
            docs.Add(yaml[(int)start.Start.Index..(int)end.End.Index]);
        }
        return docs.Count == 0 ? [yaml] : docs;
    }

    // ---- XML ----

    /// <summary>
    /// JSON as XML: keys are elements, <c>@name</c> keys attributes and <c>#text</c> the text; an array repeats its key's element
    /// (a top-level or nested array's items are <c>&lt;item&gt;</c>), null is an empty element. Without <paramref name="root"/>,
    /// an object with a single key is that element, anything else is wrapped in <c>&lt;root&gt;</c>.
    /// </summary>
    internal static string JsonToXml(string json, string root)
    {
        using var doc = Parse(json);
        var value = doc.RootElement;
        var name = root.Trim();
        if (name.Length == 0)
        {
            name = "root";
            if (value.ValueKind == JsonValueKind.Object && value.EnumerateObject().ToList() is [var only]
                && only.Name.Length > 0 && only.Name[0] is not ('@' or '#') && only.Value.ValueKind != JsonValueKind.Array)
                (name, value) = (only.Name, only.Value);
        }
        var sb = new StringBuilder();
        using (var w = XmlWriter.Create(sb, new XmlWriterSettings { Indent = true, IndentChars = "  ", NewLineChars = "\n", OmitXmlDeclaration = true }))
            WriteElement(w, name, value);
        return sb.ToString();

        static void WriteElement(XmlWriter w, string name, JsonElement value)
        {
            w.WriteStartElement(XmlConvert.EncodeLocalName(name));
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var p in value.EnumerateObject())
                        if (p.Name.StartsWith('@')) w.WriteAttributeString(XmlConvert.EncodeLocalName(p.Name[1..]), Text(p.Value));
                    foreach (var p in value.EnumerateObject())
                    {
                        if (p.Name.StartsWith('@')) continue;
                        if (p.Name == "#text") w.WriteString(Text(p.Value));
                        else if (p.Value.ValueKind == JsonValueKind.Array) foreach (var item in p.Value.EnumerateArray()) WriteElement(w, p.Name, item);
                        else WriteElement(w, p.Name, p.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in value.EnumerateArray()) WriteElement(w, "item", item);
                    break;
                case JsonValueKind.Null:
                    break;
                default:
                    w.WriteString(Text(value));
                    break;
            }
            w.WriteEndElement();
        }

        static string Text(JsonElement v) => v.ValueKind switch { JsonValueKind.String => v.GetString()!, JsonValueKind.Null => "", _ => v.GetRawText() };
    }

    /// <summary>
    /// XML as JSON, the reverse of <see cref="JsonToXml"/>: <c>{"root": …}</c>; attributes as <c>@name</c>, text beside them or
    /// child elements as <c>#text</c>, repeated child elements as an array, an empty element (<c>&lt;a/&gt;</c>) as null.
    /// Values are strings: XML has no types.
    /// </summary>
    // NOTE: names lose their namespace (local names only, xmlns declarations dropped) and the interleaving of different child
    // elements is not kept; add an "ordered" mode (arrays of single-key objects) if documents depend on that.
    internal static string XmlToJson(string xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true, IgnoreWhitespace = true,
        };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        var root = XDocument.Load(reader).Root ?? throw new FormatException("The XML has no root element.");
        return Show(new JsonObject { [Name(root.Name)] = Convert(root) });

        static JsonNode? Convert(XElement e)
        {
            if (!e.HasAttributes && !e.HasElements) return e.IsEmpty ? null : JsonValue.Create(e.Value);
            var o = new JsonObject();
            foreach (var a in e.Attributes())
                if (!a.IsNamespaceDeclaration) o["@" + Name(a.Name)] = a.Value;
            foreach (var group in e.Elements().GroupBy(c => c.Name.LocalName))
            {
                var items = group.ToList();
                o[Name(items[0].Name)] = items.Count == 1 ? Convert(items[0]) : new JsonArray([.. items.Select(Convert)]);
            }
            var text = string.Concat(e.Nodes().OfType<XText>().Select(t => t.Value)).Trim();
            if (text.Length > 0) o["#text"] = text;
            return o;
        }

        static string Name(XName name) => XmlConvert.DecodeName(name.LocalName);
    }

    // ---- CSV ----

    internal static char Delimiter(string option) => option switch { "Tab" => '\t', ";" => ';', "|" => '|', _ => ',' };

    /// <summary>An array of objects (or one object) as CSV rows: a header of every key in first-seen order, nested objects
    /// flattened to dotted keys, arrays as their JSON text, null as an empty field.</summary>
    internal static string JsonToCsv(string json, char delimiter)
    {
        using var doc = Parse(json);
        var root = doc.RootElement;
        var columns = new List<string>();
        var index = new Dictionary<string, int>();
        var rows = new List<Dictionary<int, string>>();
        foreach (var item in root.ValueKind == JsonValueKind.Array ? root.EnumerateArray() : (IEnumerable<JsonElement>)[root])
        {
            var row = new Dictionary<int, string>();
            Flatten(item, "");
            rows.Add(row);

            void Flatten(JsonElement v, string key)
            {
                if (v.ValueKind == JsonValueKind.Object && (key.Length == 0 || v.EnumerateObject().Any()))
                {
                    foreach (var p in v.EnumerateObject()) Flatten(p.Value, key.Length == 0 ? p.Name : key + "." + p.Name);
                    return;
                }
                if (key.Length == 0) key = "value";
                if (!index.TryGetValue(key, out var column)) { index[key] = column = columns.Count; columns.Add(key); }
                row[column] = v.ValueKind switch
                {
                    JsonValueKind.String => v.GetString()!,
                    JsonValueKind.Null => "",
                    JsonValueKind.Object or JsonValueKind.Array => Format(v, 0),
                    _ => v.GetRawText(),
                };
            }
        }
        var sb = new StringBuilder();
        sb.AppendJoin(delimiter, columns.Select(c => TextTools.CsvQuote(c, delimiter))).Append('\n');
        foreach (var row in rows)
        {
            for (var c = 0; c < columns.Count; c++)
            {
                if (c > 0) sb.Append(delimiter);
                if (row.TryGetValue(c, out var value)) sb.Append(TextTools.CsvQuote(value, delimiter));
            }
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>RFC 4180 rows: quoted fields, "" escapes, line breaks inside quotes, CRLF or LF. Blank lines are skipped.</summary>
    // Like CollectionRunner.ParseCsv, which reads only commas and returns dictionaries (losing column order and duplicates).
    internal static List<List<string>> ParseCsv(string text, char delimiter)
    {
        List<List<string>> rows = [];
        List<string> row = [];
        var field = new StringBuilder();
        var quoted = false;
        text = text.TrimStart((char)0xFEFF);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"') field.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == delimiter) { row.Add(field.ToString()); field.Clear(); }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString());
                field.Clear();
                rows.Add(row);
                row = [];
            }
            else field.Append(c);
        }
        if (quoted) throw new FormatException("A quoted field is not closed.");
        if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add(row); }
        rows.RemoveAll(r => r is [""]);
        return rows;
    }

    /// <param name="header">The first row names the columns (objects); else every row is an array.</param>
    /// <param name="nested">Dotted column names (<c>address.city</c>) become nested objects.</param>
    /// <param name="infer">Numbers, true/false, JSON arrays and objects become typed values, an empty field null.</param>
    internal static string CsvToJson(string csv, char delimiter, bool header, bool nested, bool infer)
    {
        var rows = ParseCsv(csv, delimiter);
        var result = new JsonArray();
        if (!header)
        {
            foreach (var row in rows) result.Add(new JsonArray([.. row.Select(v => Value(v, infer))]));
            return Show(result);
        }
        if (rows.Count == 0) return "[]";
        var names = rows[0];
        foreach (var row in rows.Skip(1))
        {
            var o = new JsonObject();
            for (var i = 0; i < names.Count; i++)
                Set(o, names[i], Value(i < row.Count ? row[i] : "", infer), nested);
            result.Add(o);
        }
        return Show(result);

        static void Set(JsonObject o, string key, JsonNode? value, bool nested)
        {
            var parts = nested && key.Contains('.') ? key.Split('.') : null;
            if (parts is null || parts.Any(p => p.Length == 0)) { o[key] = value; return; }
            var target = o;
            foreach (var part in parts[..^1])
            {
                if (!target.TryGetPropertyValue(part, out var child)) target[part] = child = new JsonObject();
                if (child is not JsonObject next) { o[key] = value; return; } // "a" is a value already: keep the dotted key
                target = next;
            }
            target[parts[^1]] = value;
        }
    }

    static JsonNode? Value(string text, bool infer)
    {
        if (!infer) return JsonValue.Create(text);
        if (text.Length == 0) return null;
        if (text is "true" or "false") return JsonValue.Create(text == "true");
        if (text is "null") return null;
        if (JsonNumber().IsMatch(text) || (text[0] is '[' or '{' && text[^1] is ']' or '}'))
        {
            try { return JsonNode.Parse(text); }
            catch (JsonException) { }
        }
        return JsonValue.Create(text);
    }

    [GeneratedRegex(@"^-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?$")]
    private static partial Regex JsonNumber();

    // ---- query string ----

    /// <summary>A JSON object as a query string. With <paramref name="brackets"/> nested objects and arrays use <c>a[b]=1</c>
    /// and <c>a[0]=x</c>; without, an array repeats its key and a nested object is its JSON text.</summary>
    internal static string JsonToQuery(string json, bool brackets)
    {
        using var doc = Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new FormatException("A query string is built from a JSON object.");
        var parts = new List<string>();
        foreach (var p in doc.RootElement.EnumerateObject()) Add(Uri.EscapeDataString(p.Name), p.Value);
        return string.Join('&', parts);

        void Add(string key, JsonElement v)
        {
            switch (v.ValueKind)
            {
                case JsonValueKind.Object when brackets:
                    foreach (var p in v.EnumerateObject()) Add(key + "[" + Uri.EscapeDataString(p.Name) + "]", p.Value);
                    break;
                case JsonValueKind.Array:
                    var i = 0;
                    foreach (var item in v.EnumerateArray()) Add(brackets ? key + "[" + i++.ToString(CultureInfo.InvariantCulture) + "]" : key, item);
                    break;
                case JsonValueKind.Null:
                    parts.Add(key + "=");
                    break;
                default:
                    parts.Add(key + "=" + Uri.EscapeDataString(v.ValueKind == JsonValueKind.String ? v.GetString()! : Format(v, 0)));
                    break;
            }
        }
    }

    /// <summary>A query string (a leading "?" or a whole URL is fine) as a JSON object of strings. A repeated key becomes an
    /// array; with <paramref name="brackets"/> <c>a[b]=1</c> nests, <c>a[]=x</c> appends and <c>a[0]=x</c> indexes.</summary>
    internal static string QueryToJson(string query, bool brackets)
    {
        var q = query.Trim();
        if (q.IndexOf('#') is var hash and >= 0) q = q[..hash];
        if (q.IndexOf('?') is var mark and >= 0) q = q[(mark + 1)..];
        var root = new JsonObject();
        foreach (var pair in q.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = pair.IndexOf('=');
            string key = Decode(eq < 0 ? pair : pair[..eq]), value = eq < 0 ? "" : Decode(pair[(eq + 1)..]);
            var open = key.IndexOf('[');
            if (!brackets || open <= 0 || !key.EndsWith(']') || !SetPath(root, key, open, value)) Append(root, key, value);
        }
        return Show(root);

        static string Decode(string s) => Uri.UnescapeDataString(s.Replace('+', ' '));

        static void Append(JsonObject o, string key, string value)
        {
            if (!o.TryGetPropertyValue(key, out var existing)) o[key] = value;
            else if (existing is JsonArray array) array.Add(value);
            else o[key] = new JsonArray(existing?.DeepClone(), value);
        }

        // false when the path runs into a value already set some other way: the caller then keeps the key as it is
        static bool SetPath(JsonObject root, string key, int open, string value)
        {
            List<string> segments = [key[..open]];
            for (var i = open; i < key.Length;)
            {
                if (key[i] != '[') return false;
                var close = key.IndexOf(']', i);
                if (close < 0) return false;
                segments.Add(key[(i + 1)..close]);
                i = close + 1;
            }
            JsonNode container = root;
            for (var s = 0; s < segments.Count; s++)
            {
                var last = s == segments.Count - 1;
                JsonNode? child = last ? JsonValue.Create(value)
                    : segments[s + 1] is var next && (next.Length == 0 || next.All(char.IsAsciiDigit)) ? new JsonArray() : new JsonObject();
                switch (container)
                {
                    case JsonObject o:
                        if (!last && o.TryGetPropertyValue(segments[s], out var existing)) child = existing;
                        else if (last && o.ContainsKey(segments[s])) return false;
                        else o[segments[s]] = child;
                        break;
                    case JsonArray a:
                        // "" appends; an index past the end appends too (sparse indexes are compacted)
                        if (int.TryParse(segments[s], NumberStyles.None, CultureInfo.InvariantCulture, out var at) && at < a.Count)
                        {
                            if (last) return false;
                            child = a[at];
                        }
                        else a.Add(child);
                        break;
                }
                if (!last)
                {
                    if (child is not (JsonObject or JsonArray)) return false;
                    container = child;
                }
            }
            return true;
        }
    }

    // ---- diff ----

    internal enum Change { Added, Removed, Changed }
    internal sealed record JsonChange(Change Kind, string Path, string? Old, string? New);
    const int MaxChanges = 10_000, MaxShown = 200;

    /// <summary>Paths (JSONPath, <c>$.a.b[0]</c>) added, removed or changed from <paramref name="left"/> to <paramref name="right"/>.
    /// Objects compare by key, arrays by index.</summary>
    // NOTE: arrays compare position by position, so an item inserted at the front shows every later item as changed; match
    // items by an id key or an LCS if that becomes a common complaint.
    internal static List<JsonChange> Diff(JsonNode? left, JsonNode? right)
    {
        var changes = new List<JsonChange>();
        Compare(left, right, "$");
        return changes;

        void Compare(JsonNode? a, JsonNode? b, string path)
        {
            if (changes.Count >= MaxChanges) return;
            if (a is JsonObject oa && b is JsonObject ob)
            {
                foreach (var (key, value) in oa)
                {
                    if (ob.TryGetPropertyValue(key, out var other)) Compare(value, other, Child(path, key));
                    else changes.Add(new(Change.Removed, Child(path, key), Short(value), null));
                }
                foreach (var (key, value) in ob)
                    if (!oa.ContainsKey(key)) changes.Add(new(Change.Added, Child(path, key), null, Short(value)));
                return;
            }
            if (a is JsonArray aa && b is JsonArray ab)
            {
                for (var i = 0; i < Math.Max(aa.Count, ab.Count) && changes.Count < MaxChanges; i++)
                {
                    var p = path + "[" + i.ToString(CultureInfo.InvariantCulture) + "]";
                    if (i >= aa.Count) changes.Add(new(Change.Added, p, null, Short(ab[i])));
                    else if (i >= ab.Count) changes.Add(new(Change.Removed, p, Short(aa[i]), null));
                    else Compare(aa[i], ab[i], p);
                }
                return;
            }
            if (!JsonNode.DeepEquals(a, b)) changes.Add(new(Change.Changed, path, Short(a), Short(b)));
        }

        static string Child(string path, string key) =>
            key.Length > 0 && (char.IsLetter(key[0]) || key[0] is '_' or '$') && key.All(c => char.IsLetterOrDigit(c) || c is '_' or '$')
                ? path + "." + key
                : path + "['" + key.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "']";

        static string Short(JsonNode? node)
        {
            var text = node?.ToJsonString(Compact) ?? "null";
            return text.Length <= MaxShown ? text : string.Concat(text.AsSpan(0, MaxShown), "…");
        }
    }

    static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, MaxDepth = MaxDepth };

    internal static ToolResult DiffResult(string left, string right)
    {
        var a = JsonNode.Parse(left, documentOptions: Lenient);
        JsonNode? b;
        try { b = JsonNode.Parse(right, documentOptions: Lenient); }
        catch (JsonException ex) { throw new FormatException("The second JSON is not valid: " + ex.Message, ex); }
        var changes = Diff(a, b);
        if (changes.Count == 0) return new("No differences.", [new("Added", "0"), new("Removed", "0"), new("Changed", "0")]);

        var sb = new StringBuilder();
        sb.Append(changes.Count(c => c.Kind == Change.Added)).Append(" added, ")
          .Append(changes.Count(c => c.Kind == Change.Removed)).Append(" removed, ")
          .Append(changes.Count(c => c.Kind == Change.Changed)).Append(" changed")
          .Append(changes.Count >= MaxChanges ? $" (stopped at {MaxChanges})" : "").Append('\n');
        var fields = new List<KeyValuePair<string, string>>(changes.Count);
        foreach (var c in changes)
        {
            var (mark, text) = c.Kind switch
            {
                Change.Added => ('+', c.New!),
                Change.Removed => ('-', c.Old!),
                _ => ('~', $"{c.Old} → {c.New}"),
            };
            sb.Append(mark).Append(' ').Append(c.Path).Append(": ").Append(text).Append('\n');
            fields.Add(new(c.Path, $"{c.Kind.ToString().ToLowerInvariant()}: {text}"));
        }
        return new(sb.ToString().TrimEnd('\n'), fields);
    }
}
