using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using static PostFree.Core.Import.ImportUtil;

namespace PostFree.Core.Import;

/// <summary>
/// Insomnia v4 export (JSON or YAML, a flat <c>resources</c> list linked by <c>parentId</c>) and v5 YAML (nested <c>collection</c>
/// tree, environment files) → PostFree model. A workspace becomes a collection; its base environment the collection variables (an
/// environment when it is the only one), its sub-environments environments locked to that collection; an embedded API spec is
/// imported as OpenAPI.
/// </summary>
sealed partial class InsomniaConverter(WorkspaceStore store, Workspace ws, ImportResult result,
    Func<JsonObject, IEnumerable<JsonObject>> childrenOf, Func<JsonObject, string?> kindOf)
{
    const string FolderKind = "folder", HttpKind = "request", WebSocketKind = "websocket", SocketIoKind = "socketio", GrpcKind = "grpc";
    const int MaxFolderDepth = 256;
    const string BaseName = "Base Environment", VaultData = "__insomnia_vault";

    // v4 resource types read here (everything else is reported as skipped).
    static readonly HashSet<string> V4Types =
        ["workspace", "request_group", "request", "websocket_request", "websocket_payload", "socketio_request", "socketio_payload", "grpc_request",
            "example", "environment", "api_spec", "cookie_jar", "proto_file", "proto_directory"];

    bool _templateTags, _filters, _vault;
    /// <summary>Insomnia-only script APIs met (insomnia.parentFolders, .cookies, .vault): kept as written, named in one warning.</summary>
    readonly SortedSet<string> _unsupportedScriptApis = new(StringComparer.Ordinal);
    int _protoFiles;
    /// <summary>The .proto files written, by resource id: the path a request names, and the folder its imports start from (null: its own).</summary>
    readonly Dictionary<string, (string File, string? ImportPath)> _protos = [];
    /// <summary>Items already converted: an item reached twice (duplicate ids, a parent loop) is taken once.</summary>
    readonly HashSet<JsonObject> _seen = [];
    /// <summary>The current workspace's base environment.</summary>
    List<EnvVariable> _base = [];
    /// <summary>The base environment is the workspace's only one: it is imported as an environment, not as collection variables.</summary>
    bool _baseIsEnvironment;
    /// <summary>Values the current collection has from the base and folder environments, to report folders that disagree.</summary>
    readonly Dictionary<string, string> _values = [];

    internal static void Import(WorkspaceStore store, Workspace ws, JsonObject root, ImportResult result)
    {
        InsomniaConverter c;
        if (root["resources"] is JsonArray)
        {
            var resources = Arr(root["resources"]).ToList();
            var byParent = resources.ToLookup(r => Str(r["parentId"]) ?? "");
            c = new InsomniaConverter(store, ws, result, r => Str(r["_id"]) is { Length: > 0 } id ? byParent[id] : [], KindV4);
            c.ImportV4(resources, ours: Str(root["__export_source"]) == "postfree");
        }
        else
        {
            c = new InsomniaConverter(store, ws, result, r => Arr(r["children"]), KindV5);
            c.ImportV5(root);
        }
        if (c._templateTags) result.Warn("Insomnia template tags ({% … %}) were kept as text; replace them with variables or scripts.");
        if (c._filters) result.Warn("Insomnia filters ({{ name | filter }}) were kept as text; replace them with variables or scripts.");
        if (c._vault) result.Warn("Vault secrets are not readable in an Insomnia export; their variables (vault.…) were left empty.");
        if (c._unsupportedScriptApis.Count > 0)
            result.Warn($"Scripts use Insomnia-only APIs that PostFree doesn't have ({string.Join(", ", c._unsupportedScriptApis.Select(a => "insomnia." + a))}); those lines fail until rewritten.");
        if (c._protoFiles > 0) result.Warn($"{c._protoFiles} gRPC request(s) use proto files that the export does not hold; they were set to server reflection.");
    }

    static string? KindV4(JsonObject r) => Str(r["_type"]) switch
    {
        "request_group" => FolderKind,
        "request" => HttpKind,
        "websocket_request" => WebSocketKind,
        "socketio_request" => SocketIoKind,
        "grpc_request" => GrpcKind,
        _ => null,
    };

    static string? KindV5(JsonObject r)
    {
        var id = Str(r["meta"]?["id"]) ?? "";
        if (r["children"] is JsonArray || id.StartsWith("fld_", StringComparison.Ordinal)) return FolderKind;
        if (id.StartsWith("ws-req", StringComparison.Ordinal)) return WebSocketKind;
        if (id.StartsWith("socketio-req", StringComparison.Ordinal)) return SocketIoKind;
        if (id.StartsWith("greq", StringComparison.Ordinal) || r["protoMethodName"] is not null) return GrpcKind;
        return r["url"] is not null || r["method"] is not null ? HttpKind : null;
    }

    // ---------- v4 ----------

    void ImportV4(List<JsonObject> resources, bool ours)
    {
        foreach (var skipped in resources.Select(r => Str(r["_type"]) ?? "?").Where(t => !V4Types.Contains(t)).GroupBy(t => t))
            result.Warn($"Skipped {skipped.Count()} Insomnia \"{skipped.Key}\" resource(s).");

        var ids = resources.Select(r => Str(r["_id"])).OfType<string>().ToHashSet();
        List<(JsonObject Workspace, List<JsonObject> Kids)> workspaces =
            [.. resources.Where(r => Str(r["_type"]) == "workspace").DistinctBy(w => Str(w["_id"])).Select(w => (w, childrenOf(w).ToList()))];
        // A partial export without its workspace: orphans go into one collection.
        var orphans = resources.Where(r => Str(r["_type"]) != "workspace" && !ids.Contains(Str(r["parentId"]) ?? "")).ToList();
        if (orphans.Count > 0) workspaces.Add((new JsonObject(), orphans));

        foreach (var (workspace, kids) in workspaces)
        {
            var name = NonEmpty(workspace["name"]) ?? "Insomnia";
            var envs = kids.Where(IsEnvironment).ToList();
            // An environment whose own base is missing from the file is still a sub-environment.
            var baseEnv = envs.FirstOrDefault(e => Str(e["parentId"])?.StartsWith("env_", StringComparison.Ordinal) != true);
            List<JsonObject> subs = [.. envs.Where(e => e != baseEnv), .. envs.SelectMany(childrenOf).Where(IsEnvironment)];
            ReadBase(baseEnv, isEnvironment: subs.Count == 0 && !ours);

            Folder? col = null;
            var items = kids.Where(k => kindOf(k) is not null).ToList();
            if (items.Count > 0)
            {
                Protos(name, kids);
                ImportItems(col = NewCollection(name, workspace), items, Headers([], workspace));
            }
            foreach (var spec in kids.Where(k => Str(k["_type"]) == "api_spec")) col = SpecBeside(col, spec["contents"]);
            // PostFree's own export hangs every environment off the first of its collections: they are not that one's alone.
            Environments(name, baseEnv, subs, col, locked: !ours || workspaces.Count == 1);
        }
        var lost = resources.Count(r => kindOf(r) is not null && !_seen.Contains(r));
        if (lost > 0) result.Warn($"{lost} request(s) or folder(s) were left out: the file links them in a loop or gives their folder's id twice.");

        static bool IsEnvironment(JsonObject r) => Str(r["_type"]) == "environment";
    }

    /// <summary>Writes a workspace's .proto files, in their folders, to <c>protos/&lt;workspace&gt;/</c>.</summary>
    void Protos(string workspace, List<JsonObject> kids)
    {
        string? root = null;
        HashSet<string> taken = new(StringComparer.OrdinalIgnoreCase);
        string Relative(string full) => Path.GetRelativePath(store.Root, full).Replace('\\', '/');
        void Add(IEnumerable<JsonObject> nodes, string dir, string? importPath, int depth)
        {
            foreach (var node in nodes)
            {
                var type = Str(node["_type"]);
                if (type is not ("proto_file" or "proto_directory") || depth > MaxFolderDepth || !_seen.Add(node)) continue;
                if (root is null) result.ProtoFolders.Add(root = store.CreateProtoFolder(workspace));
                // Names come from the file: made safe, so none leaves the folder.
                var name = WorkspaceStore.SafeName(NonEmpty(node["name"]) ?? "service.proto");
                if (type == "proto_file" && !name.EndsWith(".proto", StringComparison.OrdinalIgnoreCase)) name += ".proto";
                var relative = Path.Combine(dir, name);
                for (var n = 2; !taken.Add(relative); n++) relative = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(name)} {n}{Path.GetExtension(name)}");
                var full = Path.Combine(root, relative);
                if (type == "proto_directory") Add(childrenOf(node), relative, importPath ?? Relative(full), depth + 1);
                else
                {
                    store.SaveProto(full, Str(node["protoText"]) ?? "");
                    if (Str(node["_id"]) is { } id) _protos[id] = (Relative(full), importPath);
                }
            }
        }
        Add(kids, "", null, 0);
    }

    // ---------- v5 ----------

    void ImportV5(JsonObject root)
    {
        var name = NonEmpty(root["name"]) ?? "Insomnia";
        var baseEnv = root["environments"] as JsonObject
            ?? ((Str(root["type"]) ?? "").StartsWith("environment.", StringComparison.Ordinal) ? root : null);
        var subs = Arr(baseEnv?["subEnvironments"]).ToList();
        ReadBase(baseEnv, isEnvironment: subs.Count == 0);

        Folder? col = null;
        if (root["collection"] is JsonArray items) ImportItems(col = NewCollection(name, root), Arr(items), Headers([], root));
        if (root["spec"] is JsonObject spec) col = SpecBeside(col, spec["contents"]);
        Environments(name, baseEnv, subs, col, locked: true);
        if (root["testSuites"] is JsonArray { Count: > 0 } suites) result.Warn($"Skipped {suites.Count} Insomnia test suite(s).");
    }

    // ---------- tree ----------

    /// <summary>A collection with the workspace's own description, auth and scripts, and its base environment.</summary>
    Folder NewCollection(string name, JsonObject workspace)
    {
        var col = store.CreateCollection(ws, name);
        result.Collections.Add(col);
        col.Description = Description(workspace);
        col.Auth = ReadAuth(workspace["authentication"], name);
        Scripts(workspace, col);
        store.Save(col);
        BaseVariables(col);
        return col;
    }

    /// <param name="headers">Headers of the workspace and outer folders: Insomnia adds them to every request inside.</param>
    void ImportItems(Folder parent, IEnumerable<JsonObject> items, List<JsonObject> headers, int depth = 0)
    {
        if (depth > MaxFolderDepth) throw new InvalidDataException($"Folders are nested deeper than {MaxFolderDepth} levels.");
        foreach (var item in items.OrderBy(i => Num(i["metaSortKey"]) ?? Num(i["meta"]?["sortKey"]) ?? 0))
        {
            var name = NonEmpty(item["name"]) ?? "untitled";
            var kind = kindOf(item);
            if (kind is not null && !_seen.Add(item)) continue;
            switch (kind)
            {
                case FolderKind:
                    var folder = store.CreateFolder(parent, name);
                    folder.Description = Description(item);
                    folder.Auth = ReadAuth(item["authentication"], name);
                    FolderEnvironment(item, parent.Collection, name);
                    Scripts(item, folder);
                    store.Save(folder);
                    ImportItems(folder, childrenOf(item), Headers(headers, item), depth + 1);
                    break;
                case HttpKind:
                    var req = store.CreateRequest(parent, name);
                    ReadHttp(req, item, headers);
                    store.Save(req);
                    break;
                case WebSocketKind:
                    var socket = store.CreateRequest(parent, name, RequestKind.WebSocket);
                    ReadCommon(socket, item, headers);
                    socket.WebSocket!.Messages = [.. childrenOf(item).Where(p => Str(p["_type"]) == "websocket_payload").Append(item["body"] as JsonObject)
                        .Select(p => NonEmpty(p?["value"])).OfType<string>().Select(Vars)];
                    store.Save(socket);
                    break;
                case SocketIoKind:
                    var io = store.CreateRequest(parent, name, RequestKind.SocketIo);
                    ReadSocketIo(io, item, headers);
                    store.Save(io);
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
                case null when item["_type"] is null: // v5; unknown v4 types are counted in ImportV4
                    result.Warn($"Skipped \"{name}\": it is not a folder or a request.");
                    break;
            }
        }
    }

    static string? Description(JsonObject o) => NonEmpty(o["description"]) ?? NonEmpty(o["meta"]?["description"]);

    /// <summary><paramref name="item"/>'s headers after the enabled <paramref name="outer"/> ones it doesn't set itself.</summary>
    static List<JsonObject> Headers(List<JsonObject> outer, JsonObject item)
    {
        var own = Arr(item["headers"]).ToList();
        if (outer.Count == 0) return own;
        var set = own.Where(Enabled).Select(h => Str(h["name"]) ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. outer.Where(h => Enabled(h) && !set.Contains(Str(h["name"]) ?? "")), .. own];

        static bool Enabled(JsonObject h) => Bool(h["disabled"]) != true;
    }

    /// <summary>What HTTP, WebSocket and Socket.IO requests share.</summary>
    void ReadCommon(RequestItem req, JsonObject o, List<JsonObject> headers)
    {
        req.Description = Description(o);
        req.Headers = [.. Headers(headers, o).Select(Pair)];
        req.Auth = ReadAuth(o["authentication"], req.Name);
        req.Url = WithQuery(Vars(Str(o["url"]) ?? ""), Pairs(o["parameters"]), req);
        req.PathVariables = Http.PathVariables.Sync(req.Url, [.. Pairs(o["pathParameters"])]);
    }

    void ReadHttp(RequestItem req, JsonObject o, List<JsonObject> headers)
    {
        ReadCommon(req, o, headers);
        req.Method = (NonEmpty(o["method"]) ?? "GET").ToUpperInvariant();
        req.Body = ReadBody(o["body"] as JsonObject, req);
        Scripts(o, req);
        req.Examples = [.. Arr(o["examples"]).Concat(childrenOf(o).Where(e => Str(e["_type"]) == "example")).Select(e => new ResponseExample
        {
            Name = Str(e["name"]) ?? "",
            Status = (int?)Num(e["response"]?["statusCode"]) ?? 200,
            Headers = [.. Arr(e["response"]?["headers"]).Select(h => new KeyValue { Key = Str(h["name"]) ?? "", Value = Str(h["value"]) ?? "" })],
            Body = Str(e["response"]?["body"]),
        })];
    }

    void ReadSocketIo(RequestItem req, JsonObject o, List<JsonObject> headers)
    {
        ReadCommon(req, o, headers);
        var io = req.SocketIo!;
        if ((NonEmpty(o["settingPath"]) ?? NonEmpty(o["settings"]?["path"])) is { } path) io.Path = path;
        io.Listeners = [.. Arr(o["eventListeners"]).Where(l => NonEmpty(l["eventName"]) is not null)
            .Select(l => new SocketIoListener { Event = Str(l["eventName"])!, Enabled = Bool(l["isOpen"]) ?? false })];
        if ((o["body"] as JsonObject ?? childrenOf(o).FirstOrDefault(p => Str(p["_type"]) == "socketio_payload")) is not { } body) return;
        io.Emit = new()
        {
            Event = NonEmpty(body["eventName"]) ?? "message",
            Ack = Bool(body["ack"]) ?? false,
            Args = [.. Arr(body["args"]).Select(a => new SocketIoArg { Value = Vars(Str(a["value"]) ?? ""), Json = (Str(a["mode"]) ?? "json").Contains("json", StringComparison.Ordinal) })],
        };
    }

    static (string Service, string Method)? GrpcMethod(JsonObject o) =>
        (Str(o["protoMethodName"]) ?? "").Trim('/').Split('/') is [{ Length: > 0 } service, { Length: > 0 } method] ? (service, method) : null;

    void ReadGrpc(RequestItem req, JsonObject o, (string Service, string Method) method)
    {
        req.Description = Description(o);
        var url = Vars(Str(o["url"]) ?? "");
        var tls = url.StartsWith("grpcs://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        var host = url.Contains("://", StringComparison.Ordinal) ? url[(url.IndexOf("://", StringComparison.Ordinal) + 3)..] : url;
        req.Url = (tls ? "https://" : "http://") + host;
        req.Headers = [.. Pairs(o["metadata"])];
        var g = req.Grpc!;
        (g.Service, g.Method, g.UseReflection, g.Plaintext) = (method.Service, method.Method, true, !tls);
        if (NonEmpty(o["protoFileId"]) is { } protoId)
        {
            if (!_protos.TryGetValue(protoId, out var proto)) _protoFiles++;
            else (g.UseReflection, g.ProtoFiles, g.ImportPaths) = (false, [proto.File], proto.ImportPath is { } from ? [from] : null);
        }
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
    /// Insomnia's script API follows Postman's, so <c>insomnia.</c> becomes <c>pf.</c>; <c>insomnia.baseEnvironment</c> becomes what
    /// the base environment is imported as: <c>pf.collectionVariables</c>, or <c>pf.environment</c> when it is the only one.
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
        return InsomniaCall().Replace(BaseEnvironmentCall().Replace(code, _baseIsEnvironment ? "pf.environment." : "pf.collectionVariables."), "pf.");
    }

    [GeneratedRegex(@"(?<![\w.$])insomnia\.")] private static partial Regex InsomniaCall();
    [GeneratedRegex(@"(?<![\w.$])insomnia\.baseEnvironment\.")] private static partial Regex BaseEnvironmentCall();
    [GeneratedRegex(@"(?<![\w.$])insomnia\.(parentFolders|cookies|vault)\b")] private static partial Regex InsomniaOnly();

    // ---------- environments ----------

    void ReadBase(JsonObject? env, bool isEnvironment)
    {
        _base = env is null ? [] : Variables(env, "data");
        _baseIsEnvironment = isEnvironment && _base.Count > 0;
        _values.Clear();
        foreach (var v in _base.Where(v => v.Enabled)) _values[v.Key] = v.Value;
    }

    /// <summary>The base environment as variables of <paramref name="col"/>, unless it becomes an environment.</summary>
    void BaseVariables(Folder col)
    {
        if (_baseIsEnvironment || _base.Count == 0) return;
        foreach (var v in _base) CollectionVariable(col, v);
        store.Save(col);
    }

    /// <summary>Replaces a variable of the same name (an API spec's). A secret's value goes to local state: the file is committed.</summary>
    void CollectionVariable(Folder col, EnvVariable v)
    {
        col.Variables.RemoveAll(k => k.Key == v.Key && k.Enabled == v.Enabled);
        col.Variables.Add(new KeyValue { Key = v.Key, Value = v.Secret ? "" : v.Value, Enabled = v.Enabled });
        if (v.Secret) result.Secret(col.Id, v.Key, v.Value);
    }

    /// <summary>
    /// The sub-environments, locked to <paramref name="col"/>, and the base one where it has no collection variables to go to. Without
    /// a collection (a global environment file) each sub-environment gets the base values it doesn't set, as Insomnia resolves them.
    /// </summary>
    void Environments(string workspace, JsonObject? baseEnv, List<JsonObject> subs, Folder? col, bool locked)
    {
        var owner = locked ? col : null;
        if (col is null || _baseIsEnvironment)
        {
            var name = NonEmpty(baseEnv?["name"]) ?? BaseName;
            if (_base.Count > 0) Environment(col is null && name.Equals(BaseName, StringComparison.OrdinalIgnoreCase) ? workspace : name, _base, owner);
        }
        foreach (var sub in subs)
        {
            var vars = Variables(sub, "data");
            if (col is null) vars.AddRange(_base.Where(b => !vars.Any(v => v.Key == b.Key)).ToList());
            Environment(NonEmpty(sub["name"]) ?? "Environment", vars, owner);
        }
    }

    void Environment(string name, List<EnvVariable> vars, Folder? owner)
    {
        var env = store.CreateEnvironment(ws, name);
        result.Environments.Add(env);
        env.CollectionId = owner?.Id;
        foreach (var v in vars)
        {
            env.Variables.Add(new EnvVariable { Key = v.Key, Value = v.Secret ? "" : v.Value, Enabled = v.Enabled, Secret = v.Secret });
            if (v.Secret) result.Secret(env.Id, v.Key, v.Value);
        }
        store.Save(env);
    }

    /// <summary>
    /// The variables of an environment or a folder: its table rows (<c>kvPairData</c>) when it is edited as a table, else its JSON in
    /// <paramref name="dataKey"/> (nested objects flatten to dotted keys). Vault secrets are encrypted or masked: name only.
    /// </summary>
    List<EnvVariable> Variables(JsonObject env, string dataKey)
    {
        List<EnvVariable> vars = [];
        var data = env[dataKey] as JsonObject;
        var vault = data?[VaultData] as JsonObject;
        if (Str(env["environmentType"]) == "kv" && env["kvPairData"] is JsonArray { Count: > 0 } kv)
        {
            foreach (var p in Arr(kv))
            {
                if (NonEmpty(p["name"]) is not { } key) continue;
                var from = vars.Count;
                var isSecret = Str(p["type"]) == "secret";
                if (isSecret && vault is not null) VaultVariable(key, vars);
                else if (Str(p["type"]) == "json" && JsonObjectOf(Str(p["value"])) is { } nested) Flatten(nested, key + ".", vars);
                else vars.Add(new EnvVariable { Key = key, Value = Vars(Str(p["value"]) ?? "") });
                foreach (var v in vars.Skip(from))
                {
                    v.Enabled = Bool(p["enabled"]) ?? true;
                    v.Secret = isSecret || Bool(p["isConfidential"]) == true;
                }
            }
            return vars;
        }
        var confidential = (env["confidentialKeys"] as JsonArray)?.Select(Str).ToHashSet() ?? [];
        foreach (var (key, value) in data ?? [])
        {
            if (key == VaultData)
            {
                foreach (var (name, _) in vault ?? []) VaultVariable(name, vars);
                continue;
            }
            var from = vars.Count;
            Flatten(new JsonObject { [key] = value?.DeepClone() }, "", vars);
            if (confidential.Contains(key)) foreach (var v in vars.Skip(from)) v.Secret = true;
        }
        return vars;
    }

    void VaultVariable(string name, List<EnvVariable> into)
    {
        _vault = true;
        into.Add(new EnvVariable { Key = "vault." + name, Secret = true });
    }

    static JsonObject? JsonObjectOf(string? text)
    {
        try { return JsonNode.Parse(text ?? "") as JsonObject; }
        catch (JsonException) { return null; }
    }

    void Flatten(JsonObject data, string prefix, List<EnvVariable> into)
    {
        foreach (var (key, value) in data)
        {
            if (value is JsonObject nested) Flatten(nested, prefix + key + ".", into);
            else into.Add(new EnvVariable { Key = prefix + key, Value = Vars(Str(value) ?? "") });
        }
    }

    /// <summary>A folder's own environment: the model has collection-level variables only, so it is merged into those.</summary>
    void FolderEnvironment(JsonObject folder, Folder col, string name)
    {
        var vars = Variables(folder, "environment").Where(v => v.Enabled).ToList();
        if (vars.Count == 0) return;
        List<string> clashes = [];
        foreach (var v in vars)
            if (_values.TryAdd(v.Key, v.Value)) CollectionVariable(col, v);
            else if (_values[v.Key] != v.Value) clashes.Add(v.Key);
        store.Save(col);
        result.Warn($"Folder \"{name}\" has its own environment; its variables were merged into the collection variables."
            + (clashes.Count > 0 ? $" Not {string.Join(", ", clashes)}: the collection already has another value." : ""));
    }

    /// <summary>Imports an embedded API spec next to the workspace's own collection, or as it (with the base environment) when there is none.</summary>
    Folder? SpecBeside(Folder? col, JsonNode? contents)
    {
        var made = Spec(contents);
        if (col is null && made is not null) BaseVariables(made);
        return col ?? made;
    }

    /// <summary>The collection made from an embedded API spec; null when there is none to read.</summary>
    Folder? Spec(JsonNode? contents)
    {
        JsonNode? node = contents;
        if (contents is JsonValue)
        {
            if (NonEmpty(contents) is not { } text) return null;
            try { node = ImportDetector.Parse(text); }
            catch (InvalidDataException ex)
            {
                result.Warn($"The embedded API spec could not be read: {ex.Message}");
                return null;
            }
        }
        return node is JsonObject o && ImportDetector.Detect(o) is ImportFormat.OpenApi or ImportFormat.Swagger
            ? OpenApiConverter.Import(store, ws, o, result) : null;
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

    /// <summary>
    /// <c>{{ _.name }}</c> and <c>{{ _['name'] }}</c> → <c>{{name}}</c>; faker/now/uuid tags become dynamic variables; other tags and
    /// filters are kept and reported.
    /// </summary>
    string Vars(string text)
    {
        text = InsomniaTemplateTags.Map(text);
        if (text.Contains("{%", StringComparison.Ordinal)) _templateTags = true;
        if (!text.Contains("{{", StringComparison.Ordinal)) return text;
        _filters |= FilterPattern().IsMatch(text);
        return VarPattern().Replace(text, m =>
        {
            var name = m.Groups[1].Value;
            if (name.Contains('[', StringComparison.Ordinal)) name = IndexPattern().Replace(name, ".$1");
            return "{{" + (name.StartsWith("_.", StringComparison.Ordinal) ? name[2..] : name) + "}}";
        });
    }

    [GeneratedRegex(@"\{\{\s*([^{}\s|]+)\s*\}\}")]
    private static partial Regex VarPattern();
    [GeneratedRegex(@"\{\{\s*[^{}\s$|][^{}|]*\|[^{}]*\}\}")] private static partial Regex FilterPattern();
    [GeneratedRegex(@"\[['""]([^'""\]]+)['""]\]")] private static partial Regex IndexPattern();
}
