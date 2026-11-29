using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

public sealed class InsomniaImportTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-ins-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    const string V4 = """
    { "_type": "export", "__export_format": 4, "resources": [
      { "_id": "wrk_1", "_type": "workspace", "parentId": null, "name": "Shop" },
      { "_id": "fld_1", "_type": "request_group", "parentId": "wrk_1", "name": "Users", "metaSortKey": 1,
        "authentication": { "type": "basic", "username": "{{ _.user }}", "password": "p" } },
      { "_id": "req_2", "_type": "request", "parentId": "fld_1", "name": "Create", "method": "post", "metaSortKey": 2,
        "url": "{{ _.baseUrl }}/users", "body": { "mimeType": "application/json", "text": "{\"name\":\"{{ _.name }}\"}" },
        "headers": [ { "name": "X-On", "value": "1" }, { "name": "X-Off", "value": "0", "disabled": true } ],
        "parameters": [ { "name": "a", "value": "1" }, { "name": "b", "value": "2", "disabled": true } ],
        "authentication": {} },
      { "_id": "req_1", "_type": "request", "parentId": "fld_1", "name": "List", "method": "GET", "metaSortKey": 1,
        "url": "{{ _.baseUrl }}/users", "authentication": { "type": "bearer", "token": "{{ _.token }}" } },
      { "_id": "req_3", "_type": "request", "parentId": "wrk_1", "name": "Login", "method": "POST", "url": "https://x/login",
        "body": { "mimeType": "application/x-www-form-urlencoded", "params": [ { "name": "u", "value": "a" }, { "name": "p", "value": "b", "disabled": true } ] },
        "authentication": { "type": "apikey", "key": "X-Key", "value": "k", "addTo": "queryParams" } },
      { "_id": "req_4", "_type": "request", "parentId": "wrk_1", "name": "Upload", "method": "POST", "url": "https://x/up",
        "body": { "mimeType": "multipart/form-data", "params": [ { "name": "f", "type": "file", "fileName": "C:/a.pdf" }, { "name": "t", "value": "x" } ] },
        "authentication": { "type": "oauth2", "grantType": "client_credentials", "accessTokenUrl": "https://auth/token", "clientId": "cid" } },
      { "_id": "req_5", "_type": "request", "parentId": "wrk_1", "name": "Gql", "method": "POST", "url": "https://x/graphql",
        "body": { "mimeType": "application/graphql", "text": "{\"query\":\"{ me { id } }\",\"variables\":{\"a\":1}}" } },
      { "_id": "ws-req_1", "_type": "websocket_request", "parentId": "wrk_1", "name": "Socket", "url": "wss://x/live" },
      { "_id": "ws-payload_1", "_type": "websocket_payload", "parentId": "ws-req_1", "value": "hello" },
      { "_id": "greq_1", "_type": "grpc_request", "parentId": "wrk_1", "name": "Greet", "url": "grpcs://x:5001",
        "protoMethodName": "/greet.Greeter/SayHello", "body": { "text": "{\"name\":\"a\"}" }, "metadata": [ { "name": "m", "value": "1" } ] },
      { "_id": "greq_2", "_type": "grpc_request", "parentId": "wrk_1", "name": "NoMethod", "url": "x:1" },
      { "_id": "env_base", "_type": "environment", "parentId": "wrk_1", "name": "Base Environment",
        "data": { "baseUrl": "https://api.shop.test", "nested": { "id": 7 } } },
      { "_id": "env_prod", "_type": "environment", "parentId": "env_base", "name": "Prod", "data": { "token": "t1" } },
      { "_id": "jar_1", "_type": "cookie_jar", "parentId": "wrk_1" },
      { "_id": "ut_1", "_type": "unit_test_suite", "parentId": "wrk_1" }
    ] }
    """;

    const string V5 = """
    type: collection.insomnia.rest/5.0
    name: Pets
    meta:
      id: wrk_5
    collection:
      - name: Pets
        meta: { id: fld_5, sortKey: -1 }
        children:
          - url: "{{ _.base }}/pets"
            name: List pets
            meta: { id: req_51 }
            method: GET
            parameters:
              - name: limit
                value: "10"
            headers:
              - name: Accept
                value: application/json
      - url: https://x/raw
        name: Raw xml
        meta: { id: req_52 }
        method: PUT
        body:
          mimeType: application/xml
          text: <a/>
        authentication:
          type: bearer
          token: abc
          disabled: true
    environments:
      name: Base Environment
      meta: { id: env_5 }
      data:
        base: https://pets.test
      subEnvironments:
        - name: Staging
          meta: { id: env_51 }
          data:
            base: https://staging.pets.test
    """;

    (WorkspaceStore, Workspace) NewWorkspace() => (new WorkspaceStore(_root), WorkspaceStore.Create(_root, "W"));

    [Fact]
    public void V4_maps_folders_requests_bodies_auth_and_environments()
    {
        var (store, ws) = NewWorkspace();
        var result = ImportDetector.Import(store, ws, V4, "shop.json");

        Assert.Equal(ImportFormat.InsomniaV4, result.Format);
        var col = Assert.Single(result.Collections);
        Assert.Equal("Shop", col.Name);
        Assert.Equal([("baseUrl", "https://api.shop.test"), ("nested.id", "7")], col.Variables.Select(v => (v.Key, v.Value)));
        var prod = Assert.Single(result.Environments);
        Assert.Equal(("Prod", "token", "t1"), (prod.Name, prod.Variables[0].Key, prod.Variables[0].Value));

        var users = Assert.Single(col.Folders);
        Assert.Equal((AuthType.Basic, "{{user}}"), (users.Auth.Type, users.Auth.Get(AuthKeys.Username)));
        Assert.Equal(["List", "Create"], users.Requests.Select(r => r.Name)); // metaSortKey order
        var create = users.Requests[1];
        Assert.Equal(("POST", "{{baseUrl}}/users?a=1", BodyMode.Json), (create.Method, create.Url, create.Body.Mode));
        Assert.Equal("{\"name\":\"{{name}}\"}", create.Body.Raw);
        Assert.Equal(("b", "2", false), (create.DisabledParams!.Single().Key, create.DisabledParams![0].Value, create.DisabledParams[0].Enabled));
        Assert.Null(create.Description);
        Assert.False(create.Headers[1].Enabled);
        Assert.Equal(AuthType.Inherit, create.Auth.Type);
        Assert.Equal("{{token}}", users.Requests[0].Auth.Get(AuthKeys.Token));

        RequestItem R(string name) => col.Requests.Single(r => r.Name == name);
        Assert.Equal((BodyMode.FormUrlEncoded, false), (R("Login").Body.Mode, R("Login").Body.Form[1].Enabled));
        Assert.Equal(("X-Key", "query"), (R("Login").Auth.Get(AuthKeys.Key), R("Login").Auth.Get(AuthKeys.In)));
        Assert.Equal((BodyMode.FormData, true, "C:/a.pdf"), (R("Upload").Body.Mode, R("Upload").Body.Form[0].IsFile, R("Upload").Body.Form[0].Value));
        Assert.Equal(("client_credentials", "https://auth/token"), (R("Upload").Auth.Get(AuthKeys.GrantType), R("Upload").Auth.Get(AuthKeys.TokenUrl)));
        Assert.Equal((RequestKind.GraphQL, "{ me { id } }", "{\"a\":1}"), (R("Gql").Kind, R("Gql").Body.Raw, R("Gql").Body.GraphQLVariables));
        Assert.Equal((RequestKind.WebSocket, "hello"), (R("Socket").Kind, R("Socket").WebSocket!.Messages.Single()));
        var greet = R("Greet");
        Assert.Equal(("https://x:5001", "greet.Greeter", "SayHello", false), (greet.Url, greet.Grpc!.Service, greet.Grpc.Method, greet.Grpc.Plaintext));
        Assert.Equal("m", greet.Headers.Single().Key);

        Assert.DoesNotContain(col.Requests, r => r.Name == "NoMethod");
        Assert.Contains(result.Warnings, w => w.Contains("NoMethod", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("unit_test_suite", StringComparison.Ordinal));
        Assert.Equal(7, result.RequestCount);

        // Written through the store: a reload sees the same tree.
        var loaded = new WorkspaceStore(_root).Load().Collections.Single();
        Assert.Equal(5, loaded.Requests.Count);
        Assert.Equal(2, loaded.Folders.Single().Requests.Count);
    }

    [Fact]
    public void Scripts_are_imported_with_the_insomnia_api_renamed()
    {
        const string v4 = """
        { "_type": "export", "__export_format": 4, "resources": [
          { "_id": "wrk_1", "_type": "workspace", "parentId": null, "name": "Shop" },
          { "_id": "fld_1", "_type": "request_group", "parentId": "wrk_1", "name": "Users",
            "preRequestScript": "insomnia.request.headers.add({ key: 'X-Trace', value: '1' });" },
          { "_id": "req_1", "_type": "request", "parentId": "fld_1", "name": "List", "method": "GET", "url": "https://x/users",
            "preRequestScript": "const base = insomnia.baseEnvironment.get('base');\ninsomnia.environment.set('t', Date.now());",
            "afterResponseScript": "insomnia.test('ok', () => insomnia.expect(insomnia.response.code).to.eql(200));\nconst c = insomnia.cookies.get('sid');\nconst myinsomnia = 1;" }
        ] }
        """;
        var (store, ws) = NewWorkspace();
        var result = ImportDetector.Import(store, ws, v4, "shop.json");

        var folder = Assert.Single(result.Collections).Folders.Single();
        Assert.Equal("pf.request.headers.add({ key: 'X-Trace', value: '1' });", folder.Scripts.PreRequest);
        var list = folder.Requests.Single();
        Assert.Equal("const base = pf.collectionVariables.get('base');\npf.environment.set('t', Date.now());", list.Scripts.PreRequest);
        Assert.Equal("pf.test('ok', () => pf.expect(pf.response.code).to.eql(200));\nconst c = pf.cookies.get('sid');\nconst myinsomnia = 1;", list.Scripts.Test);
        Assert.Contains(result.Warnings, w => w.Contains("insomnia.cookies", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("not imported", StringComparison.Ordinal));

        const string v5 = """
        type: collection.insomnia.rest/5.0
        name: Pets
        meta:
          id: wrk_5
        collection:
          - url: https://x/pets
            name: List pets
            meta: { id: req_51 }
            method: GET
            scripts:
              preRequest: insomnia.variables.set("n", 1);
              afterResponse: |-
                insomnia.test("200", () => {
                  insomnia.response.to.have.status(200);
                });
        """;
        var pets = Assert.Single(ImportDetector.Import(store, ws, v5, "pets.yaml").Collections).Requests.Single();
        Assert.Equal("pf.variables.set(\"n\", 1);", pets.Scripts.PreRequest);
        Assert.Equal("pf.test(\"200\", () => {\n  pf.response.to.have.status(200);\n});", pets.Scripts.Test);
    }

    [Fact]
    public void V5_yaml_maps_collection_tree_and_environments()
    {
        var (store, ws) = NewWorkspace();
        var result = ImportDetector.Import(store, ws, V5, "pets.yaml");

        Assert.Equal(ImportFormat.InsomniaV5, result.Format);
        var col = Assert.Single(result.Collections);
        Assert.Equal(("Pets", "https://pets.test"), (col.Name, col.Variables.Single(v => v.Key == "base").Value));
        var list = col.Folders.Single().Requests.Single();
        Assert.Equal(("GET", "{{base}}/pets?limit=10", "Accept"), (list.Method, list.Url, list.Headers.Single().Key));
        var raw = col.Requests.Single();
        Assert.Equal((BodyMode.Raw, "application/xml", "<a/>", AuthType.None), (raw.Body.Mode, raw.Body.ContentType, raw.Body.Raw, raw.Auth.Type));
        var staging = Assert.Single(result.Environments);
        Assert.Equal(("Staging", "https://staging.pets.test"), (staging.Name, staging.Variables.Single().Value));
    }

    [Fact]
    public void Malformed_input_fails_cleanly_and_writes_nothing()
    {
        var (store, ws) = NewWorkspace();
        Assert.Throws<InvalidDataException>(() => ImportDetector.Import(store, ws, "{ \"_type\": \"export\", ", "bad.json"));
        Assert.Throws<InvalidDataException>(() => ImportDetector.Import(store, ws, "a: [1, 2", "bad.yaml"));
        Assert.Throws<InvalidDataException>(() => ImportDetector.Import(store, ws, "{ \"hello\": 1 }", "other.json"));
        Assert.Throws<InvalidDataException>(() => ImportDetector.Import(store, ws, "   ", "empty.txt"));
        Assert.Empty(ws.Collections);
        Assert.Empty(new WorkspaceStore(_root).Load().Collections);
    }
}
