using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Google.Protobuf.Reflection;
using PostFree.Core.Scripting;
using PostFree.Core.Text;

namespace PostFree.Core.Grpc;

/// <summary>A field of <see cref="GrpcTypeDoc"/>: JSON name, type label ("repeated Inner", "map&lt;string, int32&gt;"), number, comments.</summary>
public sealed record GrpcFieldDoc(string Name, string Type, int Number, string? Doc);

/// <summary>A message type with its fields, for the field reference panel.</summary>
public sealed record GrpcTypeDoc(string Name, string? Doc, IReadOnlyList<GrpcFieldDoc> Fields);

/// <summary>
/// Field suggestions at a caret. Accepting one replaces <see cref="Start"/>..caret with the item's Insert; when <see cref="InString"/>,
/// the insert closes the string itself, so a closing quote right after the caret (an auto-inserted pair) is replaced too.
/// </summary>
public sealed record GrpcCompletion(int Start, bool InString, IReadOnlyList<CompletionItem> Items)
{
    public static GrpcCompletion Empty { get; } = new(0, false, []);
}

/// <summary>Message-editor helpers driven by a request <see cref="MessageDescriptor"/>: skeleton JSON, field completion, validation, field docs.</summary>
public static partial class GrpcTemplate
{
    static readonly JsonReaderOptions ReaderOptions = new() { AllowMultipleValues = true, CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    // ---------- skeleton ----------

    /// <summary>
    /// Every field at its default: enums as their first name, nested messages filled, repeated fields with one element, maps empty.
    /// A oneof shows its first member, with a comment naming the others. A type already being expanded (recursion) becomes
    /// <c>null</c> (singular) or <c>[]</c> (repeated).
    /// </summary>
    public static string Skeleton(MessageDescriptor md)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            WriteMessage(w, md, []);
        // Utf8JsonWriter puts a comment after the previous value's comma position ("{}\n  /* c */,"): move it to its own line comment.
        return OneofComment().Replace(Encoding.UTF8.GetString(ms.ToArray()).Replace("\r\n", "\n", StringComparison.Ordinal), "$4\n$2// $3");
    }

    [GeneratedRegex(@"(\n)([ ]*)/\* (.*?) \*/(,?)")]
    private static partial Regex OneofComment();

    static void WriteMessage(Utf8JsonWriter w, MessageDescriptor md, HashSet<string> path)
    {
        if (GrpcCodec.WellKnown.ContainsKey(md.FullName))
        {
            switch (md.FullName)
            {
                case "google.protobuf.Timestamp": w.WriteStringValue("1970-01-01T00:00:00Z"); break;
                case "google.protobuf.Duration": w.WriteStringValue("0s"); break;
                case "google.protobuf.FieldMask": w.WriteStringValue(""); break;
                case "google.protobuf.Struct" or "google.protobuf.Empty": w.WriteStartObject(); w.WriteEndObject(); break;
                case "google.protobuf.ListValue": w.WriteStartArray(); w.WriteEndArray(); break;
                default: w.WriteNullValue(); break; // Value and wrappers
            }
            return;
        }
        path.Add(md.FullName);
        w.WriteStartObject();
        foreach (var f in md.Fields.InDeclarationOrder())
        {
            if (f.RealContainingOneof is { } oneof)
            {
                if (oneof.Fields[0] != f) continue;
                w.WriteCommentValue($" oneof {oneof.Name}: {string.Join(" | ", oneof.Fields.Select(x => x.JsonName))} ");
            }
            w.WritePropertyName(f.JsonName);
            var recursive = f.FieldType == FieldType.Message && path.Contains(f.MessageType.FullName);
            if (f.IsMap) { w.WriteStartObject(); w.WriteEndObject(); }
            else if (f.IsRepeated)
            {
                w.WriteStartArray();
                if (!recursive) WriteValue(w, f, path);
                w.WriteEndArray();
            }
            else if (recursive) w.WriteNullValue();
            else WriteValue(w, f, path);
        }
        w.WriteEndObject();
        path.Remove(md.FullName);
    }

    static void WriteValue(Utf8JsonWriter w, FieldDescriptor f, HashSet<string> path)
    {
        if (f.FieldType == FieldType.Message) WriteMessage(w, f.MessageType, path);
        else if (GrpcCodec.Default(f) is { } node) node.WriteTo(w);
        else w.WriteNullValue();
    }

    // ---------- completion ----------

    sealed class Frame
    {
        public bool IsObject;
        /// <summary>Object frames of a message type.</summary>
        public MessageDescriptor? Message;
        /// <summary>Array frames: the repeated field. Map objects: the map field.</summary>
        public FieldDescriptor? Field;
        public string? Key;
        public bool InValue;
        public readonly HashSet<string> Seen = [];

        /// <summary>The field whose value comes next in this container.</summary>
        public FieldDescriptor? ValueField() =>
            !IsObject ? Field
            : Field is { IsMap: true } map ? map.MessageType.FindFieldByNumber(2)
            : Message is not null && Key is not null ? Find(Message, Key) : null;
    }

    /// <summary>Field names (keys) or enum / bool values (values) at <paramref name="caret"/>, for the message path the caret is in.</summary>
    /// <remarks>A small scanner over the text before the caret (strings, comments, <c>{{variables}}</c>, several top-level values); no JSON parser.</remarks>
    public static GrpcCompletion Complete(MessageDescriptor root, string text, int caret)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        var stack = new List<Frame>();
        Frame? Top() => stack.Count > 0 ? stack[^1] : null;

        for (var i = 0; i < caret;)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < caret && text[i + 1] == '/') { i = LineEnd(text, i); continue; }
            if (c == '/' && i + 1 < caret && text[i + 1] == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0 || end + 2 > caret) return GrpcCompletion.Empty; // inside a comment
                i = end + 2;
                continue;
            }
            if (c == '{' && i + 1 < text.Length && text[i + 1] == '{')
            {
                var end = text.IndexOf("}}", i + 2, StringComparison.Ordinal);
                if (end < 0 || end + 2 > caret) return GrpcCompletion.Empty; // inside a variable
                i = end + 2;
                continue;
            }
            switch (c)
            {
                case '"':
                    var close = StringEnd(text, i, caret);
                    var top = Top();
                    if (close < 0) return top is null ? GrpcCompletion.Empty : Suggest(top, i + 1, text[(i + 1)..caret], inString: true);
                    if (top is { IsObject: true, InValue: false })
                    {
                        top.Key = Unescape(text[(i + 1)..close]);
                        top.Seen.Add(top.Key);
                    }
                    i = close + 1;
                    continue;
                case '{':
                case '[':
                    var parent = Top();
                    var vf = parent?.ValueField();
                    var frame = new Frame { IsObject = c == '{' };
                    if (c == '[') frame.Field = vf is { IsRepeated: true, IsMap: false } ? vf : null;
                    else if (parent is null) frame.Message = root;
                    else if (vf is { IsMap: true } && parent.IsObject) frame.Field = vf;
                    else if (vf is { FieldType: FieldType.Message } && !GrpcCodec.WellKnown.ContainsKey(vf.MessageType.FullName)) frame.Message = vf.MessageType;
                    stack.Add(frame);
                    break;
                case '}':
                case ']':
                    if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                    break;
                case ':':
                    if (Top() is { IsObject: true } o) o.InValue = true;
                    break;
                case ',':
                    if (Top() is { IsObject: true } p) (p.InValue, p.Key) = (false, null);
                    break;
                default:
                    var start = i;
                    while (i < caret && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '-' or '.' or '+')) i++;
                    if (i == start) { i++; continue; }
                    if (i == caret && Top() is { } t) return Suggest(t, start, text[start..caret], inString: false);
                    continue;
            }
            i++;
        }
        return Top() is { } last ? Suggest(last, caret, "", inString: false) : GrpcCompletion.Empty;
    }

    static GrpcCompletion Suggest(Frame frame, int start, string typed, bool inString)
    {
        var items = new List<CompletionItem>();
        string q(string s) => inString ? s + "\"" : "\"" + s + "\"";
        if (frame is { IsObject: true, InValue: false })
        {
            if (frame.Message is not { } md) return GrpcCompletion.Empty;
            foreach (var f in md.Fields.InDeclarationOrder())
            {
                if (frame.Seen.Contains(f.JsonName) || frame.Seen.Contains(f.Name)) continue;
                if (f.RealContainingOneof is { } o && o.Fields.Any(x => frame.Seen.Contains(x.JsonName) || frame.Seen.Contains(x.Name))) continue;
                var (value, caretInValue) = ValueSnippet(f);
                var insert = q(f.JsonName) + ": " + value;
                items.Add(new(f.JsonName, CompletionKind.Property, insert, insert.Length - value.Length + caretInValue,
                    $"{TypeLabel(f)} {f.Name} = {f.FieldNumber}", Doc(f)));
            }
        }
        else
        {
            var f = frame.ValueField();
            if (f?.FieldType == FieldType.Enum)
                foreach (var v in f.EnumType.Values)
                {
                    var insert = q(v.Name);
                    items.Add(new(v.Name, CompletionKind.Property, insert, insert.Length, $"{f.EnumType.Name} = {v.Number}", Comments(v)));
                }
            else if (f?.FieldType == FieldType.Bool && !inString)
                foreach (var b in new[] { "true", "false" }) items.Add(new(b, CompletionKind.Property, b, b.Length, "bool", null));
        }
        var ranked = typed.Length == 0 ? items
            : [.. items.Where(x => x.Label.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
                .Concat(items.Where(x => !x.Label.StartsWith(typed, StringComparison.OrdinalIgnoreCase) && FuzzyMatch.Score(typed, x.Label) >= 0))];
        return ranked.Count == 0 ? GrpcCompletion.Empty : new(start, inString, ranked);
    }

    /// <summary>Default value text after a key, and where the caret goes in it.</summary>
    static (string Value, int Caret) ValueSnippet(FieldDescriptor f) =>
        f.IsMap ? ("{}", 1)
        : f.IsRepeated ? ("[]", 1)
        : f.FieldType == FieldType.Message ? GrpcCodec.WellKnown.ContainsKey(f.MessageType.FullName) ? ("null", 4) : ("{}", 1)
        : f.FieldType is FieldType.String or FieldType.Bytes ? ("\"\"", 1)
        : GrpcCodec.Default(f)?.ToJsonString() is { } s ? (s, s.Length) : ("null", 4);

    static int LineEnd(string text, int i)
    {
        var n = text.IndexOf('\n', i);
        return n < 0 ? text.Length : n + 1;
    }

    /// <summary>Index of the closing quote of the string opening at <paramref name="open"/>, or -1 when it is still open at <paramref name="limit"/>.</summary>
    static int StringEnd(string text, int open, int limit)
    {
        for (var i = open + 1; i < limit; i++)
        {
            if (text[i] == '\\') i++;
            else if (text[i] == '"') return i;
            else if (text[i] == '\n') return -1;
        }
        return -1;
    }

    static string Unescape(string s)
    {
        if (!s.Contains('\\', StringComparison.Ordinal)) return s;
        try
        {
            using var doc = JsonDocument.Parse("\"" + s + "\"");
            return doc.RootElement.GetString() ?? s;
        }
        catch (JsonException) { return s; }
    }

    static FieldDescriptor? Find(MessageDescriptor md, string name) =>
        md.FindFieldByName(name) ?? md.Fields.InDeclarationOrder().FirstOrDefault(x => x.JsonName == name);

    // ---------- validation ----------

    /// <summary>
    /// Unknown fields and wrong value types, as "path: problem" (paths use the keys as written, e.g. <c>$.items[0].name</c>).
    /// Several top-level values (stream messages) are each checked. Invalid JSON gives one entry. Empty: valid.
    /// </summary>
    public static IReadOnlyList<string> Validate(MessageDescriptor md, string json, int max = 20)
    {
        var errors = new List<string>();
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json), ReaderOptions);
            var n = 0;
            while (reader.Read())
            {
                using var doc = JsonDocument.ParseValue(ref reader);
                CheckMessage(md, doc.RootElement, n++ == 0 ? "$" : $"$[{n - 1}]", errors, max);
            }
        }
        catch (JsonException e)
        {
            errors.Add("Invalid JSON: " + e.Message);
        }
        return errors.Count > max ? errors[..max] : errors;
    }

    static void CheckMessage(MessageDescriptor md, JsonElement el, string path, List<string> errors, int max)
    {
        // NOTE: well-known types (Timestamp, Struct, wrappers…) are checked by the encoder at send time, not here.
        if (errors.Count > max || GrpcCodec.WellKnown.ContainsKey(md.FullName)) return;
        if (el.ValueKind != JsonValueKind.Object) { errors.Add($"{path}: expected an object ({md.Name}), got {Kind(el)}"); return; }
        foreach (var prop in el.EnumerateObject())
        {
            var p = $"{path}.{prop.Name}";
            if (Find(md, prop.Name) is not { } f) { errors.Add($"{p}: unknown field in {md.Name}"); continue; }
            var v = prop.Value;
            if (v.ValueKind == JsonValueKind.Null) continue;
            if (f.IsMap)
            {
                if (v.ValueKind != JsonValueKind.Object) { errors.Add($"{p}: expected an object (map), got {Kind(v)}"); continue; }
                var valueField = f.MessageType.FindFieldByNumber(2);
                foreach (var e in v.EnumerateObject()) CheckValue(valueField, e.Value, $"{p}.{e.Name}", errors, max);
            }
            else if (f.IsRepeated)
            {
                if (v.ValueKind != JsonValueKind.Array) { errors.Add($"{p}: expected an array, got {Kind(v)}"); continue; }
                var i = 0;
                foreach (var item in v.EnumerateArray()) CheckValue(f, item, $"{p}[{i++}]", errors, max);
            }
            else CheckValue(f, v, p, errors, max);
        }
    }

    static void CheckValue(FieldDescriptor f, JsonElement v, string path, List<string> errors, int max)
    {
        if (f.FieldType == FieldType.Message) { CheckMessage(f.MessageType, v, path, errors, max); return; }
        var ok = f.FieldType switch
        {
            FieldType.String or FieldType.Bytes => v.ValueKind == JsonValueKind.String,
            FieldType.Bool => v.ValueKind is JsonValueKind.True or JsonValueKind.False || v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out _),
            FieldType.Enum => v.ValueKind == JsonValueKind.Number ? v.TryGetInt32(out _)
                : v.ValueKind == JsonValueKind.String && f.EnumType.FindValueByName(v.GetString()!) is not null,
            FieldType.Double or FieldType.Float => v.ValueKind == JsonValueKind.Number
                || v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out _),
            FieldType.UInt32 or FieldType.Fixed32 or FieldType.UInt64 or FieldType.Fixed64 => v.ValueKind == JsonValueKind.Number ? v.TryGetUInt64(out _)
                : v.ValueKind == JsonValueKind.String && ulong.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out _),
            _ => v.ValueKind == JsonValueKind.Number ? v.TryGetInt64(out _)
                : v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _),
        };
        if (ok) return;
        var expected = f.FieldType == FieldType.Enum
            ? $"one of {string.Join(", ", f.EnumType.Values.Take(6).Select(x => x.Name))}{(f.EnumType.Values.Count > 6 ? ", …" : "")}"
            : ScalarName(f.FieldType);
        errors.Add($"{path}: expected {expected}, got {Kind(v)}");
    }

    static string Kind(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "an array",
        JsonValueKind.String => $"\"{(v.GetString() is { Length: > 24 } s ? s[..24] + "…" : v.GetString())}\"",
        JsonValueKind.True or JsonValueKind.False => "a bool",
        _ => v.GetRawText(),
    };

    // ---------- docs ----------

    /// <summary><paramref name="md"/> then every message type its fields reach (well-known types and map entries left out).</summary>
    public static IReadOnlyList<GrpcTypeDoc> Describe(MessageDescriptor md)
    {
        var docs = new List<GrpcTypeDoc>();
        var seen = new HashSet<string>();
        var queue = new Queue<MessageDescriptor>([md]);
        while (queue.TryDequeue(out var m))
        {
            if (!seen.Add(m.FullName) || GrpcCodec.WellKnown.ContainsKey(m.FullName)) continue;
            docs.Add(new(m.FullName, Comments(m), [.. m.Fields.InDeclarationOrder().Select(f => new GrpcFieldDoc(f.JsonName, TypeLabel(f), f.FieldNumber, Doc(f)))]));
            foreach (var f in m.Fields.InDeclarationOrder())
                if ((f.IsMap ? f.MessageType.FindFieldByNumber(2) : f) is { FieldType: FieldType.Message } target) queue.Enqueue(target.MessageType);
        }
        return docs;
    }

    /// <summary>"repeated Inner", "map&lt;string, int32&gt;", "Color", "int64".</summary>
    public static string TypeLabel(FieldDescriptor f) =>
        f.IsMap ? $"map<{TypeName(f.MessageType.FindFieldByNumber(1))}, {TypeName(f.MessageType.FindFieldByNumber(2))}>"
        : f.IsRepeated ? "repeated " + TypeName(f)
        : TypeName(f);

    static string TypeName(FieldDescriptor f) => f.FieldType switch
    {
        FieldType.Message => f.MessageType.Name,
        FieldType.Enum => f.EnumType.Name,
        _ => ScalarName(f.FieldType),
    };

    static string ScalarName(FieldType t) => t.ToString().ToLowerInvariant();

    /// <summary>Source comments when the descriptors carry them, oneof membership, enum values.</summary>
    // NOTE: protobuf-net's .proto parser drops comments and most reflection servers send no source info, so comments rarely show.
    // Read them from the .proto text (or protoc's --include_source_info output) if field docs matter.
    static string? Doc(FieldDescriptor f)
    {
        var parts = new List<string>();
        if (Comments(f) is { } c) parts.Add(c);
        if (f.RealContainingOneof is { } o) parts.Add($"oneof {o.Name}: set only one of {string.Join(", ", o.Fields.Select(x => x.JsonName))}");
        if (f.FieldType == FieldType.Enum) parts.Add("Values: " + string.Join(", ", f.EnumType.Values.Select(v => v.Name)));
        return parts.Count == 0 ? null : string.Join("\n", parts);
    }

    static string? Comments(IDescriptor d) =>
        (d as DescriptorBase)?.Declaration is { } decl && $"{decl.LeadingComments}{decl.TrailingComments}".Trim() is { Length: > 0 } s ? s : null;
}
