using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PostFree.Core.Text;

/// <summary>
/// A JSON Schema (draft 2020-12) that a sample value matches, as a starting point to edit: types, the keys every object has as
/// required, array items merged across all elements (keys missing from some become optional, mixed types a type list), and
/// the formats of strings that are clearly dates, times, UUIDs, emails or URIs.
/// </summary>
public static class JsonSchemaInference
{
    /// <summary>Above this many elements, an array's items are inferred from the first ones only.</summary>
    const int MaxSampledItems = 1_000;

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <param name="unknown">Values that stand for one not known yet (placeholders): they allow anything.</param>
    public static string Infer(JsonElement sample, Func<JsonElement, bool>? unknown = null)
    {
        var schema = Of([sample], unknown);
        schema.Insert(0, "$schema", "https://json-schema.org/draft/2020-12/schema");
        return schema.ToJsonString(Indented);
    }

    /// <summary>One schema that every value in <paramref name="values"/> matches.</summary>
    static JsonObject Of(IReadOnlyList<JsonElement> values, Func<JsonElement, bool>? unknown)
    {
        if (unknown is not null) values = [.. values.Where(v => !unknown(v))];
        if (values.Count == 0) return [];
        var types = values.Select(TypeOf).Distinct().ToList();
        // integer and number together are just number
        if (types.Contains("integer") && types.Contains("number")) types.Remove("integer");
        var schema = new JsonObject { ["type"] = types.Count == 1 ? types[0] : new JsonArray([.. types.Select(t => (JsonNode)t)]) };

        var objects = values.Where(v => v.ValueKind == JsonValueKind.Object).ToList();
        if (objects.Count > 0)
        {
            var properties = new JsonObject();
            var names = objects.SelectMany(o => o.EnumerateObject().Select(p => p.Name)).Distinct().ToList();
            foreach (var name in names)
                properties[name] = Of([.. objects.Select(o => o.TryGetProperty(name, out var v) ? v : default).Where(v => v.ValueKind != JsonValueKind.Undefined)], unknown);
            schema["properties"] = properties;
            var required = names.Where(n => objects.All(o => o.TryGetProperty(n, out _))).ToList();
            if (required.Count > 0) schema["required"] = new JsonArray([.. required.Select(n => (JsonNode)n)]);
        }

        var items = values.Where(v => v.ValueKind == JsonValueKind.Array).SelectMany(a => a.EnumerateArray().Take(MaxSampledItems)).ToList();
        if (items.Count > 0) schema["items"] = Of(items, unknown);

        var strings = values.Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToList();
        if (strings.Count > 0 && strings.Count == values.Count && FormatOf(strings) is { } format) schema["format"] = format;
        return schema;
    }

    static string TypeOf(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => v.TryGetInt64(out _) ? "integer" : "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        _ => "null",
    };

    /// <summary>A format every string has, or null. Only unambiguous ones: a name that merely looks like a date stays a string.</summary>
    static string? FormatOf(List<string> values)
    {
        foreach (var format in (string[])["date-time", "date", "uuid", "email", "uri"])
            if (values.All(v => v.Length > 0 && JsonSchemaValidator.FormatMatches(format, v))) return format;
        return null;
    }
}
