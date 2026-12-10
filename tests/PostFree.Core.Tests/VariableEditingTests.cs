using PostFree.Core.CodeGen;
using PostFree.Core.Http;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Core.Text;

namespace PostFree.Core.Tests;

/// <summary>Path variables (<c>/users/:id</c>), renaming a variable everywhere, and .env text.</summary>
public sealed class VariableEditingTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-vared-" + Guid.NewGuid().ToString("N"));

    public VariableEditingTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Path_variables_fill_only_path_segments()
    {
        const string url = "{{base}}:8080/users/:id/posts/:post-id?sort=:id#:id";
        Assert.Equal(["id", "post-id"], PathVariables.Names(url));
        Assert.Empty(PathVariables.Names("https://host:8443/a?b=:c"));
        List<KeyValue> values = [new() { Key = "id", Value = "{{userId}}" }, new() { Key = "post-id", Value = "" }];
        Assert.Equal("{{base}}:8080/users/{{userId}}/posts/:post-id?sort=:id#:id", PathVariables.Apply(url, values)); // empty: as written
        values[0].Enabled = false;
        Assert.Equal(url, PathVariables.Apply(url, values));

        // Rows follow the URL: kept by name, new ones empty, gone ones dropped.
        var synced = PathVariables.Sync("/a/:post-id/:new", values)!;
        Assert.Equal([("post-id", ""), ("new", "")], synced.Select(v => (v.Key, v.Value)));
        Assert.Null(PathVariables.Sync("/a/b", values));
    }

    [Fact]
    public void Path_variables_reach_the_wire_codegen_and_Postman()
    {
        var request = new RequestItem { Url = "{{base}}/users/:id", PathVariables = [new() { Key = "id", Value = "{{uid}}", Description = "User id" }] };
        var vars = new VariableContext();
        (vars.Environment["base"], vars.Environment["uid"]) = ("https://api.test", "42");
        Assert.Equal("curl 'https://api.test/users/42'", CodeGenerator.Generate(request, vars, CodeTarget.Curl).Trim());

        var ws = WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        const string json = """
        { "info": { "name": "C", "schema": "https://schema.getpostman.com/json/collection/v2.1.0/collection.json" },
          "item": [ { "name": "Get", "request": { "method": "GET",
            "url": { "raw": "{{base}}/users/:id?x=1", "variable": [ { "key": "id", "value": "7", "description": "User id" } ] } } } ] }
        """;
        var get = PostmanConverter.ImportCollection(store, ws, json).Requests.Single();
        Assert.Equal([("id", "7", "User id")], get.PathVariables!.Select(v => (v.Key, v.Value, v.Description)));
        Assert.Equal("{{base}}/users/7?x=1", get.UrlWithPathVariables());
        var again = PostmanConverter.ImportCollection(store, ws, PostmanConverter.ExportCollection(get.Collection)).Requests.Single();
        Assert.Equal([("id", "7")], again.PathVariables!.Select(v => (v.Key, v.Value)));
    }

    [Fact]
    public void Rename_rewrites_tokens_and_script_calls_only()
    {
        var rename = new VariableRename("token", "accessToken");
        Assert.Equal("Bearer {{accessToken}} {{accessToken}} {{tokenId}} {{$token}}", rename.Apply("Bearer {{token}} {{ token }} {{tokenId}} {{$token}}"));
        Assert.Equal("""pf.environment.get("accessToken"); pm.collectionVariables.set('accessToken', 1); pf.globals.unset(`accessToken`); log("token")""",
            rename.Apply("""pf.environment.get("token"); pm.collectionVariables.set('token', 1); pf.globals.unset(`token`); log("token")"""));

        var ws = WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var col = store.CreateCollection(ws, "Shop");
        var uses = store.CreateRequest(col, "uses");
        uses.Url = "{{base}}/x";
        uses.Headers = [new() { Key = "Authorization", Value = "Bearer {{token}}" }];
        uses.Scripts.Test = """pf.environment.set("token", pf.response.json().t);""";
        store.Save(uses);
        store.Save(store.CreateRequest(col, "other"));

        var changed = Assert.Single(rename.Items(ws));
        Assert.Equal((uses.Id, uses.Path), (changed.Id, changed.Path));
        var fresh = (RequestItem)changed;
        Assert.Equal("Bearer {{accessToken}}", fresh.Headers.Single().Value);
        Assert.Contains("\"accessToken\"", fresh.Scripts.Steps(ScriptStage.PostResponse).Single().Code);
        Assert.Equal("Bearer {{token}}", uses.Headers.Single().Value); // the live item is the caller's to update
    }

    [Fact]
    public void Dotenv_text_parses_and_formats()
    {
        var rows = KeyValueText.ParseDotEnv("""
            # local settings
            export API_URL=https://api.test # the API
            TOKEN="a b\"c\\d\ne"
            RAW='x # y'
            EMPTY=
            """)!;
        Assert.Equal([("API_URL", "https://api.test"), ("TOKEN", "a b\"c\\d\ne"), ("RAW", "x # y"), ("EMPTY", "")], rows.Select(r => (r.Key, r.Value)));
        Assert.Null(KeyValueText.ParseDotEnv("Authorization: Bearer x=")); // key: value lines are not .env
        Assert.Equal(rows.Select(r => (r.Key, r.Value)), KeyValueText.ParseDotEnv(KeyValueText.FormatDotEnv(rows))!.Select(r => (r.Key, r.Value)));
        Assert.Equal("A=1\n", KeyValueText.FormatDotEnv([new() { Key = "A", Value = "1" }, new() { Key = "B", Value = "2", Enabled = false }]));
    }
}
