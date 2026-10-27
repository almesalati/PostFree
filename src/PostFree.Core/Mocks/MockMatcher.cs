using System.Text.Json;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Mocks;

public sealed record MockResponse(int Status, IReadOnlyList<KeyValue> Headers, string Body);

/// <summary>
/// Maps (method, path) to the best saved example of a collection. Pure logic: hosted by
/// <see cref="LocalMockServer"/> and by the server's ASP.NET endpoint.
/// </summary>
public sealed class MockMatcher
{
    public const string NameHeader = "x-mock-response-name", CodeHeader = "x-mock-response-code";

    /// <summary>Template segments; null marks a parameter (":id" or "{{var}}"), precomputed once.</summary>
    readonly List<(RequestItem Request, string?[] Segments)> _routes;
    /// <summary>Collection variables and dynamic variables ({{$guid}}…) resolve in example bodies and header values, fresh per response.</summary>
    // NOTE: no environment: a mock isn't bound to one. Pass an environment in if mocks get an environment picker.
    readonly VariableContext _vars;

    public MockMatcher(Folder collection)
    {
        _routes = [.. All(collection).Where(r => r.Examples.Count > 0)
            .Select(r => (r, Segments(PathOf(r.Url)).Select(s => IsParam(s) ? null : s).ToArray()))];
        _vars = new VariableContext();
        foreach (var v in collection.Variables.Where(v => v.Enabled)) _vars.Collection[v.Key] = v.Value;
    }

    /// <param name="path">Request path, optionally with query (ignored).</param>
    /// <param name="header">Case-insensitive request header lookup.</param>
    public MockResponse Match(string method, string path, Func<string, string?> header)
    {
        var segments = Segments(path.Split('?', '#')[0]).Select(Uri.UnescapeDataString).ToArray();
        var name = header(NameHeader);
        int? code = int.TryParse(header(CodeHeader), out var c) ? c : null;

        // Best by (method matches, literal segments, 2xx), first wins ties: one pass, no sorting.
        ResponseExample? best = null;
        (bool, int, bool) bestRank = default;
        foreach (var (request, template) in _routes)
        {
            var literals = Literals(template, segments);
            if (literals < 0) continue;
            var methodMatch = string.Equals(request.Method, method, StringComparison.OrdinalIgnoreCase);
            foreach (var example in request.Examples)
            {
                if (name is not null && !string.Equals(example.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (code is not null && example.Status != code) continue;
                var rank = (methodMatch, literals, example.Status is >= 200 and < 300);
                if (best is null || rank.CompareTo(bestRank) > 0) (best, bestRank) = (example, rank);
            }
        }

        if (best is null)
            return new(404, [new KeyValue { Key = "Content-Type", Value = "application/json" }],
                JsonSerializer.Serialize(new { error = $"No mock example matches {method} {path}." }));
        return new(best.Status,
            [.. best.Headers.Where(h => h.Enabled).Select(h => new KeyValue { Key = h.Key, Value = _vars.Resolve(h.Value).ReplaceLineEndings(" ") })], // e.g. {{$randomLoremLines}}: CR/LF is invalid in a header
            _vars.Resolve(best.Body));
    }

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

    static bool IsParam(string segment) =>
        segment.StartsWith(':') || (segment.StartsWith("{{", StringComparison.Ordinal) && segment.EndsWith("}}", StringComparison.Ordinal));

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
