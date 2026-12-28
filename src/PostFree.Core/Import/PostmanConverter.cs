using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using static PostFree.Core.Import.ImportUtil;

namespace PostFree.Core.Import;

/// <summary>Postman Collection v2.1 / environment JSON ↔ PostFree model. Tolerant of the loose shapes Postman emits.</summary>
public static partial class PostmanConverter
{
    // Postman scripts call pm.*, ours pf.*: renamed on import and back on export.
    // NOTE: a token match, so "pm." inside a string or comment is renamed too; parsing the script is the upgrade.
    [GeneratedRegex(@"(?<![\w.$])pm\.")] private static partial Regex PmCall();
    [GeneratedRegex(@"(?<![\w.$])pf\.")] private static partial Regex PfCall();

    const string Schema = "https://schema.getpostman.com/json/collection/v2.1.0/collection.json";

    // Postman auth type ↔ ours, with (postman key, our key) pairs.
    static readonly (string Postman, AuthType Type, (string P, string O)[] Keys)[] Auths =
    [
        ("basic", AuthType.Basic, [("username", AuthKeys.Username), ("password", AuthKeys.Password)]),
        ("bearer", AuthType.Bearer, [("token", AuthKeys.Token)]),
        ("apikey", AuthType.ApiKey, [("key", AuthKeys.Key), ("value", AuthKeys.Value), ("in", AuthKeys.In)]),
        ("digest", AuthType.Digest, [("username", AuthKeys.Username), ("password", AuthKeys.Password)]),
        ("ntlm", AuthType.Ntlm, [("username", AuthKeys.Username), ("password", AuthKeys.Password), ("domain", AuthKeys.Domain)]),
        ("oauth2", AuthType.OAuth2,
        [
            ("grant_type", AuthKeys.GrantType), ("authUrl", AuthKeys.AuthUrl), ("accessTokenUrl", AuthKeys.TokenUrl),
            ("clientId", AuthKeys.ClientId), ("clientSecret", AuthKeys.ClientSecret), ("scope", AuthKeys.Scope),
            ("redirect_uri", AuthKeys.RedirectUri), ("accessToken", AuthKeys.AccessToken),
        ]),
        ("noauth", AuthType.None, []),
    ];

    static readonly (string Language, string ContentType)[] RawLanguages =
        [("xml", "application/xml"), ("html", "text/html"), ("javascript", "application/javascript")];

    // ---------- import ----------

    /// <summary>Imports a v2.1 collection as a new collection in <paramref name="ws"/>, writing every item to disk.</summary>
    public static Folder ImportCollection(WorkspaceStore store, Workspace ws, string json) =>
        ImportCollection(store, ws, JsonNode.Parse(json)?.AsObject() ?? throw new InvalidDataException("Empty Postman collection."));

    internal static Folder ImportCollection(WorkspaceStore store, Workspace ws, JsonObject root)
    {
        var info = root["info"] as JsonObject;
        var col = store.CreateCollection(ws, Str(info?["name"]) ?? "Imported");
        col.Description = Description(info?["description"]);
        col.Variables = [.. Arr(root["variable"]).Select(v =>
        {
            var variable = KeyValueOf(v);
            if (variable.Key.Length == 0) variable.Key = Str(v["id"]) ?? ""; // older files name a variable by its id
            return variable;
        })];
        ApplyCommon(col, root);
        store.Save(col);
        ImportItems(store, col, root);
        return col;
    }

    /// <summary>Imports an environment. Secret values are left out of the saved file and returned for local state.</summary>
    public static (EnvironmentModel Environment, Dictionary<string, string> Secrets) ImportEnvironment(WorkspaceStore store, Workspace ws, string json) =>
        ImportEnvironment(store, ws, JsonNode.Parse(json)?.AsObject() ?? throw new InvalidDataException("Empty Postman environment."));

    internal static (EnvironmentModel Environment, Dictionary<string, string> Secrets) ImportEnvironment(WorkspaceStore store, Workspace ws, JsonObject root)
    {
        var env = store.CreateEnvironment(ws, Str(root["name"]) ?? "Imported");
        Dictionary<string, string> secrets = [];
        foreach (var v in Arr(root["values"]))
        {
            var secret = Str(v["type"]) == "secret";
            var key = Str(v["key"]) ?? "";
            var value = Str(v["value"]) ?? "";
            if (secret) secrets[key] = value;
            env.Variables.Add(new EnvVariable { Key = key, Value = secret ? "" : value, Secret = secret, Enabled = Bool(v["enabled"]) ?? true });
        }
        store.Save(env);
        return (env, secrets);
    }

    static void ImportItems(WorkspaceStore store, Folder parent, JsonObject container)
    {
        foreach (var item in Arr(container["item"]))
        {
            var name = Str(item["name"]) ?? "untitled";
            if (item["item"] is JsonArray)
            {
                var folder = store.CreateFolder(parent, name);
                folder.Description = Description(item["description"]);
                ApplyCommon(folder, item);
                store.Save(folder);
                ImportItems(store, folder, item);
                continue;
            }
            var req = store.CreateRequest(parent, name);
            ReadRequest(req, item);
            store.Save(req);
        }
    }

    static void ReadRequest(RequestItem req, JsonObject item)
    {
        // "request" may be a bare URL string.
        var r = item["request"] as JsonObject ?? new JsonObject { ["url"] = Str(item["request"]) };
        req.Description = Description(r["description"]) ?? Description(item["description"]);
        req.Method = (Str(r["method"]) ?? "GET").ToUpperInvariant();
        req.Url = Url(r["url"]);
        // Postman keeps disabled params in url.query only (url.raw has the enabled ones).
        var disabled = Arr((r["url"] as JsonObject)?["query"]).Select(KeyValueOf).Select((q, i) => { q.Index = i; return q; })
            .Where(q => !q.Enabled).ToList();
        req.DisabledParams = disabled.Count > 0 ? disabled : null;
        req.PathVariables = Http.PathVariables.Sync(req.Url, [.. Arr((r["url"] as JsonObject)?["variable"]).Select(KeyValueOf)]);
        req.Headers = [.. Arr(r["header"]).Select(KeyValueOf)];
        req.Auth = ReadAuth(r["auth"]);
        req.Scripts = ReadScripts(item["event"]);
        req.Body = ReadBody(r["body"] as JsonObject);
        if (req.Body.Mode == BodyMode.GraphQL) req.Kind = RequestKind.GraphQL;
        req.Examples = [.. Arr(item["response"]).Select(e => new ResponseExample
        {
            Name = Str(e["name"]) ?? "",
            Status = (int?)Num(e["code"]) ?? 200,
            Headers = [.. Arr(e["header"]).Select(KeyValueOf)],
            Body = Str(e["body"]),
        })];
    }

    static void ApplyCommon(TreeItem item, JsonObject node)
    {
        item.Auth = ReadAuth(node["auth"]);
        item.Scripts = ReadScripts(node["event"]);
    }

    static RequestBody ReadBody(JsonObject? b)
    {
        var body = new RequestBody();
        if (b is null) return body;
        switch (Str(b["mode"]))
        {
            case "raw":
                var lang = Str(b["options"]?["raw"]?["language"]);
                body.Mode = lang == "json" ? BodyMode.Json : BodyMode.Raw;
                body.Raw = Str(b["raw"]);
                body.ContentType = RawLanguages.FirstOrDefault(l => l.Language == lang).ContentType;
                break;
            case "urlencoded":
                body.Mode = BodyMode.FormUrlEncoded;
                body.Form = [.. Arr(b["urlencoded"]).Select(KeyValueOf)];
                break;
            case "formdata":
                body.Mode = BodyMode.FormData;
                // A file field with several files (src array) becomes one row per file under the same key.
                body.Form = [.. Arr(b["formdata"]).SelectMany(f =>
                {
                    var kv = KeyValueOf(f);
                    kv.ContentType = Str(f["contentType"]) is { Length: > 0 } ct ? ct : null;
                    if (Str(f["type"]) != "file") return [kv];
                    kv.IsFile = true;
                    var files = f["src"] is JsonArray src ? [.. src.Select(s => Str(s) ?? "")] : new List<string> { Str(f["src"]) ?? "" };
                    return files.Count == 0 ? [kv] : files.Select(path => new KeyValue
                    {
                        Key = kv.Key, Value = path, IsFile = true, Enabled = kv.Enabled, Description = kv.Description, ContentType = kv.ContentType,
                    });
                })];
                break;
            case "file":
                body.Mode = BodyMode.Binary;
                body.FilePath = Str(b["file"]?["src"]);
                break;
            case "graphql":
                body.Mode = BodyMode.GraphQL;
                body.Raw = Str(b["graphql"]?["query"]);
                var vars = b["graphql"]?["variables"];
                body.GraphQLVariables = vars is JsonValue ? Str(vars) : vars?.ToJsonString();
                break;
        }
        return body;
    }

    static AuthConfig ReadAuth(JsonNode? node)
    {
        var type = Str(node?["type"]);
        var map = Auths.FirstOrDefault(a => a.Postman == type);
        if (type is null || map.Postman is null) return new AuthConfig(); // absent/inherit/unsupported → Inherit
        var auth = new AuthConfig { Type = map.Type };
        // v2.1: [{key, value}] array; v2.0: plain object.
        var values = node![type] switch
        {
            JsonArray arr => arr.OfType<JsonObject>().Select(o => (Key: Str(o["key"]), Value: Str(o["value"]))),
            JsonObject obj => obj.Select(p => (Key: (string?)p.Key, Value: Str(p.Value))),
            _ => [],
        };
        foreach (var (key, value) in values)
            if (map.Keys.FirstOrDefault(k => k.P == key).O is { } ours && value is not null)
                auth.Values[ours] = ours == AuthKeys.GrantType && value == "password_credentials" ? "password" : value;
        return auth;
    }

    /// <summary>The auth types under <paramref name="node"/> (a collection, folder or request item) that <see cref="ReadAuth"/> can't read.</summary>
    internal static IEnumerable<string> UnsupportedAuth(JsonObject node)
    {
        foreach (var auth in new[] { node["auth"], (node["request"] as JsonObject)?["auth"] })
            if (auth is JsonObject o && Str(o["type"]) is { } type && type != "inherit" && !Auths.Any(a => a.Postman == type)) yield return type;
        foreach (var child in Arr(node["item"]))
            foreach (var type in UnsupportedAuth(child)) yield return type;
    }

    static ScriptSet ReadScripts(JsonNode? events)
    {
        var scripts = new ScriptSet();
        foreach (var e in Arr(events))
        {
            var exec = e["script"]?["exec"];
            var code = exec is JsonArray lines ? string.Join("\n", lines.Select(Str)) : Str(exec);
            if (string.IsNullOrEmpty(code)) continue;
            code = PmCall().Replace(code, "pf.");
            switch (Str(e["listen"]))
            {
                case "prerequest": scripts.PreRequest = code; break;
                case "test": scripts.Test = code; break;
            }
        }
        return scripts;
    }

    static string Url(JsonNode? url) => url switch
    {
        JsonObject o when Str(o["raw"]) is { } raw => raw,
        JsonObject o => BuildUrl(o),
        _ => Str(url) ?? "",
    };

    static string BuildUrl(JsonObject o)
    {
        static string Join(JsonNode? n, string sep) => n is JsonArray a ? string.Join(sep, a.Select(Str)) : Str(n) ?? "";
        var url = Join(o["host"], ".");
        if (Str(o["protocol"]) is { } p) url = $"{p}://{url}";
        if (Str(o["port"]) is { } port) url += ":" + port;
        if (o["path"] is not null) url += "/" + Join(o["path"], "/");
        var query = Arr(o["query"]).Where(q => Bool(q["disabled"]) != true).Select(q => $"{Str(q["key"])}={Str(q["value"])}").ToList();
        return query.Count > 0 ? url + "?" + string.Join("&", query) : url;
    }

    static KeyValue KeyValueOf(JsonObject o) => new()
    {
        Key = Str(o["key"]) ?? "",
        Value = Str(o["value"]) ?? "",
        Enabled = !(Bool(o["disabled"]) ?? false),
        Description = Description(o["description"]),
    };

    static string? Description(JsonNode? d) => d is JsonObject o ? Str(o["content"]) : Str(d);

    // ---------- export ----------

    /// <summary>Exports a collection (or any folder, as a collection) to v2.1 JSON.</summary>
    public static string ExportCollection(Folder collection) => CollectionNode(collection).ToJsonString(Indented);

    /// <summary>Several collections as one v2.1 collection: each becomes a top-level folder, their variables are merged (the first of a name wins).</summary>
    internal static string ExportCollections(string name, IEnumerable<Folder> collections)
    {
        List<Folder> all = [.. collections];
        var root = new JsonObject
        {
            ["info"] = new JsonObject { ["_postman_id"] = Guid.NewGuid().ToString(), ["name"] = name, ["schema"] = Schema },
            ["item"] = new JsonArray([.. all.Select(c => (JsonNode)FolderNode(c))]),
        };
        List<KeyValue> vars = [.. all.SelectMany(c => c.Variables).DistinctBy(v => v.Key)];
        if (vars.Count > 0) root["variable"] = KeyValues(vars);
        return root.ToJsonString(Indented);
    }

    /// <summary>A Postman environment file; <paramref name="value"/> gives each variable's value (secrets are the caller's call).</summary>
    internal static string ExportEnvironment(EnvironmentModel env, Func<EnvVariable, string> value) => new JsonObject
    {
        ["id"] = env.Id.ToString(),
        ["name"] = env.Name,
        ["values"] = new JsonArray([.. env.Variables.Select(v => (JsonNode)new JsonObject
        {
            ["key"] = v.Key, ["value"] = value(v), ["type"] = v.Secret ? "secret" : "default", ["enabled"] = v.Enabled,
        })]),
        ["_postman_variable_scope"] = "environment",
    }.ToJsonString(Indented);

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    static JsonObject CollectionNode(Folder collection)
    {
        var root = new JsonObject
        {
            ["info"] = new JsonObject
            {
                ["_postman_id"] = collection.Id.ToString(),
                ["name"] = collection.Name,
                ["description"] = collection.Description,
                ["schema"] = Schema,
            },
            ["item"] = Items(collection),
        };
        AddCommon(root, collection);
        if (collection.Variables.Count > 0) root["variable"] = KeyValues(collection.Variables);
        return root;
    }

    // MQTT requests aren't in the collection format: left out rather than written as broken HTTP requests.
    static JsonArray Items(Folder folder) => [.. folder.Folders.Select(FolderNode), .. folder.Requests.Where(r => r.Kind != RequestKind.Mqtt).Select(RequestNode)];

    static JsonObject FolderNode(Folder f) => AddCommon(new JsonObject
    {
        ["name"] = f.Name,
        ["description"] = f.Description,
        ["item"] = Items(f),
    }, f);

    static JsonObject RequestNode(RequestItem r)
    {
        var request = new JsonObject
        {
            ["method"] = r.Method,
            ["header"] = KeyValues(r.Headers),
            ["url"] = r.DisabledParams is { Count: > 0 } || r.PathVariables is { Count: > 0 } ? UrlNode(r.Url, r.DisabledParams ?? [], r.PathVariables) : r.Url,
            ["description"] = r.Description,
        };
        if (WriteAuth(r.Auth) is { } auth) request["auth"] = auth;
        if (WriteBody(r.Body) is { } body) request["body"] = body;
        var item = new JsonObject { ["name"] = r.Name, ["request"] = request };
        if (WriteEvents(r.Scripts) is { } events) item["event"] = events;
        item["response"] = new JsonArray([.. r.Examples.Select(e => (JsonNode)new JsonObject
        {
            ["name"] = e.Name,
            ["code"] = e.Status,
            ["header"] = KeyValues(e.Headers),
            ["body"] = e.Body,
        })]);
        return item;
    }

    static JsonObject AddCommon(JsonObject node, TreeItem item)
    {
        if (WriteAuth(item.Auth) is { } auth) node["auth"] = auth;
        if (WriteEvents(item.Scripts) is { } events) node["event"] = events;
        return node;
    }

    static JsonObject? WriteAuth(AuthConfig auth)
    {
        var map = Auths.FirstOrDefault(a => a.Type == auth.Type);
        if (map.Postman is null) return null; // Inherit
        var node = new JsonObject { ["type"] = map.Postman };
        if (map.Keys.Length > 0)
            node[map.Postman] = new JsonArray([.. map.Keys
                .Where(k => auth.Values.ContainsKey(k.O))
                .Select(k => (JsonNode)new JsonObject
                {
                    ["key"] = k.P,
                    ["value"] = k.O == AuthKeys.GrantType && auth.Values[k.O] == "password" ? "password_credentials" : auth.Values[k.O],
                    ["type"] = "string",
                })]);
        return node;
    }

    static JsonArray? WriteEvents(ScriptSet s)
    {
        JsonArray events = [];
        foreach (var (listen, code) in new[] { ("prerequest", Joined(s, ScriptStage.PreRequest)), ("test", Joined(s, ScriptStage.PostResponse)) })
            if (!string.IsNullOrEmpty(code) && PfCall().Replace(code, "pm.") is var postman)
                events.Add(new JsonObject
                {
                    ["listen"] = listen,
                    ["script"] = new JsonObject { ["type"] = "text/javascript", ["exec"] = new JsonArray([.. postman.Split('\n').Select(l => (JsonNode)l)]) },
                });
        return events.Count > 0 ? events : null;
    }

    /// <summary>Postman has one script per event: a plain script as is, several steps as the enabled ones under "// step: Name" headers.</summary>
    static string? Joined(ScriptSet s, ScriptStage stage)
    {
        var steps = s.Steps(stage);
        if (steps is [{ Enabled: true } only] && string.IsNullOrEmpty(only.Name)) return only.Code;
        var parts = steps.Select((step, i) => (step, i)).Where(p => p.step.Enabled).Select(p => $"// step: {p.step.Label(p.i)}\n{p.step.Code}").ToList();
        return parts.Count > 0 ? string.Join("\n", parts) : null;
    }

    static JsonObject? WriteBody(RequestBody b) => b.Mode switch
    {
        BodyMode.Json => new JsonObject
        {
            ["mode"] = "raw", ["raw"] = b.Raw,
            ["options"] = new JsonObject { ["raw"] = new JsonObject { ["language"] = "json" } },
        },
        BodyMode.Raw => new JsonObject
        {
            ["mode"] = "raw", ["raw"] = b.Raw,
            ["options"] = new JsonObject { ["raw"] = new JsonObject
            {
                ["language"] = RawLanguages.FirstOrDefault(l => l.ContentType == b.ContentType).Language ?? "text",
            } },
        },
        BodyMode.FormUrlEncoded => new JsonObject { ["mode"] = "urlencoded", ["urlencoded"] = KeyValues(b.Form) },
        BodyMode.FormData => new JsonObject
        {
            ["mode"] = "formdata",
            ["formdata"] = new JsonArray([.. b.Form.Select(f =>
            {
                var o = KeyValue(f);
                o["type"] = f.IsFile ? "file" : "text";
                if (f.ContentType is not null) o["contentType"] = f.ContentType;
                if (f.IsFile) { o.Remove("value"); o["src"] = f.Value; }
                return (JsonNode)o;
            })]),
        },
        BodyMode.Binary => new JsonObject { ["mode"] = "file", ["file"] = new JsonObject { ["src"] = b.FilePath } },
        BodyMode.GraphQL => new JsonObject
        {
            ["mode"] = "graphql",
            ["graphql"] = new JsonObject { ["query"] = b.Raw, ["variables"] = b.GraphQLVariables },
        },
        _ => null,
    };

    /// <summary>{raw, query}: Postman shows url.query as the params, so it lists the URL's (enabled) params plus the disabled ones.</summary>
    static JsonObject UrlNode(string url, List<KeyValue> disabled, List<KeyValue>? pathVariables)
    {
        if (disabled.Count == 0) return new JsonObject { ["raw"] = url, ["variable"] = KeyValues(pathVariables!) };
        var q = url.IndexOf('?');
        var query = q < 0 ? "" : url[(q + 1)..].Split('#')[0];
        var enabled = query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
            .Select(p => new KeyValue { Key = p[0], Value = p.Length > 1 ? p[1] : "" });
        var node = new JsonObject { ["raw"] = url, ["query"] = KeyValues(Model.KeyValue.Interleave(enabled, disabled.Select(d => (d.Index, d)))) };
        if (pathVariables is { Count: > 0 }) node["variable"] = KeyValues(pathVariables);
        return node;
    }

    static JsonArray KeyValues(IEnumerable<KeyValue> items) => [.. items.Select(kv => (JsonNode)KeyValue(kv))];

    static JsonObject KeyValue(KeyValue kv)
    {
        var o = new JsonObject { ["key"] = kv.Key, ["value"] = kv.Value };
        if (!kv.Enabled) o["disabled"] = true;
        if (kv.Description is not null) o["description"] = kv.Description;
        return o;
    }
}
