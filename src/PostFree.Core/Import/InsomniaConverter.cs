using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using static PostFree.Core.Import.ImportUtil;

namespace PostFree.Core.Import;

/// <summary>
/// Insomnia v4 export (JSON or YAML, a flat <c>resources</c> list linked by <c>parentId</c>) and v5 YAML (nested <c>collection</c>
/// tree, environment files) → PostFree model. A workspace becomes a collection; its base environment the collection variables,
/// its sub-environments environments; an embedded API spec is imported as OpenAPI.
/// </summary>
sealed partial class InsomniaConverter(WorkspaceStore store, Workspace ws, ImportResult result,
    Func<JsonObject, IEnumerable<JsonObject>> childrenOf, Func<JsonObject, string?> kindOf)
{
    const string FolderKind = "folder", HttpKind = "request", WebSocketKind = "websocket", GrpcKind = "grpc";

    // v4 resource types read here (everything else is reported as skipped).
    static readonly HashSet<string> V4Types =
        ["workspace", "request_group", "request", "websocket_request", "websocket_payload", "grpc_request", "environment", "api_spec", "cookie_jar"];

    bool _templateTags;
    /// <summary>Insomnia-only script APIs met (insomnia.parentFolders, .cookies, .vault): kept as written, named in one warning.</summary>
    readonly SortedSet<string> _unsupportedScriptApis = new(StringComparer.Ordinal);
    int _protoFiles;

    internal static void Import(WorkspaceStore store, Workspace ws, JsonObject root, ImportResult result)
    {
        InsomniaConverter c;
        if (root["resources"] is JsonArray)
        {
            var resources = Arr(root["resources"]).ToList();
            var byParent = resources.ToLookup(r => Str(r["parentId"]) ?? "");
            c = new InsomniaConverter(store, ws, result, r => byParent[Str(r["_id"]) ?? ""], KindV4);
            c.ImportV4(resources, byParent);
        }
        else
        {
            c = new InsomniaConverter(store, ws, result, r => Arr(r["children"]), KindV5);
            c.ImportV5(root);
        }
        if (c._templateTags) result.Warn("Insomnia template tags ({% … %}) were kept as text; replace them with variables or scripts.");
        if (c._unsupportedScriptApis.Count > 0)
            result.Warn($"Scripts use Insomnia-only APIs that PostFree doesn't have ({string.Join(", ", c._unsupportedScriptApis.Select(a => "insomnia." + a))}); those lines fail until rewritten.");
        if (c._protoFiles > 0) result.Warn($"{c._protoFiles} gRPC request(s) used Insomnia proto files; they were set to server reflection.");
    }

    static string? KindV4(JsonObject r) => Str(r["_type"]) switch
    {
        "request_group" => FolderKind,
        "request" => HttpKind,
        "websocket_request" => WebSocketKind,
        "grpc_request" => GrpcKind,
        _ => null,
    };

    static string? KindV5(JsonObject r)
    {
        var id = Str(r["meta"]?["id"]) ?? "";
        if (r["children"] is JsonArray || id.StartsWith("fld_", StringComparison.Ordinal)) return FolderKind;
        if (id.StartsWith("ws-req", StringComparison.Ordinal)) return WebSocketKind;
        if (id.StartsWith("greq", StringComparison.Ordinal)) return GrpcKind;
        return r["url"] is not null || r["method"] is not null ? HttpKind : null;
    }

    // ---------- v4 ----------

    void ImportV4(List<JsonObject> resources, ILookup<string, JsonObject> byParent)
    {
        foreach (var skipped in resources.Select(r => Str(r["_type"]) ?? "?").Where(t => !V4Types.Contains(t)).GroupBy(t => t))
            result.Warn($"Skipped {skipped.Count()} Insomnia \"{skipped.Key}\" resource(s).");

        var ids = resources.Select(r => Str(r["_id"])).OfType<string>().ToHashSet();
        List<(string Name, List<JsonObject> Kids)> workspaces =
        [
            .. resources.Where(r => Str(r["_type"]) == "workspace")
                .Select(w => (Str(w["name"]) ?? "Insomnia", byParent[Str(w["_id"]) ?? ""].ToList())),
        ];
        // A partial export without its workspace: orphans go into one collection.
        var orphans = resources.Where(r => Str(r["_type"]) != "workspace" && !ids.Contains(Str(r["parentId"]) ?? "")).ToList();
        if (orphans.Count > 0) workspaces.Add(("Insomnia", orphans));

        foreach (var (name, kids) in workspaces)
        {
            foreach (var spec in kids.Where(k => Str(k["_type"]) == "api_spec")) Spec(spec["contents"]);
            var items = kids.Where(k => kindOf(k) is not null).ToList();
            Folder? col = null;
            if (items.Count > 0)
            {
                col = NewCollection(name, null);
                ImportItems(col, items);
            }
            foreach (var baseEnv in kids.Where(k => Str(k["_type"]) == "environment"))
                Environments(baseEnv, byParent[Str(baseEnv["_id"]) ?? ""].Where(e => Str(e["_type"]) == "environment"), col);
        }
    }

    // ---------- v5 ----------

    void ImportV5(JsonObject root)
    {
        var type = Str(root["type"]) ?? "";
        if (root["spec"] is JsonObject spec) Spec(spec["contents"]);
        Folder? col = null;
        if (root["collection"] is JsonArray items)
        {
            col = NewCollection(Str(root["name"]) ?? "Insomnia", NonEmpty(root["description"]));
            ImportItems(col, Arr(items));
        }
        var envs = root["environments"] as JsonObject ?? (type.StartsWith("environment.", StringComparison.Ordinal) ? root : null);
        if (envs is not null) Environments(envs, Arr(envs["subEnvironments"]), col);
    }

    // ---------- tree ----------

    Folder NewCollection(string name, string? description)
    {
        var col = store.CreateCollection(ws, name);
        result.Collections.Add(col);
        col.Description = description;
        store.Save(col);
        return col;
    }

    void ImportItems(Folder parent, IEnumerable<JsonObject> items)
    {
        foreach (var item in items.OrderBy(i => Num(i["metaSortKey"]) ?? Num(i["meta"]?["sortKey"]) ?? 0))
        {
            var name = NonEmpty(item["name"]) ?? "untitled";
            switch (kindOf(item))
            {
                case FolderKind:
                    var folder = store.CreateFolder(parent, name);
                    folder.Description = NonEmpty(item["description"]);
                    folder.Auth = ReadAuth(item["authentication"], name);
                    FolderEnvironment(item, parent.Collection, name);
                    Scripts(item, folder);
                    store.Save(folder);
                    ImportItems(folder, childrenOf(item));
                    break;
                case HttpKind:
                    var req = store.CreateRequest(parent, name);
                    ReadHttp(req, item);
                    store.Save(req);
                    break;
                case WebSocketKind:
                    var socket = store.CreateRequest(parent, name, RequestKind.WebSocket);
                    ReadWebSocket(socket, item);
                    store.Save(socket);
                    break;
                case GrpcKind:
                    if (GrpcMethod(item) is not { } method)
                    {
                        result.Warn($"Skipped gRPC request \"{name}\": it has no method selected.");
                        break;
                    }
                    var grpc = store.CreateRequest(parent, name, RequestKind.Grpc);
                    ReadGrpc(grpc, item, method);
                    store.Save(grpc);
                    break;
            }
        }
    }

    void ReadHttp(RequestItem req, JsonObject o)
    {
        req.Description = NonEmpty(o["description"]);
        req.Method = (NonEmpty(o["method"]) ?? "GET").ToUpperInvariant();
        req.Headers = [.. Pairs(o["headers"])];
        req.Auth = ReadAuth(o["authentication"], req.Name);
        req.Url = WithQuery(Vars(Str(o["url"]) ?? ""), Pairs(o["parameters"]), req);
        req.Body = ReadBody(o["body"] as JsonObject, req);
        Scripts(o, req);
    }

    void ReadWebSocket(RequestItem req, JsonObject o)
    {
        req.Description = NonEmpty(o["description"]);
        req.Headers = [.. Pairs(o["headers"])];
        req.Auth = ReadAuth(o["authentication"], req.Name);
        req.Url = WithQuery(Vars(Str(o["url"]) ?? ""), Pairs(o["parameters"]), req);
        req.WebSocket!.Messages = [.. childrenOf(o).Where(p => Str(p["_type"]) == "websocket_payload").Select(p => Vars(Str(p["value"]) ?? ""))];
    }

    static (string Service, string Method)? GrpcMethod(JsonObject o) =>
        (Str(o["protoMethodName"]) ?? "").Trim('/').Split('/') is [{ Length: > 0 } service, { Length: > 0 } method] ? (service, method) : null;

    void ReadGrpc(RequestItem req, JsonObject o, (string Service, string Method) method)
    {
        req.Description = NonEmpty(o["description"]);
        var url = Vars(Str(o["url"]) ?? "");
        var tls = url.StartsWith("grpcs://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        var host = url.Contains("://", StringComparison.Ordinal) ? url[(url.IndexOf("://", StringComparison.Ordinal) + 3)..] : url;
        req.Url = (tls ? "https://" : "http://") + host;
        req.Headers = [.. Pairs(o["metadata"])];
        // NOTE: Insomnia's stored proto files are not imported; requests use server reflection. Upgrade path: write the
        // proto_file resources next to the workspace and point ProtoFiles at them.
        if (NonEmpty(o["protoFileId"]) is not null) _protoFiles++;
        var g = req.Grpc!;
        (g.Service, g.Method, g.UseReflection, g.Plaintext) = (method.Service, method.Method, true, !tls);
        g.Message = Vars(NonEmpty(o["body"]?["text"]) ?? "{}");
    }

    RequestBody ReadBody(JsonObject? b, RequestItem req)
    {
        var body = new RequestBody();
        if (b is null) return body;
        var mime = (Str(b["mimeType"]) ?? "").Split(';')[0].Trim().ToLowerInvariant();
        var text = Str(b["text"]);
        switch (mime)
        {
            case "application/x-www-form-urlencoded":
                body.Mode = BodyMode.FormUrlEncoded;
                body.Form = [.. Pairs(b["params"])];
                break;
            case "multipart/form-data":
                body.Mode = BodyMode.FormData;
                body.Form = [.. Arr(b["params"]).Select(p =>
                {
                    var kv = Pair(p);
                    if (Str(p["type"]) == "file") (kv.IsFile, kv.Value) = (true, Str(p["fileName"]) ?? "");
                    return kv;
                })];
                break;
            case "application/graphql":
                req.Kind = RequestKind.GraphQL;
                body.Mode = BodyMode.GraphQL;
                try
                {
                    var gql = JsonNode.Parse(text ?? "{}");
                    body.Raw = Vars(Str(gql?["query"]) ?? "");
                    body.GraphQLVariables = gql?["variables"] is { } v ? Vars(v is JsonValue ? Str(v) ?? "" : v.ToJsonString()) : null;
                }
                catch (JsonException) { body.Raw = Vars(text ?? ""); }
                break;
            case "application/octet-stream":
                body.Mode = BodyMode.Binary;
                body.FilePath = NonEmpty(b["fileName"]);
                break;
            case "" when text is null:
                break;
            case "application/json":
                body.Mode = BodyMode.Json;
                body.Raw = Vars(text ?? "");
                break;
            default:
                body.Mode = BodyMode.Raw;
                body.Raw = Vars(text ?? "");
                body.ContentType = mime.Length > 0 ? mime : null;
                break;
        }
        return body;
    }

    AuthConfig ReadAuth(JsonNode? node, string itemName)
    {
        if (node is not JsonObject a || NonEmpty(a["type"]) is not { } type) return new(); // {} = inherit from the parent
        if (Bool(a["disabled"]) == true || type == "none") return new() { Type = AuthType.None };
        AuthConfig Make(AuthType t, params (string Key, string? Value)[] values)
        {
            var auth = new AuthConfig { Type = t };
            foreach (var (key, value) in values)
                if (value is not null) auth.Values[key] = Vars(value);
            return auth;
        }
        string? S(string key) => Str(a[key]);
        switch (type)
        {
            case "basic": return Make(AuthType.Basic, (AuthKeys.Username, S("username")), (AuthKeys.Password, S("password")));
            case "digest": return Make(AuthType.Digest, (AuthKeys.Username, S("username")), (AuthKeys.Password, S("password")));
            case "ntlm": return Make(AuthType.Ntlm, (AuthKeys.Username, S("username")), (AuthKeys.Password, S("password")), (AuthKeys.Domain, S("domain")));
            case "bearer": return Make(AuthType.Bearer, (AuthKeys.Token, S("token")));
            case "apikey":
                if (S("addTo") == "cookie") result.Warn($"API key auth on \"{itemName}\" is sent as a cookie in Insomnia; imported as a header.");
                return Make(AuthType.ApiKey, (AuthKeys.Key, S("key")), (AuthKeys.Value, S("value")), (AuthKeys.In, S("addTo") == "queryParams" ? "query" : "header"));
            case "oauth2":
                // NOTE: best effort: the three grants the engine runs; implicit/refresh grants keep the URLs and client only.
                var grant = S("grantType") switch { "authorization_code" => "authorization_code", "client_credentials" => "client_credentials", "password" => "password", _ => null };
                if (grant is null) result.Warn($"OAuth 2.0 grant \"{S("grantType")}\" on \"{itemName}\" is not supported; pick a grant type after import.");
                return Make(AuthType.OAuth2, (AuthKeys.GrantType, grant), (AuthKeys.AuthUrl, S("authorizationUrl")), (AuthKeys.TokenUrl, S("accessTokenUrl")),
                    (AuthKeys.ClientId, S("clientId")), (AuthKeys.ClientSecret, S("clientSecret")), (AuthKeys.Scope, S("scope")),
                    (AuthKeys.RedirectUri, S("redirectUrl")), (AuthKeys.Username, S("username")), (AuthKeys.Password, S("password")));
            default:
                result.Warn($"Auth type \"{type}\" on \"{itemName}\" is not supported; it inherits instead.");
                return new();
        }
    }

    /// <summary>
    /// A request's or folder's pre-request and after-response scripts (v4 preRequestScript / afterResponseScript, v5 scripts.*).
    /// Insomnia's script API follows Postman's, so <c>insomnia.</c> becomes <c>pf.</c>; the base environment is imported as
    /// collection variables, so <c>insomnia.baseEnvironment</c> becomes <c>pf.collectionVariables</c>.
    /// </summary>
    // NOTE: a token match, as for Postman's pm.: "insomnia." inside a string or comment is renamed too; parsing the script is the upgrade.
    void Scripts(JsonObject o, TreeItem target)
    {
        if ((NonEmpty(o["preRequestScript"]) ?? NonEmpty(o["scripts"]?["preRequest"])) is { } pre) target.Scripts.PreRequest = Script(pre);
        if ((NonEmpty(o["afterResponseScript"]) ?? NonEmpty(o["scripts"]?["afterResponse"])) is { } post) target.Scripts.Test = Script(post);
    }

    string Script(string code)
    {
        foreach (Match m in InsomniaOnly().Matches(code)) _unsupportedScriptApis.Add(m.Groups[1].Value);
        return InsomniaCall().Replace(BaseEnvironmentCall().Replace(code, "pf.collectionVariables."), "pf.");
    }

    [GeneratedRegex(@"(?<![\w.$])insomnia\.")] private static partial Regex InsomniaCall();
    [GeneratedRegex(@"(?<![\w.$])insomnia\.baseEnvironment\.")] private static partial Regex BaseEnvironmentCall();
    [GeneratedRegex(@"(?<![\w.$])insomnia\.(parentFolders|cookies|vault)\b")] private static partial Regex InsomniaOnly();

    // ---------- environments ----------

    /// <summary>Base environment → collection variables (or an environment when there is no collection); sub-environments → environments.</summary>
    void Environments(JsonObject baseEnv, IEnumerable<JsonObject> subs, Folder? col)
    {
        var baseVars = Variables(baseEnv);
        if (col is not null)
        {
            foreach (var v in baseVars)
            {
                if (v.Secret) result.Warn($"Secret \"{v.Key}\" of the base environment was left empty (collection variables are committed).");
                col.Variables.Add(new KeyValue { Key = v.Key, Value = v.Secret ? "" : v.Value, Enabled = v.Enabled });
            }
            store.Save(col);
        }
        else if (baseVars.Count > 0) Environment(NonEmpty(baseEnv["name"]) ?? "Base Environment", baseVars);
        foreach (var sub in subs) Environment(NonEmpty(sub["name"]) ?? "Environment", Variables(sub));
    }

    void Environment(string name, List<EnvVariable> vars)
    {
        var env = store.CreateEnvironment(ws, name);
        result.Environments.Add(env);
        Dictionary<string, string> secrets = [];
        foreach (var v in vars)
        {
            if (v.Secret) (secrets[v.Key], v.Value) = (v.Value, "");
            env.Variables.Add(v);
        }
        store.Save(env);
        if (secrets.Count > 0) result.Secrets[env.Id] = secrets;
    }

    /// <summary>An environment's <c>data</c> (nested objects flatten to dotted keys) or its key-value list (<c>kvPairData</c>).</summary>
    List<EnvVariable> Variables(JsonObject env)
    {
        if (Str(env["environmentType"]) == "kv" && env["kvPairData"] is JsonArray kv)
            return [.. Arr(kv).Select(p => new EnvVariable
            {
                Key = Str(p["name"]) ?? "",
                Value = Vars(Str(p["value"]) ?? ""),
                Enabled = Bool(p["enabled"]) ?? true,
                Secret = Str(p["type"]) == "secret",
            })];
        List<EnvVariable> vars = [];
        Flatten(env["data"], "", vars);
        return vars;
    }

    void Flatten(JsonNode? data, string prefix, List<EnvVariable> into)
    {
        if (data is not JsonObject o) return;
        foreach (var (key, value) in o)
        {
            if (value is JsonObject nested) Flatten(nested, prefix + key + ".", into);
            else into.Add(new EnvVariable { Key = prefix + key, Value = Vars(Str(value) ?? "") });
        }
    }

    /// <summary>A folder's own environment: the model has collection-level variables only, so it is merged into those.</summary>
    void FolderEnvironment(JsonObject folder, Folder col, string name)
    {
        List<EnvVariable> vars = [];
        Flatten(folder["environment"], "", vars);
        if (vars.Count == 0) return;
        foreach (var v in vars.Where(v => !col.Variables.Any(c => c.Key == v.Key)))
            col.Variables.Add(new KeyValue { Key = v.Key, Value = v.Value });
        store.Save(col);
        result.Warn($"Folder \"{name}\" has its own environment; its variables were merged into the collection variables.");
    }

    void Spec(JsonNode? contents)
    {
        JsonNode? node = contents;
        if (contents is JsonValue)
        {
            if (NonEmpty(contents) is not { } text) return;
            try { node = ImportDetector.Parse(text); }
            catch (InvalidDataException ex)
            {
                result.Warn($"The embedded API spec could not be read: {ex.Message}");
                return;
            }
        }
        if (node is JsonObject o && ImportDetector.Detect(o) is ImportFormat.OpenApi or ImportFormat.Swagger)
            OpenApiConverter.Import(store, ws, o, result);
    }

    // ---------- helpers ----------

    IEnumerable<KeyValue> Pairs(JsonNode? list) => Arr(list).Select(Pair);

    KeyValue Pair(JsonObject p) => new()
    {
        Key = Vars(Str(p["name"]) ?? ""),
        Value = Vars(Str(p["value"]) ?? ""),
        Enabled = !(Bool(p["disabled"]) ?? false),
        Description = NonEmpty(p["description"]),
    };

    /// <summary><c>{{ _.name }}</c> → <c>{{name}}</c>; faker/now/uuid tags become dynamic variables, other tags are kept and reported.</summary>
    string Vars(string text)
    {
        text = InsomniaTemplateTags.Map(text);
        if (text.Contains("{%", StringComparison.Ordinal)) _templateTags = true;
        return text.Contains("{{", StringComparison.Ordinal) ? VarPattern().Replace(text, "{{$1}}") : text;
    }

    [GeneratedRegex(@"\{\{\s*(?:_\.)?([^{}\s]+)\s*\}\}")]
    private static partial Regex VarPattern();
}
