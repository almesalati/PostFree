using System.Text;
using System.Text.RegularExpressions;
using PostFree.Core.Model;

namespace PostFree.Core.Http;

/// <summary>
/// Path variables: a <c>:name</c> segment in a URL's path (<c>{{baseUrl}}/users/:id</c>) stands for the value of the request's path
/// variable of that name (<see cref="RequestItem.PathVariables"/>), as in Postman. Only the path counts (not the query or fragment),
/// and only right after a <c>/</c>, so ports (<c>host:8080</c>) and the scheme never match.
/// </summary>
public static partial class PathVariables
{
    /// <summary>The <c>:name</c> segments of <paramref name="url"/>'s path, in order, each once.</summary>
    public static List<string> Names(string? url)
    {
        List<string> names = [];
        if (string.IsNullOrEmpty(url) || !url.Contains("/:", StringComparison.Ordinal)) return names;
        foreach (Match m in Pattern().Matches(url[..PathEnd(url)]))
            if (!names.Contains(m.Groups[1].Value)) names.Add(m.Groups[1].Value);
        return names;
    }

    /// <summary>
    /// <paramref name="url"/> with each <c>:name</c> path segment replaced by its enabled variable's value (not resolved: <c>{{vars}}</c>
    /// in it resolve with the URL). A segment with no variable, or an empty value, stays as written.
    /// </summary>
    public static string Apply(string url, IReadOnlyList<KeyValue>? variables) => variables is not { Count: > 0 } ? url
        : Replace(url, name => variables.FirstOrDefault(v => v.Enabled && v.Key == name) is { Value.Length: > 0 } v ? v.Value : null);

    /// <summary><paramref name="url"/> with each <c>:name</c> path segment replaced by <paramref name="value"/>(name); null leaves it.</summary>
    public static string Replace(string url, Func<string, string?> value)
    {
        if (!url.Contains("/:", StringComparison.Ordinal)) return url;
        StringBuilder? sb = null;
        var copied = 0;
        foreach (Match m in Pattern().Matches(url[..PathEnd(url)]))
        {
            if (value(m.Groups[1].Value) is not { } v) continue;
            (sb ??= new StringBuilder(url.Length + 16)).Append(url, copied, m.Index - copied).Append(v);
            copied = m.Index + m.Length;
        }
        return sb is null ? url : sb.Append(url, copied, url.Length - copied).ToString();
    }

    /// <summary>
    /// The rows for <paramref name="url"/>'s names: an existing row of each name kept (value, description), new names added empty, rows
    /// whose name left the URL dropped. Null when the URL has none.
    /// </summary>
    public static List<KeyValue>? Sync(string url, IReadOnlyList<KeyValue>? existing)
    {
        var names = Names(url);
        if (names.Count == 0) return null;
        return [.. names.Select(n => existing?.FirstOrDefault(v => v.Key == n) ?? new KeyValue { Key = n })];
    }

    static int PathEnd(string url) => url.IndexOfAny(['?', '#']) is var i and >= 0 ? i : url.Length;

    [GeneratedRegex(@"(?<=/):([A-Za-z0-9_][A-Za-z0-9_-]*)")]
    private static partial Regex Pattern();
}
