using System.Text.Json;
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

    readonly List<(RequestItem Request, string[] Segments)> _routes;

    public MockMatcher(Folder collection) =>
        _routes = [.. All(collection).Where(r => r.Examples.Count > 0).Select(r => (r, Segments(PathOf(r.Url))))];

    /// <param name="path">Request path, optionally with query (ignored).</param>
    /// <param name="header">Case-insensitive request header lookup.</param>
    public MockResponse Match(string method, string path, Func<string, string?> header)
    {
        var segments = Segments(path.Split('?', '#')[0]).Select(Uri.UnescapeDataString).ToArray();
        var name = header(NameHeader);
        int? code = int.TryParse(header(CodeHeader), out var c) ? c : null;

        var best = (
            from route in _routes
            let literals = Literals(route.Segments, segments)
            where literals >= 0
            from example in route.Request.Examples
            where (name is null || string.Equals(example.Name, name, StringComparison.OrdinalIgnoreCase))
               && (code is null || example.Status == code)
            orderby string.Equals(route.Request.Method, method, StringComparison.OrdinalIgnoreCase) descending,
                literals descending,
                example.Status is >= 200 and < 300 descending
            select example).FirstOrDefault();

        if (best is null)
            return new(404, [new KeyValue { Key = "Content-Type", Value = "application/json" }],
                JsonSerializer.Serialize(new { error = $"No mock example matches {method} {path}." }));
        return new(best.Status, best.Headers.Where(h => h.Enabled).ToList(), best.Body ?? "");
    }

    /// <summary>Number of literal segment matches, or -1 if the template doesn't match.</summary>
    static int Literals(string[] template, string[] path)
    {
        if (template.Length != path.Length) return -1;
        var literals = 0;
        for (var i = 0; i < template.Length; i++)
        {
            var t = template[i];
            if (t.StartsWith(':') || (t.StartsWith("{{") && t.EndsWith("}}"))) continue;
            if (!string.Equals(t, path[i], StringComparison.OrdinalIgnoreCase)) return -1;
            literals++;
        }
        return literals;
    }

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
