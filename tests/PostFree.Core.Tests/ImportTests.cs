using System.Text.Json;
using System.Text.Json.Nodes;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

public sealed class ImportTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-imp-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    const string Collection = """
    {
      "info": { "_postman_id": "x", "name": "Shop API", "description": { "content": "The shop", "type": "text/markdown" },
                "schema": "https://schema.getpostman.com/json/collection/v2.1.0/collection.json" },
      "auth": { "type": "bearer", "bearer": [ { "key": "token", "value": "{{token}}", "type": "string" } ] },
      "event": [ { "listen": "prerequest", "script": { "type": "text/javascript", "exec": ["console.log('a');", "console.log('b');"] } } ],
      "variable": [ { "key": "baseUrl", "value": "https://api.shop.test" }, { "key": "off", "value": "1", "disabled": true } ],
      "item": [
        { "name": "Users", "description": "User endpoints",
          "auth": { "type": "basic", "basic": [ { "key": "username", "value": "u" }, { "key": "password", "value": "p" } ] },
          "item": [
            { "name": "Admin",
              "auth": { "type": "oauth2", "oauth2": [ { "key": "grant_type", "value": "password_credentials" },
                        { "key": "accessTokenUrl", "value": "https://auth/token" }, { "key": "clientId", "value": "cid" },
                        { "key": "addTokenTo", "value": "header" } ] },
              "item": [
                { "name": "Delete user",
                  "request": { "method": "DELETE", "url": { "raw": "{{baseUrl}}/users/:id", "host": ["{{baseUrl}}"], "path": ["users", ":id"] },
                               "auth": { "type": "noauth" } } }
              ] },
            { "name": "Get user",
              "event": [ { "listen": "test", "script": { "exec": "pm.test('ok', () => pm.response.to.have.status(200));" } } ],
              "request": { "method": "GET", "url": "{{baseUrl}}/users/{{id}}",
                           "header": [ { "key": "Accept", "value": "application/json" }, { "key": "X-Off", "value": "1", "disabled": true, "description": "unused" } ],
                           "description": "Fetch one" },
              "response": [ { "name": "Found", "code": 200, "status": "OK", "header": [ { "key": "Content-Type", "value": "application/json" } ], "body": "{\"id\":1}" },
                            { "name": "Missing", "code": 404, "body": "{}" } ] }
          ] },
        { "name": "Create (json)", "request": { "method": "post", "url": "{{baseUrl}}/users",
            "body": { "mode": "raw", "raw": "{\"name\":\"x\"}", "options": { "raw": { "language": "json" } } } } },
        { "name": "Xml", "request": { "method": "POST", "url": "{{baseUrl}}/xml",
            "body": { "mode": "raw", "raw": "<a/>", "options": { "raw": { "language": "xml" } } } } },
        { "name": "Login (urlencoded)", "request": { "method": "POST", "url": "{{baseUrl}}/login",
            "auth": { "type": "apikey", "apikey": [ { "key": "key", "value": "X-Key" }, { "key": "value", "value": "k" }, { "key": "in", "value": "header" } ] },
            "body": { "mode": "urlencoded", "urlencoded": [ { "key": "user", "value": "a" }, { "key": "pass", "value": "b", "disabled": true } ] } } },
        { "name": "Upload (formdata)", "request": { "method": "POST", "url": "{{baseUrl}}/upload",
            "auth": { "type": "digest", "digest": [ { "key": "username", "value": "d" }, { "key": "password", "value": "dp" } ] },
            "body": { "mode": "formdata", "formdata": [ { "key": "title", "value": "t", "type": "text" }, { "key": "doc", "type": "file", "src": ["C:/a.pdf"] } ] } } },
        { "name": "Binary", "request": { "method": "PUT", "url": "{{baseUrl}}/blob",
            "auth": { "type": "ntlm", "ntlm": [ { "key": "username", "value": "n" }, { "key": "password", "value": "np" }, { "key": "domain", "value": "CORP" } ] },
            "body": { "mode": "file", "file": { "src": "C:/blob.bin" } } } },
        { "name": "Query (graphql)", "request": { "method": "POST", "url": "{{baseUrl}}/graphql",
            "body": { "mode": "graphql", "graphql": { "query": "{ me { id } }", "variables": "{\"a\":1}" } } } },
        { "name": "Bare string request", "request": "https://example.com/ping" }
      ]
    }
    """;

    [Fact]
    public void Import_maps_every_feature_and_export_reimports_to_an_equal_tree()
    {
        var ws = WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);

        PostmanConverter.ImportCollection(store, ws, Collection);
        var col = store.Load().Collections.Single(); // from disk

        Assert.Equal(("Shop API", "The shop"), (col.Name, col.Description));
        Assert.Equal(AuthType.Bearer, col.Auth.Type);
        Assert.Equal("console.log('a');\nconsole.log('b');", col.Scripts.PreRequest);
        Assert.Equal([("baseUrl", true), ("off", false)], col.Variables.Select(v => (v.Key, v.Enabled)));

        var users = col.Folders.Single();
        Assert.Equal(("User endpoints", "u"), (users.Description, users.Auth.Get(AuthKeys.Username)));
        var admin = users.Folders.Single();
        Assert.Equal(("password", "https://auth/token", "cid"),
            (admin.Auth.Get(AuthKeys.GrantType), admin.Auth.Get(AuthKeys.TokenUrl), admin.Auth.Get(AuthKeys.ClientId)));
        var delete = admin.Requests.Single();
        Assert.Equal(("DELETE", "{{baseUrl}}/users/:id", AuthType.None), (delete.Method, delete.Url, delete.Auth.Type));

        var get = users.Requests.Single();
        Assert.Equal((AuthType.Inherit, "u"), (get.Auth.Type, get.EffectiveAuth().Get(AuthKeys.Username)));
        Assert.Equal("Fetch one", get.Description);
        Assert.StartsWith("pf.test", get.Scripts.Test);
        Assert.False(get.Headers[1].Enabled);
        Assert.Equal([("Found", 200), ("Missing", 404)], get.Examples.Select(e => (e.Name, e.Status)));
        Assert.Equal("{\"id\":1}", get.Examples[0].Body);

        RequestItem R(string name) => col.Requests.Single(r => r.Name == name);
        Assert.Equal(("POST", BodyMode.Json), (R("Create (json)").Method, R("Create (json)").Body.Mode));
        Assert.Equal((BodyMode.Raw, "application/xml"), (R("Xml").Body.Mode, R("Xml").Body.ContentType));
        Assert.Equal(("X-Key", "header"), (R("Login (urlencoded)").Auth.Get(AuthKeys.Key), R("Login (urlencoded)").Auth.Get(AuthKeys.In)));
        Assert.False(R("Login (urlencoded)").Body.Form[1].Enabled);
        var file = R("Upload (formdata)").Body.Form[1];
        Assert.Equal((true, "C:/a.pdf"), (file.IsFile, file.Value));
        Assert.Equal((AuthType.Digest, AuthType.Ntlm), (R("Upload (formdata)").Auth.Type, R("Binary").Auth.Type));
        Assert.Equal((BodyMode.Binary, "C:/blob.bin", "CORP"), (R("Binary").Body.Mode, R("Binary").Body.FilePath, R("Binary").Auth.Get(AuthKeys.Domain)));
        var gql = R("Query (graphql)");
        Assert.Equal((RequestKind.GraphQL, "{ me { id } }", "{\"a\":1}"), (gql.Kind, gql.Body.Raw, gql.Body.GraphQLVariables));
        Assert.Equal(("GET", "https://example.com/ping"), (R("Bare string request").Method, R("Bare string request").Url));

        var exported = PostmanConverter.ExportCollection(col);
        Assert.Contains("pm.response.to.have.status", exported); // Postman's name on the way out
        PostmanConverter.ImportCollection(store, ws, exported);
        var reloaded = store.Load().Collections;
        Assert.Equal(2, reloaded.Count);
        Assert.True(JsonNode.DeepEquals(Snapshot(reloaded[0]), Snapshot(reloaded[1])),
            Snapshot(reloaded[0]).ToJsonString() + "\n!=\n" + Snapshot(reloaded[1]).ToJsonString());
    }

    [Fact]
    public void Environment_secrets_are_returned_not_stored()
    {
        var ws = WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        const string json = """
        { "name": "Prod", "values": [
            { "key": "host", "value": "prod.test", "type": "default", "enabled": true },
            { "key": "apiKey", "value": "s3cret", "type": "secret", "enabled": true },
            { "key": "old", "value": "x", "enabled": false } ] }
        """;

        var (env, secrets) = PostmanConverter.ImportEnvironment(store, ws, json);

        Assert.Equal("s3cret", secrets["apiKey"]);
        Assert.DoesNotContain("s3cret", File.ReadAllText(env.Path));
        var saved = store.Load().Environments.Single();
        Assert.Equal([("host", "prod.test", false, true), ("apiKey", "", true, true), ("old", "x", false, false)],
            saved.Variables.Select(v => (v.Key, v.Value, v.Secret, v.Enabled)));
    }

    /// <summary>Tree as JSON without identity/order fields, for structural comparison.</summary>
    static JsonObject Snapshot(TreeItem item)
    {
        var node = JsonSerializer.SerializeToNode<object>(item, WorkspaceStore.Json)!.AsObject();
        node.Remove("id");
        node.Remove("seq");
        if (item is Folder f)
        {
            node["folders"] = new JsonArray([.. f.Folders.Select(x => (JsonNode)Snapshot(x))]);
            node["requests"] = new JsonArray([.. f.Requests.Select(x => (JsonNode)Snapshot(x))]);
        }
        return node;
    }
}
