using System.Globalization;
using System.Text.Json.Nodes;
using PostFree.Core.Model;

namespace PostFree.Core.Export;

public static partial class Exporter
{
    // NOTE: Insomnia v4 has no collection-level auth or variables and runs insomnia.* scripts: each collection becomes a workspace whose
    // base environment holds the collection variables, the collection's auth moves to its top-level items that inherit, and scripts are
    // left out. {{name}} is kept (Insomnia reads it as {{ _.name }}); dynamic {{$…}} variables have no Insomnia equivalent.
    static string ToInsomnia(List<Folder> roots, string title, Job job)
    {
        JsonArray resources = [];
        // Environments need a workspace to hang off; with no requests selected an empty one carries them.
        var workspaces = roots.Count > 0 ? roots : [new Folder { Name = title }];
        for (var i = 0; i < workspaces.Count; i++)
        {
            var col = workspaces[i];
            var wrk = "wrk_" + N(col.Id);
            var baseEnv = "env_" + N(col.Id);
            resources.Add(new JsonObject
            {
                ["_id"] = wrk, ["_type"] = "workspace", ["parentId"] = null, ["name"] = col.Name,
                ["description"] = col.Description ?? "", ["scope"] = "collection",
            });
            resources.Add(new JsonObject
            {
                ["_id"] = baseEnv, ["_type"] = "environment", ["parentId"] = wrk, ["name"] = "Base Environment",
                ["data"] = Map(col.Variables.Where(v => v.Enabled).Select(v => (v.Key, v.Value))),
            });
            if (i == 0)
                foreach (var env in job.Options.Environments) resources.Add(InsomniaEnvironment(env, baseEnv, job));
            InsomniaItems(col, wrk, resources);
        }
        return new JsonObject
        {
            ["_type"] = "export",
            ["__export_format"] = 4,
            ["__export_date"] = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            ["__export_source"] = "postfree",
            ["resources"] = resources,
        }.ToJsonString(Pretty);
    }

    static string N(Guid id) => id.ToString("N");

    static JsonObject InsomniaEnvironment(EnvironmentModel env, string parentId, Job job) => new()
    {
        ["_id"] = "env_" + N(env.Id),
        ["_type"] = "environment",
        ["parentId"] = parentId,
        ["name"] = env.Name,
        ["data"] = Map(env.Variables.Where(v => v.Enabled).Select(v => (v.Key, job.EnvValue(env, v)))),
        ["environmentType"] = "kv",
        ["kvPairData"] = new JsonArray([.. env.Variables.Select((v, i) => (JsonNode)new JsonObject
        {
            ["id"] = $"envPair_{N(env.Id)}_{i}", ["name"] = v.Key, ["value"] = job.EnvValue(env, v),
            ["type"] = v.Secret ? "secret" : "str", ["enabled"] = v.Enabled,
        })]),
    };

    static void InsomniaItems(Folder f, string parentId, JsonArray into)
    {
        var sort = 0;
        foreach (var sub in f.Folders)
        {
            var id = "fld_" + N(sub.Id);
            into.Add(new JsonObject
            {
                ["_id"] = id, ["_type"] = "request_group", ["parentId"] = parentId, ["name"] = sub.Name,
                ["description"] = sub.Description ?? "", ["metaSortKey"] = sort++, ["environment"] = new JsonObject(),
                ["authentication"] = InsomniaAuth(TopLevelAuth(sub)),
            });
            InsomniaItems(sub, id, into);
        }
        foreach (var r in f.Requests.Where(r => r.Kind != RequestKind.Mqtt)) InsomniaRequest(r, parentId, sort++, into); // no MQTT in Insomnia
    }

    /// <summary>The item's auth; for a top-level item that inherits, the collection's (Insomnia workspaces have none).</summary>
    static AuthConfig TopLevelAuth(TreeItem item) =>
        item.Auth.Type == AuthType.Inherit && item.Parent is { Parent: null } root ? root.Auth : item.Auth;

    static void InsomniaRequest(RequestItem r, string parentId, int sort, JsonArray into)
    {
        var (prefix, type) = r.Kind switch
        {
            RequestKind.WebSocket => ("ws-req_", "websocket_request"),
            RequestKind.Grpc => ("greq_", "grpc_request"),
            _ => ("req_", "request"),
        };
        var id = prefix + N(r.Id);
        var o = new JsonObject
        {
            ["_id"] = id, ["_type"] = type, ["parentId"] = parentId, ["name"] = r.Name,
            ["description"] = r.Description ?? "", ["metaSortKey"] = sort,
        };
        into.Add(o);
        if (r.Kind == RequestKind.Grpc && r.Grpc is { } g)
        {
            var host = r.Url.Contains("://", StringComparison.Ordinal) ? r.Url[(r.Url.IndexOf("://", StringComparison.Ordinal) + 3)..] : r.Url;
            o["url"] = (g.Plaintext ? "grpc://" : "grpcs://") + host;
            o["protoMethodName"] = $"/{g.Service}/{g.Method}";
            o["body"] = new JsonObject { ["text"] = g.Message };
            o["metadata"] = InsomniaPairs(r.Headers);
            return;
        }
        o["url"] = r.Url;
        o["headers"] = InsomniaPairs(r.Headers);
        // The URL keeps the enabled query; parameters carry the disabled ones.
        o["parameters"] = InsomniaPairs(r.DisabledParams ?? []);
        o["authentication"] = InsomniaAuth(TopLevelAuth(r));
        if (r.Kind == RequestKind.WebSocket)
        {
            var i = 0;
            foreach (var message in r.WebSocket?.Messages ?? [])
                into.Add(new JsonObject
                {
                    ["_id"] = $"ws-payload_{N(r.Id)}_{i}", ["_type"] = "websocket_payload", ["parentId"] = id,
                    ["name"] = $"Message {++i}", ["value"] = message, ["mode"] = "text/plain",
                });
            return;
        }
        o["method"] = r.Kind == RequestKind.GraphQL ? "POST" : r.Method;
        o["body"] = InsomniaBody(r);
    }

    static JsonObject InsomniaPair(KeyValue kv)
    {
        var p = new JsonObject { ["name"] = kv.Key, ["value"] = kv.Value };
        if (!kv.Enabled) p["disabled"] = true;
        if (kv.Description is { Length: > 0 } d) p["description"] = d;
        return p;
    }

    static JsonArray InsomniaPairs(IEnumerable<KeyValue> pairs) => [.. pairs.Select(p => (JsonNode)InsomniaPair(p))];

    static JsonObject InsomniaBody(RequestItem r)
    {
        var b = r.Body;
        if (r.Kind == RequestKind.GraphQL || b.Mode == BodyMode.GraphQL)
            return new JsonObject
            {
                ["mimeType"] = "application/graphql",
                ["text"] = new JsonObject { ["query"] = b.Raw ?? "", ["variables"] = JsonOrText(b.GraphQLVariables) }.ToJsonString(Pretty),
            };
        return b.Mode switch
        {
            BodyMode.Json => new JsonObject { ["mimeType"] = b.ContentType ?? "application/json", ["text"] = b.Raw ?? "" },
            BodyMode.Raw => new JsonObject { ["mimeType"] = b.ContentType ?? "text/plain", ["text"] = b.Raw ?? "" },
            BodyMode.FormUrlEncoded => new JsonObject { ["mimeType"] = "application/x-www-form-urlencoded", ["params"] = InsomniaPairs(b.Form) },
            BodyMode.FormData => new JsonObject
            {
                ["mimeType"] = "multipart/form-data",
                ["params"] = new JsonArray([.. b.Form.Select(f =>
                {
                    var p = InsomniaPair(f);
                    if (f.IsFile) { p.Remove("value"); p["type"] = "file"; p["fileName"] = f.Value; }
                    return (JsonNode)p;
                })]),
            },
            BodyMode.Binary => new JsonObject { ["mimeType"] = "application/octet-stream", ["fileName"] = b.FilePath ?? "" },
            _ => new JsonObject(),
        };
    }

    static JsonObject InsomniaAuth(AuthConfig a)
    {
        string V(string key) => a.Get(key) ?? "";
        return a.Type switch
        {
            AuthType.None => new JsonObject { ["type"] = "none" },
            AuthType.Basic or AuthType.Digest => new JsonObject
            {
                ["type"] = a.Type == AuthType.Basic ? "basic" : "digest", ["username"] = V(AuthKeys.Username), ["password"] = V(AuthKeys.Password),
            },
            AuthType.Ntlm => new JsonObject
            {
                ["type"] = "ntlm", ["username"] = V(AuthKeys.Username), ["password"] = V(AuthKeys.Password), ["domain"] = V(AuthKeys.Domain),
            },
            AuthType.Bearer => new JsonObject { ["type"] = "bearer", ["token"] = V(AuthKeys.Token) },
            AuthType.ApiKey => new JsonObject
            {
                ["type"] = "apikey", ["key"] = V(AuthKeys.Key), ["value"] = V(AuthKeys.Value),
                ["addTo"] = V(AuthKeys.In).Equals("query", StringComparison.OrdinalIgnoreCase) ? "queryParams" : "header",
            },
            AuthType.OAuth2 => new JsonObject
            {
                ["type"] = "oauth2", ["grantType"] = V(AuthKeys.GrantType), ["authorizationUrl"] = V(AuthKeys.AuthUrl),
                ["accessTokenUrl"] = V(AuthKeys.TokenUrl), ["clientId"] = V(AuthKeys.ClientId), ["clientSecret"] = V(AuthKeys.ClientSecret),
                ["scope"] = V(AuthKeys.Scope), ["redirectUrl"] = V(AuthKeys.RedirectUri),
                ["username"] = V(AuthKeys.Username), ["password"] = V(AuthKeys.Password),
            },
            _ => new JsonObject(), // Inherit
        };
    }
}
