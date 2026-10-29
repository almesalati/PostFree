using System.Text;
using System.Text.Json;
using PostFree.Core.Text;

namespace PostFree.Core.Tools;

/// <summary>
/// Types for a JSON sample: TypeScript interfaces, C# records, Go structs, Python dataclasses or TypedDicts, Java records,
/// Kotlin data classes, Rust serde structs, or a JSON Schema. The items of an array are merged into one shape: a key missing
/// from some items is optional, null beside another type is nullable, mixed types are "any". Nested types are named after
/// their key (<c>items</c> → <c>Item</c>) and identical shapes share one type. Types are listed dependencies first.
/// </summary>
static class TypeGenerator
{
    public static readonly string[] Languages = ["TypeScript", "C#", "Go", "Python", "Java", "Kotlin", "Rust", "JSON Schema"];
    const int MaxSampledItems = 1_000;

    /// <param name="detect">Mark optional and nullable fields; off, every field is required and non-null.</param>
    /// <param name="ints">Whole numbers get an integer type; off, every number is a float.</param>
    /// <param name="typedDict">Python: TypedDict instead of dataclasses.</param>
    public static string Generate(JsonElement sample, string language, string rootName = "Root", bool detect = true, bool ints = true, bool typedDict = false)
    {
        if (language == "JSON Schema") return JsonSchemaInference.Infer(sample);
        var shape = new Shape();
        shape.Add(sample);
        while (shape is { Array: true, Fields: null, Items: { } items }) shape = items; // a top-level array: its items are the root type
        var builder = new Builder(detect, ints);
        builder.Resolve(shape, string.IsNullOrWhiteSpace(rootName) ? "Root" : rootName);
        if (builder.Types.Count == 0) throw new FormatException("Types are generated from a JSON object or an array of objects.");
        var types = builder.Types;
        return (language switch
        {
            "TypeScript" => TypeScript(types),
            "C#" => CSharp(types),
            "Go" => Go(types),
            "Python" => typedDict ? PythonTypedDict(types) : PythonDataclass(types),
            "Java" => Java(types),
            "Kotlin" => Kotlin(types),
            "Rust" => Rust(types),
            _ => throw new ArgumentException($"Unknown language '{language}'."),
        }).TrimEnd('\n');
    }

    // ---- shapes: every value seen at one place in the sample ----

    sealed class Shape
    {
        public bool Null, Bool, Int, BigInt, Float, String, Array;
        public OrderedDictionary<string, Field>? Fields; // keys in first-seen order
        public int Objects;
        public Shape? Items;

        public void Add(JsonElement v)
        {
            switch (v.ValueKind)
            {
                case JsonValueKind.Null: Null = true; break;
                case JsonValueKind.True or JsonValueKind.False: Bool = true; break;
                case JsonValueKind.String: String = true; break;
                case JsonValueKind.Number:
                    if (v.TryGetInt64(out var n)) { Int = true; BigInt |= n is < int.MinValue or > int.MaxValue; }
                    else Float = true;
                    break;
                case JsonValueKind.Array:
                    Array = true;
                    Items ??= new();
                    foreach (var item in v.EnumerateArray().Take(MaxSampledItems)) Items.Add(item);
                    break;
                case JsonValueKind.Object:
                    Objects++;
                    Fields ??= [];
                    foreach (var p in v.EnumerateObject())
                    {
                        if (!Fields.TryGetValue(p.Name, out var f)) Fields[p.Name] = f = new();
                        f.Count++;
                        f.Shape.Add(p.Value);
                    }
                    break;
            }
        }
    }

    sealed class Field
    {
        public readonly Shape Shape = new();
        public int Count;
    }

    // ---- language-neutral types ----

    enum Kind { Any, Bool, Int, Long, Float, String, Object, Array }

    sealed record TypeRef(Kind Kind, bool Nullable = false, string? Name = null, TypeRef? Item = null)
    {
        public string Signature => $"{Kind}{(Nullable ? "?" : "")}{Name}<{Item?.Signature}>";
    }

    sealed record Prop(string Key, TypeRef Type, bool Optional);
    sealed record TypeDef(string Name, IReadOnlyList<Prop> Props);

    sealed class Builder(bool detect, bool ints)
    {
        public readonly List<TypeDef> Types = [];
        readonly Dictionary<string, string> _bySignature = [];
        readonly HashSet<string> _names = [];

        public TypeRef Resolve(Shape s, string hint)
        {
            var kinds = (s.Bool ? 1 : 0) + (s.Int || s.Float ? 1 : 0) + (s.String ? 1 : 0) + (s.Fields is not null ? 1 : 0) + (s.Array ? 1 : 0);
            if (kinds != 1) return new(Kind.Any); // only null, nothing (an empty array's items) or mixed types
            var nullable = detect && s.Null;
            if (s.Fields is not null) return new(Kind.Object, nullable, Define(s, hint));
            if (s.Array) return new(Kind.Array, nullable, Item: Resolve(s.Items!, Singular(hint)));
            var kind = s.Bool ? Kind.Bool : s.String ? Kind.String : s.Float || !ints ? Kind.Float : s.BigInt ? Kind.Long : Kind.Int;
            return new(kind, nullable);
        }

        string Define(Shape s, string hint)
        {
            var props = s.Fields!.Select(f => new Prop(f.Key, Resolve(f.Value.Shape, f.Key), detect && f.Value.Count < s.Objects)).ToList();
            var signature = string.Join('|', props.Select(p => $"{p.Key}:{p.Type.Signature}:{p.Optional}"));
            if (_bySignature.TryGetValue(signature, out var existing)) return existing;
            var baseName = TypeName(hint);
            var name = baseName;
            for (var n = 2; !_names.Add(name); n++) name = baseName + n;
            _bySignature[signature] = name;
            Types.Add(new(name, props));
            return name;
        }
    }

    static string TypeName(string hint)
    {
        var name = string.Concat(TextTools.Words(hint).Select(TextTools.Capitalize));
        return name.Length == 0 ? "Type" : char.IsAsciiDigit(name[0]) ? "T" + name : name;
    }

    /// <summary>The item name for an array key: simple English plurals (<c>categories</c> → category, <c>boxes</c> → box,
    /// <c>items</c> → item); anything else gets "Item" appended.</summary>
    internal static string Singular(string w)
    {
        if (w.Length > 3 && w.EndsWith("ies", StringComparison.OrdinalIgnoreCase)) return w[..^3] + "y";
        foreach (var suffix in (string[])["sses", "xes", "ches", "shes"])
            if (w.Length > suffix.Length && w.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return w[..^2];
        if (w.Length > 1 && w.EndsWith('s') && !w.EndsWith("ss", StringComparison.OrdinalIgnoreCase)
            && !w.EndsWith("us", StringComparison.OrdinalIgnoreCase) && !w.EndsWith("is", StringComparison.OrdinalIgnoreCase)) return w[..^1];
        return w + "Item";
    }

    // ---- naming ----

    static string Pascal(string key) => string.Concat(TextTools.Words(key).Select(TextTools.Capitalize));
    static string Camel(string key) { var p = Pascal(key); return p.Length == 0 ? p : char.ToLowerInvariant(p[0]) + p[1..]; }
    static string Snake(string key) => string.Join('_', TextTools.Words(key)).ToLowerInvariant();

    /// <summary>A unique member name: <paramref name="name"/>, a fallback when the key has no letters or digits, a prefix
    /// before a leading digit, a suffix for a keyword or a repeat.</summary>
    static string Member(string name, HashSet<string> used, string digitPrefix, IReadOnlySet<string>? keywords = null, string fallback = "field")
    {
        if (name.Length == 0) name = fallback;
        if (char.IsAsciiDigit(name[0])) name = digitPrefix + name;
        if (keywords?.Contains(name) == true) name += "_";
        var unique = name;
        for (var n = 2; !used.Add(unique); n++) unique = name + n;
        return unique;
    }

    static bool IsIdentifier(string s) =>
        s.Length > 0 && (char.IsAsciiLetter(s[0]) || s[0] == '_') && s.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    static string Str(string s) => Converters.Quote(s);

    // ---- TypeScript ----

    static string TypeScript(List<TypeDef> types)
    {
        var sb = new StringBuilder();
        foreach (var t in types)
        {
            sb.Append("export interface ").Append(t.Name).Append(" {\n");
            foreach (var p in t.Props)
            {
                var key = p.Key.Length > 0 && !char.IsAsciiDigit(p.Key[0]) && p.Key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '$') ? p.Key : Str(p.Key);
                sb.Append("  ").Append(key).Append(p.Optional ? "?: " : ": ").Append(Ts(p.Type)).Append(";\n");
            }
            sb.Append("}\n\n");
        }
        return sb.ToString();

        static string Ts(TypeRef t)
        {
            var s = t.Kind switch
            {
                Kind.Any => "unknown",
                Kind.Bool => "boolean",
                Kind.Int or Kind.Long or Kind.Float => "number",
                Kind.String => "string",
                Kind.Object => t.Name!,
                _ => Ts(t.Item!) is var item && item.Contains(' ') ? $"({item})[]" : item + "[]",
            };
            return t.Nullable ? s + " | null" : s;
        }
    }

    // ---- C# ----

    static string CSharp(List<TypeDef> types)
    {
        var sb = new StringBuilder("using System.Text.Json;\nusing System.Text.Json.Serialization;\n\n")
            .Append("// Read with new JsonSerializerOptions(JsonSerializerDefaults.Web): property names match case-insensitively.\n\n");
        foreach (var t in types)
        {
            sb.Append("public sealed record ").Append(t.Name).Append('(');
            var used = new HashSet<string> { t.Name }; // a member can't share its record's name
            for (var i = 0; i < t.Props.Count; i++)
            {
                var p = t.Props[i];
                var name = Member(Pascal(p.Key), used, "_", fallback: "Field");
                sb.Append("\n    ");
                if (!string.Equals(name, p.Key, StringComparison.OrdinalIgnoreCase)) sb.Append("[property: JsonPropertyName(").Append(Str(p.Key)).Append(")] ");
                sb.Append(Cs(p.Type)).Append(p.Optional || p.Type.Nullable ? "? " : " ").Append(name).Append(i < t.Props.Count - 1 ? "," : "");
            }
            sb.Append(");\n\n");
        }
        return sb.ToString();

        static string Cs(TypeRef t) => t.Kind switch
        {
            Kind.Any => "JsonElement",
            Kind.Bool => "bool",
            Kind.Int => "int",
            Kind.Long => "long",
            Kind.Float => "double",
            Kind.String => "string",
            Kind.Object => t.Name!,
            _ => $"IReadOnlyList<{Cs(t.Item!)}{(t.Item!.Nullable ? "?" : "")}>",
        };
    }

    // ---- Go ----

    static string Go(List<TypeDef> types)
    {
        var sb = new StringBuilder();
        foreach (var t in types)
        {
            var used = new HashSet<string>();
            var rows = t.Props.Select(p => (
                Name: Member(Pascal(p.Key), used, "N", fallback: "Field"),
                Type: (p.Optional || p.Type.Nullable) && p.Type.Kind is not (Kind.Array or Kind.Any) ? "*" + GoType(p.Type) : GoType(p.Type),
                Tag: $"`json:\"{p.Key.Replace("\"", "\\\"", StringComparison.Ordinal)}{(p.Optional ? ",omitempty" : "")}\"`")).ToList();
            int nameWidth = rows.Count == 0 ? 0 : rows.Max(r => r.Name.Length), typeWidth = rows.Count == 0 ? 0 : rows.Max(r => r.Type.Length);
            sb.Append("type ").Append(t.Name).Append(" struct {\n");
            foreach (var r in rows) sb.Append('\t').Append(r.Name.PadRight(nameWidth)).Append(' ').Append(r.Type.PadRight(typeWidth)).Append(' ').Append(r.Tag).Append('\n');
            sb.Append("}\n\n");
        }
        return sb.ToString();

        static string GoType(TypeRef t) => t.Kind switch
        {
            Kind.Any => "any",
            Kind.Bool => "bool",
            Kind.Int or Kind.Long => "int64",
            Kind.Float => "float64",
            Kind.String => "string",
            Kind.Object => t.Name!,
            _ => "[]" + (t.Item!.Nullable && t.Item.Kind is not (Kind.Array or Kind.Any) ? "*" : "") + GoType(t.Item),
        };
    }

    // ---- Python ----

    static readonly HashSet<string> PythonKeywords = ["False", "None", "True", "and", "as", "assert", "async", "await", "break", "class",
        "continue", "def", "del", "elif", "else", "except", "finally", "for", "from", "global", "if", "import", "in", "is", "lambda",
        "nonlocal", "not", "or", "pass", "raise", "return", "try", "while", "with", "yield"];

    static string Py(TypeRef t)
    {
        var s = t.Kind switch
        {
            Kind.Any => "Any",
            Kind.Bool => "bool",
            Kind.Int or Kind.Long => "int",
            Kind.Float => "float",
            Kind.String => "str",
            Kind.Object => t.Name!,
            _ => $"list[{Py(t.Item!)}]",
        };
        return t.Nullable ? s + " | None" : s;
    }

    static string PythonDataclass(List<TypeDef> types)
    {
        var sb = new StringBuilder("from __future__ import annotations\n\nfrom dataclasses import dataclass\nfrom typing import Any\n\n");
        foreach (var t in types)
        {
            sb.Append("\n@dataclass\nclass ").Append(t.Name).Append(":\n");
            if (t.Props.Count == 0) sb.Append("    pass\n");
            var used = new HashSet<string>();
            // fields with a default must follow the ones without
            foreach (var p in t.Props.Where(p => !p.Optional).Concat(t.Props.Where(p => p.Optional)))
            {
                var name = Member(Snake(p.Key), used, "_", PythonKeywords);
                sb.Append("    ").Append(name).Append(": ").Append(Py(p.Type));
                if (p.Optional) sb.Append(p.Type.Nullable ? " = None" : " | None = None");
                if (name != p.Key) sb.Append("  # JSON key ").Append(Str(p.Key));
                sb.Append('\n');
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    static string PythonTypedDict(List<TypeDef> types)
    {
        var sb = new StringBuilder("from __future__ import annotations\n\nfrom typing import Any, NotRequired, TypedDict\n\n");
        foreach (var t in types)
        {
            string Type(Prop p) => p.Optional ? $"NotRequired[{Py(p.Type)}]" : Py(p.Type);
            if (t.Props.All(p => IsIdentifier(p.Key) && !PythonKeywords.Contains(p.Key)))
            {
                sb.Append("\nclass ").Append(t.Name).Append("(TypedDict):\n");
                if (t.Props.Count == 0) sb.Append("    pass\n");
                foreach (var p in t.Props) sb.Append("    ").Append(p.Key).Append(": ").Append(Type(p)).Append('\n');
            }
            else // keys that aren't identifiers need the functional form
            {
                sb.Append('\n').Append(t.Name).Append(" = TypedDict(").Append(Str(t.Name)).Append(", {\n");
                foreach (var p in t.Props) sb.Append("    ").Append(Str(p.Key)).Append(": ").Append(Type(p)).Append(",\n");
                sb.Append("})\n");
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    // ---- Java ----

    static readonly HashSet<string> JavaKeywords = ["abstract", "assert", "boolean", "break", "byte", "case", "catch", "char", "class",
        "const", "continue", "default", "do", "double", "else", "enum", "extends", "final", "finally", "float", "for", "goto", "if",
        "implements", "import", "instanceof", "int", "interface", "long", "native", "new", "package", "private", "protected", "public",
        "return", "short", "static", "strictfp", "super", "switch", "synchronized", "this", "throw", "throws", "transient", "try",
        "void", "volatile", "while", "true", "false", "null", "var", "record", "yield"];

    static string Java(List<TypeDef> types)
    {
        var body = new StringBuilder();
        bool jackson = false, list = false;
        foreach (var t in types)
        {
            // one public type per file: the root (listed last) is public, the others package-private beside it
            body.Append(ReferenceEquals(t, types[^1]) ? "public record " : "record ").Append(t.Name).Append('(');
            var used = new HashSet<string>();
            for (var i = 0; i < t.Props.Count; i++)
            {
                var p = t.Props[i];
                var name = Member(Camel(p.Key), used, "_", JavaKeywords);
                body.Append("\n    ");
                if (name != p.Key) { body.Append("@JsonProperty(").Append(Str(p.Key)).Append(") "); jackson = true; }
                body.Append(JavaType(p.Type, boxed: p.Optional || p.Type.Nullable)).Append(' ').Append(name).Append(i < t.Props.Count - 1 ? "," : "");
            }
            body.Append(") {}\n\n");
        }
        var sb = new StringBuilder();
        if (jackson) sb.Append("import com.fasterxml.jackson.annotation.JsonProperty;\n");
        if (list) sb.Append("import java.util.List;\n");
        if (sb.Length > 0) sb.Append('\n');
        return sb.Append(body).ToString();

        string JavaType(TypeRef t, bool boxed) => t.Kind switch
        {
            Kind.Any => "Object",
            Kind.Bool => boxed ? "Boolean" : "boolean",
            Kind.Int => boxed ? "Integer" : "int",
            Kind.Long => boxed ? "Long" : "long",
            Kind.Float => boxed ? "Double" : "double",
            Kind.String => "String",
            Kind.Object => t.Name!,
            _ => ListOf(JavaType(t.Item!, boxed: true)),
        };

        string ListOf(string item) { list = true; return $"List<{item}>"; }
    }

    // ---- Kotlin ----

    static readonly HashSet<string> KotlinKeywords = ["as", "break", "class", "continue", "do", "else", "false", "for", "fun", "if", "in",
        "interface", "is", "null", "object", "package", "return", "super", "this", "throw", "true", "try", "typealias", "typeof",
        "val", "var", "when", "while"];

    static string Kotlin(List<TypeDef> types)
    {
        var body = new StringBuilder();
        var any = false;
        foreach (var t in types)
        {
            body.Append("@Serializable\n");
            if (t.Props.Count == 0) { body.Append("class ").Append(t.Name).Append("\n\n"); continue; } // a data class needs a parameter
            body.Append("data class ").Append(t.Name).Append('(');
            var used = new HashSet<string>();
            foreach (var p in t.Props)
            {
                var name = Member(Camel(p.Key), used, "_");
                var shown = KotlinKeywords.Contains(name) ? $"`{name}`" : name;
                body.Append("\n    ");
                if (name != p.Key) body.Append("@SerialName(").Append(Str(p.Key)).Append(") ");
                body.Append("val ").Append(shown).Append(": ").Append(Kt(p.Type)).Append(p.Optional ? (p.Type.Nullable ? " = null" : "? = null") : "").Append(',');
            }
            body.Append("\n)\n\n");
        }
        var sb = new StringBuilder("import kotlinx.serialization.SerialName\nimport kotlinx.serialization.Serializable\n");
        if (any) sb.Append("import kotlinx.serialization.json.JsonElement\n");
        return sb.Append('\n').Append(body).ToString();

        string Kt(TypeRef t)
        {
            var s = t.Kind switch
            {
                Kind.Any => JsonElement(),
                Kind.Bool => "Boolean",
                Kind.Int => "Int",
                Kind.Long => "Long",
                Kind.Float => "Double",
                Kind.String => "String",
                Kind.Object => t.Name!,
                _ => $"List<{Kt(t.Item!)}>",
            };
            return t.Nullable ? s + "?" : s;
        }

        string JsonElement() { any = true; return "JsonElement"; }
    }

    // ---- Rust ----

    static readonly HashSet<string> RustKeywords = ["as", "break", "const", "continue", "crate", "else", "enum", "extern", "false", "fn",
        "for", "if", "impl", "in", "let", "loop", "match", "mod", "move", "mut", "pub", "ref", "return", "self", "static", "struct",
        "super", "trait", "true", "type", "unsafe", "use", "where", "while", "async", "await", "dyn", "abstract", "become", "box", "do",
        "final", "macro", "override", "priv", "typeof", "unsized", "virtual", "yield", "try", "gen"];

    static string Rust(List<TypeDef> types)
    {
        var sb = new StringBuilder("use serde::{Deserialize, Serialize};\n\n");
        foreach (var t in types)
        {
            sb.Append("#[derive(Debug, Clone, Serialize, Deserialize)]\npub struct ").Append(t.Name).Append(" {\n");
            var used = new HashSet<string>();
            foreach (var p in t.Props)
            {
                var name = Member(Snake(p.Key), used, "_", RustKeywords);
                if (name != p.Key) sb.Append("    #[serde(rename = ").Append(Str(p.Key)).Append(")]\n");
                var type = Rs(p.Type);
                sb.Append("    pub ").Append(name).Append(": ").Append(p.Optional && !p.Type.Nullable ? $"Option<{type}>" : type).Append(",\n");
            }
            sb.Append("}\n\n");
        }
        return sb.ToString();

        static string Rs(TypeRef t)
        {
            var s = t.Kind switch
            {
                Kind.Any => "serde_json::Value",
                Kind.Bool => "bool",
                Kind.Int or Kind.Long => "i64",
                Kind.Float => "f64",
                Kind.String => "String",
                Kind.Object => t.Name!,
                _ => $"Vec<{Rs(t.Item!)}>",
            };
            return t.Nullable ? $"Option<{s}>" : s;
        }
    }
}
