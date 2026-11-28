using System.Globalization;
using System.Text;
using System.Text.Json;
using PostFree.Core.Http;

namespace PostFree.Core.Scripting;

/// <summary>
/// Writes post-response tests from a response, offline: status, a response-time budget, the content type and, for JSON, the
/// body's shape (properties and their types, array items from the first one) to a bounded depth. Also one test for a single
/// value picked in the JSON tree. The output uses only <c>pf.test</c> / <c>pf.expect</c> / <c>pf.response</c>.
/// </summary>
public static class TestGenerator
{
    /// <summary>Shape checks stop at this depth and after this many properties, so a huge body gives a readable script.</summary>
    const int MaxDepth = 3, MaxChecks = 40;

    public static string FromResponse(ResponseData r)
    {
        var sb = new StringBuilder();
        var status = $"{r.StatusCode} {r.ReasonPhrase}".Trim();
        sb.Append("pf.test(").Append(Js($"Status is {status}")).Append(", () => pf.response.to.have.status(").Append(r.StatusCode).Append("));\n");
        // Three times what it took, rounded up to 100 ms (at least 200): a budget that catches regressions, not jitter.
        var budget = Math.Max(200, (int)Math.Ceiling(r.Elapsed.TotalMilliseconds * 3 / 100) * 100);
        sb.Append("pf.test(").Append(Js($"Responds within {budget} ms")).Append(", () => pf.expect(pf.response.responseTime).to.be.below(").Append(budget).Append("));\n");
        if (r.ContentType is { Length: > 0 } ct)
        {
            var media = ct.Split(';')[0].Trim();
            sb.Append("pf.test(").Append(Js($"Content-Type is {media}")).Append(", () => pf.expect(pf.response.headers.get('Content-Type')).to.include(").Append(Js(media)).Append("));\n");
        }
        if (r.Body.Length == 0) return sb.ToString();
        JsonDocument doc;
        try { doc = JsonDocument.Parse(r.Body); }
        catch (JsonException) { return sb.ToString(); }
        using (doc)
        {
            var checks = new List<string>();
            Shape(doc.RootElement, "body", 0, checks);
            if (checks.Count == 0) return sb.ToString();
            sb.Append("pf.test('Body has the expected shape', () => {\n    const body = pf.response.json();\n");
            foreach (var c in checks) sb.Append("    ").Append(c).Append('\n');
            sb.Append("});\n");
        }
        return sb.ToString();
    }

    /// <summary>A test that the value at <paramref name="jsonPath"/> (as JsonTreeNode.Path gives it: <c>$.a[0]['b c']</c>) equals
    /// <paramref name="rawJson"/>, or for containers that it has its type and size.</summary>
    public static string ForValue(string jsonPath, string rawJson)
    {
        var accessor = "pf.response.json()" + (jsonPath.StartsWith('$') ? jsonPath[1..] : jsonPath);
        var name = jsonPath.Length > 1 ? jsonPath[1..].TrimStart('.') : "body";
        using var doc = JsonDocument.Parse(rawJson);
        var v = doc.RootElement;
        return v.ValueKind switch
        {
            JsonValueKind.Object => $"pf.test({Js($"{name} is an object with {v.GetPropertyCount()} keys")}, () => pf.expect(Object.keys({accessor})).to.have.lengthOf({v.GetPropertyCount()}));\n",
            JsonValueKind.Array => $"pf.test({Js($"{name} has {v.GetArrayLength()} items")}, () => pf.expect({accessor}).to.have.lengthOf({v.GetArrayLength()}));\n",
            _ => $"pf.test({Js($"{name} is {Short(v.GetRawText())}")}, () => pf.expect({accessor}).to.eql({v.GetRawText()}));\n",
        };
    }

    static void Shape(JsonElement e, string expr, int depth, List<string> checks)
    {
        if (checks.Count >= MaxChecks) return;
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                checks.Add($"pf.expect({expr}).to.be.an('object');");
                if (depth >= MaxDepth) return;
                foreach (var p in e.EnumerateObject())
                {
                    if (checks.Count >= MaxChecks) return;
                    checks.Add($"pf.expect({expr}).to.have.property({Js(p.Name)});");
                    if (p.Value.ValueKind != JsonValueKind.Null) Shape(p.Value, expr + Member(p.Name), depth + 1, checks);
                }
                return;
            case JsonValueKind.Array:
                checks.Add($"pf.expect({expr}).to.be.an('array');");
                // The first item stands for all of them; an empty array says nothing about its items.
                if (depth < MaxDepth && e.GetArrayLength() > 0) Shape(e[0], expr + "[0]", depth + 1, checks);
                return;
            case JsonValueKind.String: checks.Add($"pf.expect({expr}).to.be.a('string');"); return;
            case JsonValueKind.Number: checks.Add($"pf.expect({expr}).to.be.a('number');"); return;
            case JsonValueKind.True or JsonValueKind.False: checks.Add($"pf.expect({expr}).to.be.a('boolean');"); return;
        }
    }

    static string Member(string name) =>
        name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] is '_' or '$') && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '$')
            ? "." + name
            : "[" + Js(name) + "]";

    /// <summary>A single-quoted JS string literal.</summary>
    static string Js(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('\'');
        foreach (var c in s)
            sb.Append(c switch
            {
                '\'' => "\\'",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                < ' ' => "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture),
                _ => c.ToString(),
            });
        return sb.Append('\'').ToString();
    }

    static string Short(string raw) => raw.Length <= 40 ? raw : raw[..37] + "…";
}
