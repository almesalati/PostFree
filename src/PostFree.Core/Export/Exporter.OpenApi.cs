using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Export;

public static partial class Exporter
{
    static readonly HashSet<string> OpenApiMethods = ["get", "put", "post", "delete", "options", "head", "patch", "trace"];

    /// <summary>Headers OpenAPI ignores as parameters (described by requestBody, responses and security instead).</summary>
    static readonly HashSet<string> ReservedHeaders = new(["Accept", "Content-Type", "Authorization"], StringComparer.OrdinalIgnoreCase);

    // NOTE: lossy by nature: request bodies, parameters and responses are examples (no schemas inferred beyond form fields), a request's
    // first folder level is its tag, WebSocket/gRPC requests and methods OpenAPI lacks are skipped, and a second request with the same
    // path and method is left out. Upgrade path: infer JSON schemas from the examples and merge duplicates as extra examples.
    static string ToOpenApi(List<Folder> roots, string title, Job job)
    {
        JsonObject paths = [], schemes = [], tags = [];
        List<JsonObject> servers = [];

        // "{{baseUrl}}" → "{baseUrl}" with the variable's current value as its default; each server listed once.
        string Server(string raw, VariableContext vars)
        {
            JsonObject variables = [];
            var url = VariableContext.VarPattern().Replace(raw, m =>
            {
                var name = m.Groups[1].Value;
                variables[name] = new JsonObject { ["default"] = vars.Get(name) ?? "" };
                return "{" + name + "}";
            });
            if (url.Length > 0 && !servers.Any(s => AsString(s["url"]) == url))
            {
                var server = new JsonObject { ["url"] = url };
                if (variables.Count > 0) server["variables"] = variables;
                servers.Add(server);
            }
            return url;
        }

        foreach (var col in roots)
        {
            var vars = job.Context(col);
            foreach (var (r, _) in HttpRequests([col]))
            {
                var method = r.Kind == RequestKind.GraphQL ? "post" : r.Method.Trim().ToLowerInvariant();
                if (!OpenApiMethods.Contains(method)) continue;
                var (rawServer, rawPath, query) = SplitUrl(r.Url);
                var server = Server(rawServer, vars);

                JsonArray parameters = [];
                var path = VariableContext.VarPattern().Replace(PathVariables.Replace(rawPath, name => "{{" + name + "}}"), m =>
                {
                    var name = m.Groups[1].Value;
                    if (!parameters.Any(p => AsString(p?["name"]) == name))
                        parameters.Add(new JsonObject { ["name"] = name, ["in"] = "path", ["required"] = true, ["schema"] = new JsonObject { ["type"] = "string" } });
                    return "{" + name + "}";
                });
                if (paths[path] is not JsonObject item) paths[path] = item = [];
                if (item.ContainsKey(method)) continue;

                // Enabled values are required, disabled ones optional (as the importer reads them back).
                foreach (var (name, value) in Query(query.Length > 0 ? "?" + query : ""))
                    parameters.Add(Parameter(name, "query", true, value));
                foreach (var p in r.DisabledParams ?? []) parameters.Add(Parameter(p.Key, "query", false, p.Value));
                foreach (var h in r.Headers.Where(h => h.Key.Length > 0 && !ReservedHeaders.Contains(h.Key)))
                    parameters.Add(Parameter(h.Key, "header", h.Enabled, h.Value, h.Description));

                var op = new JsonObject { ["summary"] = r.Name };
                if (r.Description is { Length: > 0 } description) op["description"] = description;
                if ((r.Parent is { Parent: not null } folder ? folder : roots.Count > 1 ? r.Parent : null) is { } tag)
                {
                    op["tags"] = new JsonArray(tag.Name);
                    if (!tags.ContainsKey(tag.Name))
                        tags[tag.Name] = tag.Description is { Length: > 0 } d ? new JsonObject { ["name"] = tag.Name, ["description"] = d } : new JsonObject { ["name"] = tag.Name };
                }
                if (parameters.Count > 0) op["parameters"] = parameters;
                if (OpenApiBody(r) is { } body) op["requestBody"] = body;
                op["responses"] = OpenApiResponses(r);
                if (Security(r.EffectiveAuth(), schemes) is { } security) op["security"] = security;
                item[method] = op;
                if (server.Length > 0 && server != AsString(servers[0]["url"]) && !item.ContainsKey("servers"))
                    item["servers"] = new JsonArray(servers.First(s => AsString(s["url"]) == server).DeepClone());
            }
        }

        var info = new JsonObject { ["title"] = title, ["version"] = "1.0.0" };
        if (roots is [{ Description: { Length: > 0 } about }]) info["description"] = about;
        var doc = new JsonObject { ["openapi"] = "3.1.0", ["info"] = info };
        if (servers.Count > 0) doc["servers"] = new JsonArray([.. servers]);
        if (tags.Count > 0) doc["tags"] = new JsonArray([.. tags.Select(t => t.Value!.DeepClone())]);
        doc["paths"] = paths;
        if (schemes.Count > 0) doc["components"] = new JsonObject { ["securitySchemes"] = schemes };
        return doc.ToJsonString(Pretty);
    }

    /// <summary>(server, path, query): the server is a leading <c>{{variable}}</c> or <c>scheme://host[:port]</c>; the path always starts with '/'.</summary>
    static (string Server, string Path, string Query) SplitUrl(string url)
    {
        var cut = url.IndexOfAny(['?', '#']);
        var query = cut >= 0 && url[cut] == '?' ? url[(cut + 1)..].Split('#')[0] : "";
        var u = cut >= 0 ? url[..cut] : url;
        var start = LeadingVariable().Match(u) is { Success: true } lead ? lead.Length
            : u.IndexOf("://", StringComparison.Ordinal) is var scheme and >= 0 ? (u.IndexOf('/', scheme + 3) is var slash and >= 0 ? slash : u.Length)
            : 0;
        var path = u[start..];
        return (u[..start], path.StartsWith('/') ? path : "/" + path, query);
    }

    static JsonObject Parameter(string name, string location, bool required, string example, string? description = null)
    {
        var p = new JsonObject { ["name"] = name, ["in"] = location, ["required"] = required, ["schema"] = new JsonObject { ["type"] = "string" } };
        if (example.Length > 0) p["example"] = example;
        if (description is { Length: > 0 }) p["description"] = description;
        return p;
    }

    static JsonObject? OpenApiBody(RequestItem r)
    {
        var b = r.Body;
        static JsonObject Example(JsonNode? value) => new() { ["example"] = value };
        (string Mime, JsonObject Media)? media = r.Kind == RequestKind.GraphQL || b.Mode == BodyMode.GraphQL
            ? ("application/json", Example(new JsonObject { ["query"] = b.Raw ?? "", ["variables"] = JsonOrText(b.GraphQLVariables) }))
            : b.Mode switch
            {
                BodyMode.Json => (b.ContentType ?? "application/json", Example(JsonOrText(b.Raw ?? ""))),
                BodyMode.Raw => (b.ContentType ?? "text/plain", Example(b.Raw ?? "")),
                BodyMode.FormUrlEncoded or BodyMode.FormData => (b.Mode == BodyMode.FormData ? "multipart/form-data" : "application/x-www-form-urlencoded", FormMedia(b)),
                BodyMode.Binary => (b.ContentType ?? "application/octet-stream", new JsonObject { ["schema"] = BinarySchema() }),
                _ => null,
            };
        return media is { } m ? new JsonObject { ["content"] = new JsonObject { [m.Mime] = m.Media } } : null;
    }

    static JsonObject BinarySchema() => new() { ["type"] = "string", ["format"] = "binary" };

    static JsonObject FormMedia(RequestBody b)
    {
        JsonObject properties = [], example = [];
        foreach (var f in b.Form.Where(f => f.Enabled && f.Key.Length > 0))
        {
            properties[f.Key] = f.IsFile ? BinarySchema() : new JsonObject { ["type"] = "string" };
            example[f.Key] = f.IsFile ? "" : f.Value;
        }
        return new JsonObject { ["schema"] = new JsonObject { ["type"] = "object", ["properties"] = properties }, ["example"] = example };
    }

    /// <summary>Saved examples by status code (the first per code); "default" when there are none.</summary>
    static JsonObject OpenApiResponses(RequestItem r)
    {
        JsonObject responses = [];
        foreach (var e in r.Examples)
        {
            var code = e.Status.ToString(CultureInfo.InvariantCulture);
            if (responses.ContainsKey(code)) continue;
            var response = new JsonObject { ["description"] = e.Name.Length > 0 ? e.Name : "Response" };
            if (e.Body is { Length: > 0 } body)
            {
                var mime = e.Headers.FirstOrDefault(h => h.Enabled && h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))?.Value.Split(';')[0].Trim()
                    ?? (body.TrimStart() is ['{' or '[', ..] ? "application/json" : "text/plain");
                response["content"] = new JsonObject
                {
                    [mime] = new JsonObject { ["example"] = mime.Contains("json", StringComparison.OrdinalIgnoreCase) ? JsonOrText(body) : body },
                };
            }
            responses[code] = response;
        }
        if (responses.Count == 0) responses["default"] = new JsonObject { ["description"] = "Response" };
        return responses;
    }

    /// <summary>The operation's security requirement, registering its scheme. Null for none/inherit/NTLM (no OpenAPI scheme).</summary>
    static JsonArray? Security(AuthConfig a, JsonObject schemes)
    {
        string V(string key) => a.Get(key) ?? "";
        JsonObject Http(string scheme) => new() { ["type"] = "http", ["scheme"] = scheme };
        (string Name, JsonObject Scheme)? found = a.Type switch
        {
            AuthType.Basic => ("basicAuth", Http("basic")),
            AuthType.Bearer => ("bearerAuth", Http("bearer")),
            AuthType.Digest => ("digestAuth", Http("digest")),
            AuthType.ApiKey => ("apiKey_" + NonWord().Replace(V(AuthKeys.Key), "_"), new JsonObject
            {
                ["type"] = "apiKey", ["name"] = V(AuthKeys.Key),
                ["in"] = V(AuthKeys.In).Equals("query", StringComparison.OrdinalIgnoreCase) ? "query" : "header",
            }),
            AuthType.OAuth2 => ("oauth2", OAuth2Scheme(a)),
            _ => null,
        };
        if (found is not { } s) return null;
        if (!schemes.ContainsKey(s.Name)) schemes[s.Name] = s.Scheme;
        var scopes = a.Type == AuthType.OAuth2 ? V(AuthKeys.Scope).Split(' ', StringSplitOptions.RemoveEmptyEntries) : [];
        return [new JsonObject { [s.Name] = new JsonArray([.. scopes.Select(x => (JsonNode)x)]) }];
    }

    static JsonObject OAuth2Scheme(AuthConfig a)
    {
        string V(string key) => a.Get(key) ?? "";
        var scopes = Map(V(AuthKeys.Scope).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(s => (s, "")));
        var flow = new JsonObject();
        if (V(AuthKeys.GrantType) == "authorization_code") flow["authorizationUrl"] = V(AuthKeys.AuthUrl);
        flow["tokenUrl"] = V(AuthKeys.TokenUrl);
        flow["scopes"] = scopes;
        var name = V(AuthKeys.GrantType) switch { "authorization_code" => "authorizationCode", "password" => "password", _ => "clientCredentials" };
        return new JsonObject { ["type"] = "oauth2", ["flows"] = new JsonObject { [name] = flow } };
    }

    [GeneratedRegex(@"^\{\{[^{}]+\}\}")]
    private static partial Regex LeadingVariable();
}
