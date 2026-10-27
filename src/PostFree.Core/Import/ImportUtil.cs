using System.Text.Json;
using System.Text.Json.Nodes;
using PostFree.Core.Model;

namespace PostFree.Core.Import;

/// <summary>Tolerant JsonNode readers shared by the importers.</summary>
static class ImportUtil
{
    internal static IEnumerable<JsonObject> Arr(JsonNode? n) => n is JsonArray a ? a.OfType<JsonObject>() : [];

    internal static string? Str(JsonNode? n) => n switch
    {
        null => null,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        JsonValue v => v.ToJsonString(),
        _ => n.ToJsonString(),
    };

    /// <summary><see cref="Str"/>, with empty strings as null.</summary>
    internal static string? NonEmpty(JsonNode? n) => Str(n) is { Length: > 0 } s ? s : null;

    internal static bool? Bool(JsonNode? n) => n is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? v.GetValue<bool>() : null;

    /// <summary>A number or numeric string. Via text, since YAML-built values hold long/double and GetValue doesn't convert between them.</summary>
    internal static double? Num(JsonNode? n) =>
        double.TryParse(Str(n), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;

    /// <summary>Appends the enabled pairs to the URL's query string; disabled ones go to <see cref="RequestItem.DisabledParams"/>.</summary>
    internal static string WithQuery(string url, IEnumerable<KeyValue> pairs, RequestItem req)
    {
        List<string> on = [];
        List<KeyValue> off = [];
        foreach (var p in pairs.Where(p => p.Key.Length > 0))
            if (p.Enabled) on.Add(p.Value.Length > 0 ? $"{p.Key}={p.Value}" : p.Key);
            else off.Add(p);
        req.DisabledParams = off.Count > 0 ? off : null;
        return on.Count == 0 ? url : url + (url.Contains('?') ? "&" : "?") + string.Join("&", on);
    }
}
