using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>Imported environments belong to the collection they came with, and nothing in a file is dropped without a word.</summary>
public sealed class ImportScopeTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-scope-" + Guid.NewGuid().ToString("N"));
    readonly WorkspaceStore _store;
    readonly Workspace _ws;

    public ImportScopeTests()
    {
        _ws = WorkspaceStore.Create(_root, "W");
        _store = new WorkspaceStore(_root);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    ImportResult Import(string text) => ImportDetector.Import(_store, _ws, text, "file.txt");

    static string V4(params string[] resources) => """{ "_type": "export", "__export_format": 4, "resources": [ """ + string.Join(",", resources) + " ] }";

    static string Wrk(string id, string name) => $$"""{ "_id": "{{id}}", "_type": "workspace", "parentId": null, "name": "{{name}}" }""";
    static string Req(string id, string parent, string more = "") =>
        $$"""{ "_id": "{{id}}", "_type": "request", "parentId": "{{parent}}", "name": "{{id}}", "method": "GET", "url": "https://x/{{id}}"{{more}} }""";
    static string Env(string id, string parent, string name, string more) =>
        $$"""{ "_id": "{{id}}", "_type": "environment", "parentId": "{{parent}}", "name": "{{name}}", {{more}} }""";

    [Fact]
    public void Each_workspaces_environments_are_locked_to_its_own_collection()
    {
        var result = Import(V4(Wrk("wrk_1", "Shop"), Wrk("wrk_2", "Admin"), Req("a", "wrk_1"), Req("b", "wrk_2"),
            Env("env_1", "wrk_1", "Base Environment", "\"data\": {\"u\": \"1\"}"), Env("env_11", "env_1", "Dev", "\"data\": {}"), Env("env_12", "env_1", "Prod", "\"data\": {}"),
            Env("env_2", "wrk_2", "Base Environment", "\"data\": {}"), Env("env_21", "env_2", "Admin dev", "\"data\": {}")));

        var saved = _store.Load(); // the lock is in the files
        string Owner(EnvironmentModel e) => saved.Collections.Single(c => c.Id == e.CollectionId).Name;
        Assert.Equal([("Admin dev", "Admin"), ("Dev", "Shop"), ("Prod", "Shop")], saved.Environments.OrderBy(e => e.Name).Select(e => (e.Name, Owner(e))));
        Assert.Equal("1", result.Collections.Single(c => c.Name == "Shop").Variables.Single().Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_only_environment_is_imported_as_an_environment(bool v5)
    {
        const string script = "insomnia.baseEnvironment.set('t', 1)";
        var result = Import(v5
            ? $$"""
              type: collection.insomnia.rest/5.0
              name: Shop
              collection:
                - { name: a, url: https://x, method: GET, meta: { id: req_1 }, scripts: { preRequest: "{{script}}" } }
              environments:
                name: Base Environment
                data: { host: x, token: s3cret }
                confidentialKeys: [token]
              """
            : V4(Wrk("wrk_1", "Shop"), Req("a", "wrk_1", $", \"preRequestScript\": \"{script}\""), Env("env_1", "wrk_1", "Base Environment",
                """
                "data": {"host": "x"}, "environmentType": "kv", "kvPairData": [
                  { "name": "host", "value": "x", "type": "str", "enabled": true }, { "name": "token", "value": "s3cret", "type": "str", "isConfidential": true } ]
                """)));

        var col = Assert.Single(result.Collections);
        var env = Assert.Single(result.Environments);
        Assert.Equal(("Base Environment", col.Id), (env.Name, env.CollectionId));
        Assert.Equal([("host", "x", false), ("token", "", true)], env.Variables.Select(v => (v.Key, v.Value, v.Secret)));
        Assert.Equal("s3cret", result.Secrets[env.Id]["token"]);
        Assert.Empty(col.Variables);
        Assert.Equal("pf.environment.set('t', 1)", col.Requests.Single().Scripts.PreRequest);
    }

    [Fact]
    public void Environment_rows_of_every_kind_are_read()
    {
        var result = Import(V4(Wrk("wrk_1", "Shop"), Req("a", "wrk_1"), Env("env_1", "wrk_1", "Base Environment", "\"data\": {\"k\": \"b\"}, \"environmentType\": \"kv\", \"kvPairData\": []"),
            Env("env_2", "env_1", "Dev", """
                "data": { "__insomnia_vault": { "pass": "x" } }, "environmentType": "kv", "kvPairData": [
                  { "name": "obj", "value": "{\"a\":{\"b\":1}}", "type": "json" }, { "name": "pass", "value": "enc", "type": "secret" }, { "name": "", "value": "blank row", "type": "str" } ]
                """)));

        Assert.Equal("b", result.Collections[0].Variables.Single().Value); // an empty table: the JSON counts
        var dev = Assert.Single(result.Environments);
        Assert.Equal([("obj.a.b", "1", false), ("vault.pass", "", true)], dev.Variables.Select(v => (v.Key, v.Value, v.Secret)));
        Assert.Empty(result.Secrets);
        Assert.Contains(result.Warnings, w => w.Contains("Vault", StringComparison.Ordinal));
    }

    [Fact]
    public void A_global_environment_file_is_shared_and_its_environments_are_complete()
    {
        var result = Import("""
            type: environment.insomnia.rest/5.0
            name: Company
            environments:
              name: Base Environment
              data: { host: base, region: eu }
              subEnvironments:
                - { name: Dev, data: { host: dev } }
            """);

        Assert.All(result.Environments, e => Assert.Null(e.CollectionId));
        Assert.Equal(["Company", "Dev"], result.Environments.Select(e => e.Name));
        Assert.Equal([("host", "dev"), ("region", "eu")], result.Environments[1].Variables.Select(v => (v.Key, v.Value)));
    }

    [Fact]
    public void A_folders_environment_does_not_hide_the_base_value()
    {
        var result = Import(V4(Wrk("wrk_1", "Shop"), """{ "_id": "fld_1", "_type": "request_group", "parentId": "wrk_1", "name": "F", "environment": { "u": "folder", "own": "1" } }""",
            Req("a", "fld_1"), Env("env_1", "wrk_1", "Base Environment", "\"data\": {\"u\": \"base\"}"), Env("env_2", "env_1", "Dev", "\"data\": {}")));

        Assert.Equal([("u", "base"), ("own", "1")], result.Collections[0].Variables.Select(v => (v.Key, v.Value)));
        Assert.Contains(result.Warnings, w => w.Contains("Not u:", StringComparison.Ordinal));
    }

    [Fact]
    public void V5_settings_of_the_collection_folders_and_requests_are_kept()
    {
        var result = Import("""
            type: collection.insomnia.rest/5.0
            name: Shop
            meta: { id: wrk_1, description: About }
            authentication: { type: bearer, token: "{{ _['my-token'] }}" }
            headers: [ { name: X-All, value: "1" }, { name: X-Over, value: outer } ]
            scripts: { preRequest: "insomnia.variables.set('a', 1)" }
            collection:
              - name: F
                meta: { id: fld_1 }
                headers: [ { name: X-Folder, value: f } ]
                children:
                  - name: Get
                    url: https://x/users/:id
                    method: GET
                    meta: { id: req_1, description: One user }
                    pathParameters: [ { name: id, value: "7" } ]
                    headers: [ { name: x-over, value: "{{ _.v | upper }}" } ]
                    examples:
                      - { name: Ok, meta: { id: exp_1 }, response: { statusCode: 201, body: hi, headers: [ { name: A, value: b } ] } }
              - { name: Live, url: wss://x, meta: { id: ws-req_1 }, body: { value: hello } }
              - { name: Io, url: https://x, meta: { id: socketio-req_1 }, settings: { path: /io }, eventListeners: [ { eventName: news, isOpen: true } ] }
              - { name: Odd }
            """);

        var col = Assert.Single(result.Collections);
        Assert.Equal(("About", "{{my-token}}", "pf.variables.set('a', 1)"), (col.Description, col.Auth.Get(AuthKeys.Token), col.Scripts.PreRequest));
        var get = col.Folders.Single().Requests.Single();
        Assert.Equal([("X-All", "1"), ("X-Folder", "f"), ("x-over", "{{ _.v | upper }}")], get.Headers.Select(h => (h.Key, h.Value)));
        Assert.Equal(("One user", "https://x/users/7"), (get.Description, get.UrlWithPathVariables()));
        Assert.Equal((201, "hi"), (get.Examples.Single().Status, get.Examples[0].Body));
        Assert.Equal("hello", col.Requests.Single(r => r.Name == "Live").WebSocket!.Messages.Single());
        var io = col.Requests.Single(r => r.Name == "Io");
        Assert.Equal((RequestKind.SocketIo, "/io", "news"), (io.Kind, io.SocketIo!.Path, io.SocketIo.Listeners.Single().Event));
        Assert.Contains(result.Warnings, w => w.Contains("filters", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("\"Odd\"", StringComparison.Ordinal));
    }

    [Fact]
    public void A_design_documents_environments_go_with_its_requests_else_with_its_spec()
    {
        // Compact YAML, as Insomnia wrote it: it starts with a brace but isn't JSON.
        static string Design(string request) => "{_type: export, __export_format: 4, resources: [{_id: wrk_1, _type: workspace, name: Doc}, " + request
            + "{_id: spc_1, _type: api_spec, parentId: wrk_1, contents: '{\"openapi\":\"3.0.0\",\"info\":{\"title\":\"Spec\"},\"paths\":{}}'}, "
            + "{_id: env_1, _type: environment, parentId: wrk_1, name: Base, data: {baseUrl: https://base}}, {_id: env_2, _type: environment, parentId: env_1, name: Dev, data: {}}]}";

        var both = Import(Design("{_id: req_1, _type: request, parentId: wrk_1, name: r, url: https://x}, "));
        Assert.Equal(["Doc", "Spec"], both.Collections.Select(c => c.Name));
        Assert.Equal(both.Collections[0].Id, both.Environments.Single().CollectionId);

        var spec = Import(Design(""));
        Assert.Equal(spec.Collections.Single().Id, spec.Environments.Single().CollectionId);
        Assert.Equal([("baseUrl", "https://base")], spec.Collections[0].Variables.Select(v => (v.Key, v.Value)));
    }

    [Fact]
    public void Broken_links_between_resources_end_with_a_warning()
    {
        var loop = Import(V4(Wrk("wrk_1", "Shop"), Req("a", "wrk_1"), Req("lost", "fld_1"),
            """{ "_id": "fld_1", "_type": "request_group", "parentId": "fld_2", "name": "F1" }""", """{ "_id": "fld_2", "_type": "request_group", "parentId": "fld_1", "name": "F2" }"""));
        Assert.Equal(1, loop.RequestCount);
        Assert.Contains(loop.Warnings, w => w.StartsWith("3 request(s) or folder(s)", StringComparison.Ordinal));

        // A folder under its own id, and items without any id: each is taken once.
        var twice = Import(V4(Wrk("wrk_1", "Shop"), """{ "_id": "fld_1", "_type": "request_group", "parentId": "wrk_1", "name": "F1" }""",
            """{ "_id": "fld_1", "_type": "request_group", "parentId": "fld_1", "name": "F1 again" }""", """{ "_type": "request_group", "name": "No id" }"""));
        Assert.Equal(["F1 again"], twice.Collections[0].Folders.Single().Folders.Select(f => f.Name));
        Assert.Equal("No id", twice.Collections[1].Folders.Single().Name);
    }

    [Fact]
    public void OpenApi_servers_are_locked_to_the_collection()
    {
        var result = Import("""{ "openapi": "3.0.0", "info": { "title": "A" }, "servers": [ { "url": "https://a" }, { "url": "https://b" } ], "paths": {} }""");
        Assert.Equal(2, result.Environments.Count);
        Assert.All(result.Environments, e => Assert.Equal(result.Collections.Single().Id, e.CollectionId));
    }

    [Fact]
    public void Postman_files_from_its_api_and_their_secrets_are_read()
    {
        var result = Import("\uFEFF" + """
            { "collection": { "info": { "name": "P" }, "auth": { "type": "awsv4" }, "item": [],
              "variable": [ { "id": "old", "value": "1" }, { "key": "pw", "value": "s3cret", "type": "secret" } ] } }
            """);
        var col = Assert.Single(result.Collections);
        Assert.Equal([("old", "1"), ("pw", "")], col.Variables.Select(v => (v.Key, v.Value)));
        Assert.Equal("s3cret", result.Secrets[col.Id]["pw"]);
        Assert.Contains(result.Warnings, w => w.Contains("awsv4", StringComparison.Ordinal));
        Assert.DoesNotContain("s3cret", string.Concat(Directory.EnumerateFiles(_root, "*.json", SearchOption.AllDirectories).Select(File.ReadAllText)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("type: mock.insomnia.rest/5.0\nname: M", "no requests or environments")]
    [InlineData("""{ "id": "1", "name": "Old", "order": [], "requests": [] }""", "v1")]
    [InlineData("""{ "range": "A1:B2", "values": [ ["a", "b"] ] }""", "Not a Postman")]
    public void A_file_with_nothing_to_import_is_refused(string text, string reason)
    {
        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => Import(text)).Message, StringComparison.Ordinal);
        Assert.Empty(_ws.Collections);
        Assert.Empty(_ws.Environments);
    }
}
