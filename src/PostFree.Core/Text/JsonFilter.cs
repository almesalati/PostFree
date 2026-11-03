using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Path;

namespace PostFree.Core.Text;

/// <summary>JSONPath (RFC 9535) filtering for response/request bodies, e.g. <c>$.items[?@.price &lt; 10].name</c>.</summary>
public static class JsonFilter
{
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>
    /// Applies <paramref name="query"/> to <paramref name="json"/>. Returns the single match, or an array of all matches,
    /// pretty-printed. A blank query returns the input pretty-printed. Throws <see cref="FormatException"/> on bad JSON or query.
    /// </summary>
    public static string Apply(string json, string? query) => Apply(Parse(json), query);

    /// <summary>
    /// <paramref name="json"/> parsed for <see cref="Apply(JsonNode?, string?)"/>, so several queries over one body parse it once.
    /// Throws <see cref="FormatException"/> on bad JSON. The nodes fill in lazily as queries read them: don't query one root from
    /// two threads at once.
    /// </summary>
    public static JsonNode? Parse(string json)
    {
        try { return JsonNode.Parse(json); }
        catch (JsonException ex) { throw new FormatException($"Body is not valid JSON: {ex.Message}", ex); }
    }

    /// <summary><see cref="Apply(string, string?)"/> over a body already <see cref="Parse"/>d.</summary>
    public static string Apply(JsonNode? root, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return Format(root);
        var text = query.Trim();
        if (!text.StartsWith('$')) text = "$" + (text.StartsWith('.') || text.StartsWith('[') ? "" : ".") + text; // allow "items[0].name"
        if (!JsonPath.TryParse(text, out var path)) throw new FormatException($"Invalid JSONPath: {query}");

        var matches = path.Evaluate(root).Matches;
        return matches.Count == 1 ? Format(matches[0].Value) : Format(new JsonArray([.. matches.Select(m => m.Value?.DeepClone())]));
    }

    /// <summary>Pretty-prints JSON; returns null when it isn't valid JSON (for request-body validation).</summary>
    public static string? TryFormat(string json, out string? error)
    {
        try
        {
            error = null;
            return Format(JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }));
        }
        catch (JsonException ex)
        {
            error = $"Line {ex.LineNumber + 1}, position {ex.BytePositionInLine + 1}: {ex.Message.Split(" Path:")[0].Split(" LineNumber:")[0]}";
            return null;
        }
    }

    static string Format(JsonNode? node) => node?.ToJsonString(Indented) ?? "null";
}
