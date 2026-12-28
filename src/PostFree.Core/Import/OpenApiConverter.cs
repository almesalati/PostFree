using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using static PostFree.Core.Import.ImportUtil;

namespace PostFree.Core.Import;

/// <summary>
/// OpenAPI 3.0/3.1 and Swagger 2.0 → one collection: a folder per first tag (untagged operations at the root), a request per
/// operation against <c>{{baseUrl}}</c>, request bodies from examples or generated from the schema.
/// </summary>
sealed partial class OpenApiConverter(JsonObject root, ImportResult result, string? path)
{
    const string BaseUrl = "baseUrl";
    const int MaxDepth = 8, MaxSampleNodes = 2_000;
    static readonly string[] Methods = ["get", "put", "post", "delete", "options", "head", "patch", "trace"];
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    readonly bool _swagger = root["swagger"] is not null;
    int _budget;

    internal static Folder Import(WorkspaceStore store, Workspace ws, JsonObject root, ImportResult result, string? path = null) =>
        new OpenApiConverter(root, result, path).Run(store, ws);

    Folder Run(WorkspaceStore store, Workspace ws)
    {
        var info = root["info"] as JsonObject;
        var col = store.CreateCollection(ws, NonEmpty(info?["title"]) ?? "API");
        result.Collections.Add(col);
        col.Description = NonEmpty(info?["description"]);
        var servers = Servers();
        col.Variables.Add(new KeyValue { Key = BaseUrl, Value = servers.FirstOrDefault().Url ?? "" });
        col.Auth = Security(root["security"]) ?? new();

        Dictionary<string, string?> tagDocs = [];
        foreach (var t in Arr(root["tags"])) if (NonEmpty(t["name"]) is { } tn) tagDocs.TryAdd(tn, NonEmpty(t["description"]));
        Dictionary<string, Folder> folders = [];

        foreach (var (path, pathNode) in Deref(root["paths"]) ?? [])
        {
            if (Deref(pathNode) is not { } pathItem) continue;
            var shared = Arr(pathItem["parameters"]).Select(Deref).OfType<JsonObject>().ToList();
            foreach (var (method, opNode) in pathItem)
            {
                if (!Methods.Contains(method.ToLowerInvariant()) || opNode is not JsonObject op) continue;
                var tag = op["tags"] is JsonArray tags ? NonEmpty(tags.FirstOrDefault()) : null;
                var parent = col;
                if (tag is not null && !folders.TryGetValue(tag, out parent))
                {
                    parent = folders[tag] = store.CreateFolder(col, tag);
                    parent.Description = tagDocs.GetValueOrDefault(tag);
                    store.Save(parent);
                }
                var req = store.CreateRequest(parent, NonEmpty(op["summary"]) ?? NonEmpty(op["operationId"]) ?? $"{method.ToUpperInvariant()} {path}");
                Operation(req, method, path, op, shared, col);
                store.Save(req);
            }
        }
        store.Save(col);

        if (servers.Count > 1)
            foreach (var (url, name) in servers)
            {
                var env = store.CreateEnvironment(ws, name ?? url);
                result.Environments.Add(env);
                env.CollectionId = col.Id;
                env.Variables.Add(new EnvVariable { Key = BaseUrl, Value = url });
                store.Save(env);
            }
        return col;
    }

    void Operation(RequestItem req, string method, string path, JsonObject op, List<JsonObject> shared, Folder col)
    {
        req.Method = method.ToUpperInvariant();
        req.Description = NonEmpty(op["description"]);
        // Operation parameters override path-level ones with the same name and location.
        var parameters = Arr(op["parameters"]).Select(Deref).OfType<JsonObject>().ToList();
        parameters.AddRange(shared.Where(s => !parameters.Any(p => Str(p["name"]) == Str(s["name"]) && Str(p["in"]) == Str(s["in"]))));

        List<KeyValue> query = [], form = [];
        JsonObject? bodyParam = null;
        foreach (var p in parameters)
        {
            var name = Str(p["name"]) ?? "";
            var required = Bool(p["required"]) ?? false;
            switch (Str(p["in"]))
            {
                case "path":
                    if (!col.Variables.Any(v => v.Key == name)) col.Variables.Add(new KeyValue { Key = name, Value = ParamValue(p) });
                    break;
                case "query": query.Add(new KeyValue { Key = name, Value = ParamValue(p), Enabled = required }); break;
                case "header": req.Headers.Add(new KeyValue { Key = name, Value = ParamValue(p), Enabled = required, Description = NonEmpty(p["description"]) }); break;
                case "body": bodyParam = p; break; // Swagger 2.0
                case "formData": form.Add(new KeyValue { Key = name, Value = ParamValue(p), IsFile = Str(p["type"]) == "file" }); break;
            }
        }
        req.Url = WithQuery("{{" + BaseUrl + "}}" + PathParam().Replace(path, "{{$1}}"), query, req);

        if (_swagger)
        {
            var consumes = (op["consumes"] ?? root["consumes"]) is JsonArray c ? c.Select(Str).OfType<string>().ToList() : [];
            if (form.Count > 0)
            {
                req.Body.Mode = consumes.Any(m => m.Contains("multipart", StringComparison.OrdinalIgnoreCase)) || form.Any(f => f.IsFile)
                    ? BodyMode.FormData : BodyMode.FormUrlEncoded;
                req.Body.Form = form;
            }
            else if (bodyParam is not null)
                Body(req, consumes.FirstOrDefault() ?? "application/json", bodyParam["schema"], Example(bodyParam["schema"]));
        }
        else if (Deref(op["requestBody"])?["content"] is JsonObject content && content.FirstOrDefault() is var (mediaType, media) && media is JsonObject m)
            Body(req, mediaType, m["schema"], MediaExample(m));

        if (op["security"] is not null) req.Auth = Security(op["security"]) ?? new();
    }

    void Body(RequestItem req, string mediaType, JsonNode? schema, JsonNode? example)
    {
        var body = req.Body;
        var type = mediaType.Split(';')[0].Trim().ToLowerInvariant();
        if (type is "application/x-www-form-urlencoded" or "multipart/form-data")
        {
            body.Mode = type[0] == 'm' ? BodyMode.FormData : BodyMode.FormUrlEncoded;
            var props = Deref(schema)?["properties"] as JsonObject;
            if (example is JsonObject fields)
                body.Form = [.. fields.Select(f =>
                {
                    var prop = Deref(props?[f.Key]);
                    var file = body.Mode == BodyMode.FormData && (Str(prop?["format"]) == "binary" || Str(prop?["type"]) == "file");
                    return new KeyValue { Key = f.Key, Value = file ? "" : Str(f.Value) ?? "", IsFile = file };
                })];
        }
        else if (type.Contains("json", StringComparison.Ordinal))
        {
            body.Mode = BodyMode.Json;
            body.Raw = example?.ToJsonString(Indented);
            if (type != "application/json") body.ContentType = type;
        }
        else
        {
            body.Mode = BodyMode.Raw;
            body.ContentType = type;
            body.Raw = example is JsonValue ? Str(example) : example?.ToJsonString(Indented);
        }
    }

    // ---------- examples and schema samples ----------

    /// <summary>3.x media type: <c>example</c>, else the first of <c>examples</c>, else a sample of the schema.</summary>
    JsonNode? MediaExample(JsonObject media) =>
        media["example"]?.DeepClone()
        ?? (media["examples"] is JsonObject examples && examples.Select(e => Deref(e.Value)?["value"]).FirstOrDefault(x => x is not null) is { } first ? first.DeepClone() : null)
        ?? Example(media["schema"]);

    JsonNode? Example(JsonNode? schema)
    {
        _budget = MaxSampleNodes;
        return Sample(schema, 0, []);
    }

    /// <summary>An example value for a schema: its example/default/enum, else a placeholder by type. Cycles are cut off.</summary>
    JsonNode? Sample(JsonNode? node, int depth, HashSet<string> refs)
    {
        if (depth > MaxDepth || --_budget < 0 || node is not JsonObject s) return null;
        if (Str(s["$ref"]) is { } r)
        {
            if (!refs.Add(r)) return null;
            try { return Sample(Resolve(r), depth + 1, refs); }
            finally { refs.Remove(r); }
        }
        if (s["example"] is { } ex) return ex.DeepClone();
        if (s["examples"] is JsonArray { Count: > 0 } exs) return exs[0]?.DeepClone();
        if (s["default"] is { } def) return def.DeepClone();
        if (s["const"] is { } constant) return constant.DeepClone();
        if (s["enum"] is JsonArray { Count: > 0 } en) return en[0]?.DeepClone();
        if (s["allOf"] is JsonArray all)
        {
            var merged = new JsonObject();
            foreach (var part in all)
                if (Sample(part, depth + 1, refs) is JsonObject o)
                    foreach (var (k, v) in o.ToList()) { o.Remove(k); merged[k] = v; }
            return merged;
        }
        if ((s["oneOf"] ?? s["anyOf"]) is JsonArray { Count: > 0 } choices) return Sample(choices[0], depth + 1, refs);

        var type = s["type"] is JsonArray types ? types.Select(Str).FirstOrDefault(t => t != "null") : Str(s["type"]);
        type ??= s["properties"] is not null ? "object" : s["items"] is not null ? "array" : null;
        switch (type)
        {
            case "object":
                var obj = new JsonObject();
                foreach (var (key, prop) in s["properties"] as JsonObject ?? [])
                    obj[key] = Sample(prop, depth + 1, refs);
                return obj;
            case "array":
                return Sample(s["items"], depth + 1, refs) is { } item ? new JsonArray(item) : new JsonArray();
            case "string":
                return Str(s["format"]) switch
                {
                    "date-time" => "2024-01-01T00:00:00Z",
                    "date" => "2024-01-01",
                    "uuid" => "00000000-0000-0000-0000-000000000000",
                    "email" => "user@example.com",
                    "uri" or "url" => "https://example.com",
                    "binary" => "",
                    _ => "string",
                };
            case "integer" or "number": return 0;
            case "boolean": return false;
            default: return null;
        }
    }

    /// <summary>A parameter's explicit example (never a generated placeholder), as text.</summary>
    string ParamValue(JsonObject p)
    {
        var schema = Deref(p["schema"]);
        var value = p["example"]
            ?? (p["examples"] is JsonObject exs ? exs.Select(e => Deref(e.Value)?["value"]).FirstOrDefault(v => v is not null) : null)
            ?? schema?["example"] ?? schema?["default"] ?? (schema?["enum"] as JsonArray)?.FirstOrDefault()
            ?? p["default"] ?? (p["enum"] as JsonArray)?.FirstOrDefault();
        return Str(value) ?? "";
    }

    // ---------- refs ----------

    /// <summary>Follows <c>$ref</c>s (a bounded number of hops) to the object they point at.</summary>
    JsonObject? Deref(JsonNode? node)
    {
        for (var hops = 0; hops < 16 && node is JsonObject o; hops++)
        {
            if (Str(o["$ref"]) is not { } r) return o;
            node = Resolve(r);
        }
        return null;
    }

    /// <summary>
    /// A JSON pointer in this file (<c>#/components/schemas/Pet</c>) or in one beside it (<c>schemas/pet.yaml#/Pet</c>, or all of it).
    /// What can't be read is reported and resolves to null.
    /// </summary>
    JsonNode? Resolve(string reference)
    {
        var hash = reference.IndexOf('#');
        var (file, pointer) = hash < 0 ? (reference, "") : (reference[..hash], reference[(hash + 1)..]);
        JsonNode? node = root;
        if (file.Length > 0)
        {
            var at = file[0] != FileMark ? _files.Count == 0 ? -1 : FileIndex(_files[0].Path, file)
                : int.TryParse(file.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n < _files.Count ? n : -1;
            if (at < 0)
            {
                result.Warn($"External reference \"{reference}\" was not resolved.");
                return null;
            }
            node = Read(_files[at]);
        }
        if (pointer.Length == 0) return node;
        if (pointer[0] != '/')
        {
            result.Warn($"Reference \"#{pointer}\" was not resolved.");
            return null;
        }
        foreach (var part in pointer[1..].Split('/'))
            node = node is JsonObject o ? o[Uri.UnescapeDataString(part).Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)] : null;
        return node;
    }

    sealed class SpecFile(string path)
    {
        public string Path => path;
        public bool Loaded { get; set; }
        public JsonNode? Root { get; set; }
    }

    /// <summary>Starts a <c>$ref</c> rewritten to a file's number in <see cref="_files"/>, so it means the same wherever it is followed from.</summary>
    const char FileMark = '\u0001';

    /// <summary>The imported file, then those its references reach; empty when it has no place on disk.</summary>
    readonly List<SpecFile> _files = path is null ? [] : [new(Path.GetFullPath(path)) { Loaded = true, Root = root }];

    /// <summary>
    /// The number of the file <paramref name="reference"/> names, relative to the file <paramref name="from"/>; -1 for one that isn't
    /// followed. The definition may come from anyone: only relative paths to .json and .yaml files, so it can't reach a URL, a
    /// network share or a file of another kind.
    /// </summary>
    int FileIndex(string from, string reference)
    {
        var name = Uri.UnescapeDataString(reference);
        if (name.AsSpan().ContainsAny(':', '\0') || name[0] is '/' or '\\' || Path.IsPathRooted(name)
            || Path.GetExtension(name).ToLowerInvariant() is not (".json" or ".yaml" or ".yml")) return -1;
        var full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(from)!, name));
        var at = _files.FindIndex(f => string.Equals(f.Path, full, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));
        if (at >= 0) return at;
        _files.Add(new(full));
        return _files.Count - 1;
    }

    JsonNode? Read(SpecFile file)
    {
        if (file.Loaded) return file.Root;
        file.Loaded = true;
        try
        {
            file.Root = ImportDetector.Parse(File.ReadAllText(file.Path).TrimStart('\uFEFF'));
            Rebase(file.Root, file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            result.Warn($"Referenced file \"{Path.GetRelativePath(Path.GetDirectoryName(_files[0].Path)!, file.Path)}\" could not be read: {ex.Message}");
        }
        return file.Root;
    }

    /// <summary>Rewrites the references in a file from "relative to it" to file numbers. One that isn't followed stays, and is reported when met.</summary>
    void Rebase(JsonNode? node, SpecFile file)
    {
        if (node is JsonArray items) foreach (var item in items) Rebase(item, file);
        if (node is not JsonObject o) return;
        foreach (var (key, value) in o.ToList())
        {
            if (key != "$ref" || value is not JsonValue || Str(value) is not { Length: > 0 } reference) { Rebase(value, file); continue; }
            var hash = reference.IndexOf('#');
            var at = hash == 0 ? _files.IndexOf(file) : FileIndex(file.Path, hash < 0 ? reference : reference[..hash]);
            if (at >= 0) o[key] = $"{FileMark}{at}{(hash < 0 ? "" : reference[hash..])}";
        }
    }

    // ---------- servers and security ----------

    List<(string Url, string? Name)> Servers()
    {
        if (_swagger)
        {
            var host = NonEmpty(root["host"]);
            var basePath = (NonEmpty(root["basePath"]) ?? "").TrimEnd('/');
            if (host is null) return basePath.Length > 0 ? [(basePath, null)] : [];
            var schemes = root["schemes"] is JsonArray a ? a.Select(Str).OfType<string>().ToList() : [];
            return [.. (schemes.Count > 0 ? schemes : ["https"]).Select(s => ($"{s}://{host}{basePath}", (string?)null))];
        }
        return
        [
            .. Arr(root["servers"])
                .Select(s => (Url: ServerVariable().Replace(Str(s["url"]) ?? "", m => Str(s["variables"]?[m.Groups[1].Value]?["default"]) ?? m.Value).TrimEnd('/'),
                    Name: NonEmpty(s["description"])))
                .Where(s => s.Url.Length > 0),
        ];
    }

    /// <summary>The first supported scheme of a security requirement list. Null when absent or nothing is supported; None for <c>[]</c>.</summary>
    AuthConfig? Security(JsonNode? requirements)
    {
        if (requirements is not JsonArray list) return null;
        if (list.Count == 0) return new AuthConfig { Type = AuthType.None };
        var schemes = Deref(_swagger ? root["securityDefinitions"] : root["components"]?["securitySchemes"]);
        foreach (var requirement in list.OfType<JsonObject>())
            foreach (var (name, scopes) in requirement)
                if (Scheme(name, Deref(schemes?[name]), scopes) is { } auth) return auth;
        return null;
    }

    AuthConfig? Scheme(string name, JsonObject? s, JsonNode? scopes)
    {
        if (s is null) return null;
        AuthConfig Make(AuthType type, params (string Key, string? Value)[] values)
        {
            var auth = new AuthConfig { Type = type };
            foreach (var (key, value) in values) if (value is not null) auth.Values[key] = value;
            return auth;
        }
        var type = Str(s["type"]);
        var httpScheme = (Str(s["scheme"]) ?? "").ToLowerInvariant();
        switch (type)
        {
            case "basic" or "http" when type == "basic" || httpScheme == "basic":
                return Make(AuthType.Basic, (AuthKeys.Username, "{{username}}"), (AuthKeys.Password, "{{password}}"));
            case "http" when httpScheme == "bearer":
                return Make(AuthType.Bearer, (AuthKeys.Token, "{{bearerToken}}"));
            case "http" when httpScheme == "digest":
                return Make(AuthType.Digest, (AuthKeys.Username, "{{username}}"), (AuthKeys.Password, "{{password}}"));
            case "apiKey" when Str(s["in"]) is "header" or "query":
                return Make(AuthType.ApiKey, (AuthKeys.Key, Str(s["name"])), (AuthKeys.Value, "{{apiKey}}"), (AuthKeys.In, Str(s["in"])));
            case "oauth2":
                return OAuth2(s, scopes);
        }
        result.Warn($"Security scheme \"{name}\" ({type}) is not supported.");
        return null;
    }

    /// <summary>Best effort: the first of authorization code, client credentials or password; implicit flows are not run by the engine.</summary>
    AuthConfig? OAuth2(JsonObject s, JsonNode? scopes)
    {
        (string Grant, JsonObject? Flow) flow = ("", null);
        if (_swagger)
        {
            var grant = Str(s["flow"]) switch { "accessCode" => "authorization_code", "application" => "client_credentials", "password" => "password", _ => null };
            if (grant is not null) flow = (grant, s);
        }
        else
            foreach (var (key, grant) in new[] { ("authorizationCode", "authorization_code"), ("clientCredentials", "client_credentials"), ("password", "password") })
                if (s["flows"]?[key] is JsonObject f) { flow = (grant, f); break; }
        if (flow.Flow is not { } fl)
        {
            result.Warn("Only the authorization code, client credentials and password OAuth 2.0 flows are imported.");
            return null;
        }
        var scope = scopes is JsonArray { Count: > 0 } wanted ? string.Join(" ", wanted.Select(Str)) : null;
        var auth = new AuthConfig { Type = AuthType.OAuth2 };
        auth.Values[AuthKeys.GrantType] = flow.Grant;
        foreach (var (key, value) in new[]
        {
            (AuthKeys.AuthUrl, Str(fl["authorizationUrl"])), (AuthKeys.TokenUrl, Str(fl["tokenUrl"])), (AuthKeys.Scope, scope),
            (AuthKeys.ClientId, "{{clientId}}"), (AuthKeys.ClientSecret, "{{clientSecret}}"),
        })
            if (value is not null) auth.Values[key] = value;
        return auth;
    }

    [GeneratedRegex(@"\{([^{}/]+)\}")]
    private static partial Regex PathParam();

    [GeneratedRegex(@"\{([^{}]+)\}")]
    private static partial Regex ServerVariable();
}
