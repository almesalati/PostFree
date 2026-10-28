using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Mocks;

public sealed record MockResponse(int Status, IReadOnlyList<KeyValue> Headers, string Body);

/// <summary>
/// Maps (method, path) to the best saved example of a collection. Pure logic: hosted by
/// <see cref="LocalMockServer"/> and by the server's ASP.NET endpoint.
/// </summary>
/// <remarks>
/// Example bodies and header values are templates: collection variables and dynamic variables (<c>{{$guid}}</c>…) first, then
/// the request's own values: <c>{{request.method}}</c>, <c>{{request.path}}</c>, <c>{{request.path.id}}</c> (the URL's <c>:id</c>
/// or <c>{{id}}</c> segment), <c>{{request.query.q}}</c>, <c>{{request.header.X-Name}}</c>, <c>{{request.body}}</c> and
/// <c>{{request.body.user.tags[0]}}</c>. Request values go in last and are never resolved again, so a client can't reach a
/// collection variable through its own request. A missing value is empty. In a JSON example, text is JSON-escaped (write the
/// quotes around it); a JSON object, array, number or boolean from the body goes in as JSON.
/// </remarks>
public sealed partial class MockMatcher
{
    public const string NameHeader = "x-mock-response-name", CodeHeader = "x-mock-response-code";

    /// <summary>Per template segment: the literal, or null for a parameter (":id" or "{{var}}") whose name is in Params.</summary>
    readonly List<(RequestItem Request, string?[] Literals, string?[] Params)> _routes;
    // NOTE: no environment: a mock isn't bound to one. Pass an environment in if mocks get an environment picker.
    readonly VariableContext _vars;

    public MockMatcher(Folder collection)
    {
        _routes = [.. All(collection).Where(r => r.Examples.Count > 0).Select(r =>
        {
            var segments = Segments(PathOf(r.Url));
            return (r, segments.Select(s => ParamName(s) is null ? s : null).ToArray(), segments.Select(ParamName).ToArray());
        })];
        _vars = new VariableContext();
        foreach (var v in collection.Variables.Where(v => v.Enabled)) _vars.Collection[v.Key] = v.Value;
    }

    /// <param name="path">Request path, optionally with its query (read by <c>{{request.query.*}}</c> only).</param>
    /// <param name="header">Case-insensitive request header lookup.</param>
    /// <param name="body">The request body, for <c>{{request.body}}</c>.</param>
    public MockResponse Match(string method, string path, Func<string, string?> header, string? body = null)
    {
        var parts = path.Split('#')[0].Split('?', 2);
        var segments = Segments(parts[0]).Select(Uri.UnescapeDataString).ToArray();
        var name = header(NameHeader);
        int? code = int.TryParse(header(CodeHeader), out var c) ? c : null;

        // Best by (method matches, literal segments, 2xx), first wins ties: one pass, no sorting.
        ResponseExample? best = null;
        string?[] bestParams = [];
        (bool, int, bool) bestRank = default;
        foreach (var (request, template, names) in _routes)
        {
            var literals = Literals(template, segments);
            if (literals < 0) continue;
            var methodMatch = string.Equals(request.Method, method, StringComparison.OrdinalIgnoreCase);
            foreach (var example in request.Examples)
            {
                if (name is not null && !string.Equals(example.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (code is not null && example.Status != code) continue;
                var rank = (methodMatch, literals, example.Status is >= 200 and < 300);
                if (best is null || rank.CompareTo(bestRank) > 0) (best, bestParams, bestRank) = (example, names, rank);
            }
        }

        if (best is null)
            return new(404, [new KeyValue { Key = "Content-Type", Value = "application/json" }],
                JsonSerializer.Serialize(new { error = $"No mock example matches {method} {parts[0]}." }));
        var json = best.Headers.Any(h => h.Enabled && h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)
                                         && h.Value.Contains("json", StringComparison.OrdinalIgnoreCase));
        var echo = new Echo(method, parts[0], parts.Length > 1 ? parts[1] : "", segments, bestParams, header, body);
        return new(best.Status,
            [.. best.Headers.Where(h => h.Enabled).Select(h => new KeyValue
            {
                Key = h.Key,
                Value = echo.Fill(_vars.Resolve(h.Value), escapeJson: false).ReplaceLineEndings(" "), // e.g. {{$randomLoremLines}}: CR/LF is invalid in a header
            })],
            echo.Fill(_vars.Resolve(best.Body), escapeJson: json));
    }

    /// <summary>Fills <c>{{request.*}}</c> placeholders from one request; the body is parsed once, on first use.</summary>
    sealed class Echo(string method, string path, string query, string[] segments, string?[] names, Func<string, string?> header, string? body)
    {
        JsonElement? _root;
        bool _parsed;

        public string Fill(string template, bool escapeJson) => !template.Contains("{{", StringComparison.Ordinal) ? template
            : RequestPlaceholder().Replace(template, m =>
            {
                var (value, isJson) = Value(m.Groups["part"].Value, m.Groups["name"].Success ? m.Groups["name"].Value.Trim() : null);
                return isJson || !escapeJson ? value : JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).Value;
            });

        /// <summary>The value, and whether it is JSON to insert as is (body objects, arrays, numbers, booleans; the whole body).</summary>
        (string Value, bool IsJson) Value(string part, string? name) => (part, name) switch
        {
            ("method", _) => (method, false),
            ("path", null) => (path, false),
            ("path", _) => (Array.IndexOf(names, name) is var i and >= 0 && i < segments.Length ? segments[i] : "", false),
            ("query", { } n) => (Query(n) ?? "", false),
            ("header" or "headers", { } n) => (header(n) ?? "", false),
            ("body", null) => (body ?? "", true),
            ("body", { } p) => Body(p),
            _ => ("", false),
        };

        string? Query(string name)
        {
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                if (Unescape(kv[0]) == name) return kv.Length > 1 ? Unescape(kv[1]) : "";
            }
            return null;
            static string Unescape(string s) => Uri.UnescapeDataString(s.Replace('+', ' '));
        }

        (string, bool) Body(string path)
        {
            if (!_parsed)
            {
                _parsed = true;
                try
                {
                    using var doc = string.IsNullOrWhiteSpace(body) ? null : JsonDocument.Parse(body);
                    _root = doc?.RootElement.Clone(); // the document's pooled buffers go back now
                }
                catch (JsonException) { _root = null; } // not JSON: body.* stays empty
            }
            if (_root is not { } e) return ("", false);
            // "user.tags[0]" and "user.tags.0" both index.
            foreach (var key in path.Replace('[', '.').Replace("]", "", StringComparison.Ordinal).Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var child)) e = child;
                else if (e.ValueKind == JsonValueKind.Array && int.TryParse(key, out var i) && i >= 0 && i < e.GetArrayLength()) e = e[i];
                else return ("", false);
            }
            return e.ValueKind switch
            {
                JsonValueKind.String => (e.GetString()!, false),
                JsonValueKind.Null or JsonValueKind.Undefined => ("", false),
                _ => (e.GetRawText(), true),
            };
        }
    }

    [GeneratedRegex(@"\{\{\s*request\.(?<part>method|path|query|headers?|body)(?:\.(?<name>[^{}]+?))?\s*\}\}")]
    private static partial Regex RequestPlaceholder();

    /// <summary>Number of literal segment matches, or -1 if the template doesn't match.</summary>
    static int Literals(string?[] template, string[] path)
    {
        if (template.Length != path.Length) return -1;
        var literals = 0;
        for (var i = 0; i < template.Length; i++)
        {
            if (template[i] is not { } t) continue;
            if (!string.Equals(t, path[i], StringComparison.OrdinalIgnoreCase)) return -1;
            literals++;
        }
        return literals;
    }

    /// <summary>"id" for ":id" or "{{id}}"; null for a literal segment.</summary>
    static string? ParamName(string segment) =>
        segment.StartsWith(':') ? segment[1..]
        : segment.StartsWith("{{", StringComparison.Ordinal) && segment.EndsWith("}}", StringComparison.Ordinal) ? segment[2..^2].Trim()
        : null;

    /// <summary>"https://host/a", "{{baseUrl}}/a", "host.com:80/a?q" → "/a".</summary>
    internal static string PathOf(string url)
    {
        url = url.Split('?', '#')[0];
        var scheme = url.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) url = url[(scheme + 3)..];
        // Anything before the first '/' is a host or a {{baseUrl}}-style variable.
        if (!url.StartsWith('/')) url = url.IndexOf('/') is var slash and >= 0 ? url[slash..] : "/";
        return url;
    }

    static string[] Segments(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    static IEnumerable<RequestItem> All(Folder f) => f.Requests.Concat(f.Folders.SelectMany(All));
}
