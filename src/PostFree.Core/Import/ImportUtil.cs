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

    /// <summary>
    /// Appends the enabled pairs to the URL's query string. The model keeps query parameters only in the URL, so disabled
    /// ones are listed in the item's description instead.
    /// </summary>
    // NOTE: disabled query parameters are kept as description text. Upgrade path: a Params list on RequestItem.
    internal static string WithQuery(string url, IEnumerable<KeyValue> pairs, TreeItem item)
    {
        static string Pair(KeyValue p) => p.Value.Length > 0 ? $"{p.Key}={p.Value}" : p.Key;
        List<string> on = [], off = [];
        foreach (var p in pairs.Where(p => p.Key.Length > 0)) (p.Enabled ? on : off).Add(Pair(p));
        if (off.Count > 0)
        {
            var line = "Disabled query parameters: " + string.Join("&", off);
            item.Description = string.IsNullOrEmpty(item.Description) ? line : item.Description + "\n\n" + line;
        }
        return on.Count == 0 ? url : url + (url.Contains('?') ? "&" : "?") + string.Join("&", on);
    }
}
