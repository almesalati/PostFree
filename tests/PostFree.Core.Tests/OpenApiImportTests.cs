using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

public sealed class OpenApiImportTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-oas-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    const string OpenApi3 = """
    openapi: 3.0.3
    info:
      title: Petstore
      version: 1.0.0
    servers:
      - url: https://{env}.pets.test/v1
        description: Production
        variables:
          env: { default: api }
      - url: http://localhost:8080/v1
        description: Local
    security:
      - bearerAuth: []
    tags:
      - name: pets
        description: Pet operations
    paths:
      /pets/{petId}:
        parameters:
          - $ref: '#/components/parameters/PetId'
        get:
          tags: [pets]
          summary: Get a pet
          parameters:
            - name: verbose
              in: query
              schema: { type: boolean }
            - name: fields
              in: query
              required: true
              schema: { type: string, example: name }
            - name: X-Trace
              in: header
              required: true
              schema: { type: string }
          security:
            - apiKey: []
        put:
          tags: [pets]
          operationId: updatePet
          requestBody:
            content:
              application/json:
                schema:
                  $ref: '#/components/schemas/Pet'
      /health:
        get:
          operationId: health
          security: []
      /upload:
        post:
          summary: Upload
          requestBody:
            content:
              multipart/form-data:
                schema:
                  type: object
                  properties:
                    file: { type: string, format: binary }
                    note: { type: string }
    components:
      parameters:
        PetId:
          name: petId
          in: path
          required: true
          schema: { type: integer, example: 42 }
      securitySchemes:
        bearerAuth: { type: http, scheme: bearer }
        apiKey: { type: apiKey, in: header, name: X-Api-Key }
      schemas:
        Pet:
          type: object
          properties:
            id: { type: integer }
            name: { type: string, example: Rex }
            tags:
              type: array
              items: { type: string }
            parent:
              $ref: '#/components/schemas/Pet'
    """;

    const string Swagger2 = """
    {
      "swagger": "2.0",
      "info": { "title": "Legacy", "version": "1" },
      "host": "legacy.test", "basePath": "/api", "schemes": ["https"],
      "securityDefinitions": { "basic": { "type": "basic" } },
      "security": [ { "basic": [] } ],
      "paths": {
        "/items": {
          "post": {
            "summary": "Create item", "consumes": ["application/json"],
            "parameters": [ { "in": "body", "name": "body", "schema": { "$ref": "#/definitions/Item" } } ]
          }
        },
        "/login": {
          "post": {
            "operationId": "login", "consumes": ["application/x-www-form-urlencoded"],
            "parameters": [ { "in": "formData", "name": "user", "type": "string", "default": "me" } ]
          }
        }
      },
      "definitions": { "Item": { "type": "object", "properties": { "sku": { "type": "string", "example": "A1" }, "qty": { "type": "integer" } } } }
    }
    """;

    (WorkspaceStore, Workspace) NewWorkspace() => (new WorkspaceStore(_root), WorkspaceStore.Create(_root, "W"));

    [Fact]
    public void OpenApi3_yaml_maps_tags_servers_refs_bodies_and_security()
    {
        var (store, ws) = NewWorkspace();
        var result = ImportDetector.Import(store, ws, OpenApi3, "petstore.yaml");

        Assert.Equal(ImportFormat.OpenApi, result.Format);
        var col = Assert.Single(result.Collections);
        Assert.Equal("Petstore", col.Name);
        Assert.Equal([("baseUrl", "https://api.pets.test/v1"), ("petId", "42")], col.Variables.Select(v => (v.Key, v.Value)));
        Assert.Equal(AuthType.Bearer, col.Auth.Type);
        Assert.Equal(["Production", "Local"], result.Environments.Select(e => e.Name));
        Assert.Equal("http://localhost:8080/v1", result.Environments[1].Variables.Single().Value);

        var pets = Assert.Single(col.Folders);
        Assert.Equal(("pets", "Pet operations"), (pets.Name, pets.Description));
        var get = pets.Requests.Single(r => r.Name == "Get a pet");
        Assert.Equal(("GET", "{{baseUrl}}/pets/{{petId}}?fields=name"), (get.Method, get.Url));
        Assert.Equal(("verbose", false), (get.DisabledParams!.Single().Key, get.DisabledParams![0].Enabled));
        Assert.Equal(("X-Trace", true), (get.Headers.Single().Key, get.Headers.Single().Enabled));
        Assert.Equal((AuthType.ApiKey, "X-Api-Key", "header"), (get.Auth.Type, get.Auth.Get(AuthKeys.Key), get.Auth.Get(AuthKeys.In)));

        var put = pets.Requests.Single(r => r.Name == "updatePet");
        Assert.Equal((BodyMode.Json, AuthType.Inherit), (put.Body.Mode, put.Auth.Type));
        var body = JsonNode.Parse(put.Body.Raw!)!;
        Assert.Equal(("Rex", 0, "string"), (body["name"]!.GetValue<string>(), body["id"]!.GetValue<int>(), body["tags"]![0]!.GetValue<string>()));
        Assert.Null(body["parent"]); // cycle cut off

        var health = col.Requests.Single(r => r.Name == "health");
        Assert.Equal(AuthType.None, health.Auth.Type);
        var upload = col.Requests.Single(r => r.Name == "Upload");
        Assert.Equal((BodyMode.FormData, "file", true, "note", false),
            (upload.Body.Mode, upload.Body.Form[0].Key, upload.Body.Form[0].IsFile, upload.Body.Form[1].Key, upload.Body.Form[1].IsFile));
    }

    [Fact]
    public void Swagger2_json_maps_host_body_form_and_basic_auth()
    {
        var (store, ws) = NewWorkspace();
        var result = ImportDetector.Import(store, ws, Swagger2, "legacy.json");

        Assert.Equal(ImportFormat.Swagger, result.Format);
        var col = Assert.Single(result.Collections);
        Assert.Equal("https://legacy.test/api", col.Variables.Single(v => v.Key == "baseUrl").Value);
        Assert.Equal((AuthType.Basic, "{{username}}"), (col.Auth.Type, col.Auth.Get(AuthKeys.Username)));
        Assert.Empty(result.Environments);
        var create = col.Requests.Single(r => r.Name == "Create item");
        Assert.Equal(("POST", "{{baseUrl}}/items", BodyMode.Json), (create.Method, create.Url, create.Body.Mode));
        Assert.Equal("A1", JsonNode.Parse(create.Body.Raw!)!["sku"]!.GetValue<string>());
        var login = col.Requests.Single(r => r.Name == "login");
        Assert.Equal((BodyMode.FormUrlEncoded, "user", "me"), (login.Body.Mode, login.Body.Form.Single().Key, login.Body.Form.Single().Value));
    }

    [Theory]
    [InlineData("openapi: 3.1.0\ninfo: { title: t }\npaths: {}", ImportFormat.OpenApi)]
    [InlineData("{ \"swagger\": \"2.0\", \"paths\": {} }", ImportFormat.Swagger)]
    [InlineData("{ \"_type\": \"export\", \"resources\": [] }", ImportFormat.InsomniaV4)]
    [InlineData("type: collection.insomnia.rest/5.0\nname: x", ImportFormat.InsomniaV5)]
    [InlineData("type: environment.insomnia.rest/5.0\nname: x", ImportFormat.InsomniaV5)]
    [InlineData("{ \"info\": { \"name\": \"c\" }, \"item\": [] }", ImportFormat.PostmanCollection)]
    [InlineData("{ \"name\": \"e\", \"values\": [] }", ImportFormat.PostmanEnvironment)]
    [InlineData("curl -X POST https://x.test -d a=1", ImportFormat.Curl)]
    [InlineData("just: yaml", ImportFormat.Unknown)]
    [InlineData("{ not json", ImportFormat.Unknown)]
    [InlineData("a: &x [*x]", ImportFormat.Unknown)]
    public void Detects_formats(string text, ImportFormat expected) => Assert.Equal(expected, ImportDetector.Detect(text, null));

    [Fact]
    public void Large_spec_imports_quickly_with_each_file_written_once()
    {
        var yaml = new StringBuilder("openapi: 3.0.0\ninfo: { title: Big }\npaths:\n");
        for (var i = 0; yaml.Length < 5_000_000; i++)
            yaml.Append($"  /items{i}/{{id}}:\n    post:\n      tags: [t{i % 50}]\n      summary: Op {i}\n      description: {new string('x', 2000)}\n")
                .Append("      requestBody:\n        content:\n          application/json:\n            schema: { type: object, properties: { a: { type: string }, b: { type: integer } } }\n");
        var text = yaml.ToString();
        var sw = Stopwatch.StartNew();
        var root = ImportDetector.Parse(text);
        Assert.Equal(ImportFormat.OpenApi, ImportDetector.Detect(root));
        Assert.True(sw.ElapsedMilliseconds < 3000, // loose regression guard: parallel test classes share the CPU
            $"parsing 5 MB of YAML took {sw.ElapsedMilliseconds} ms");

        var (store, ws) = NewWorkspace();
        List<string> writes = [];
        store.Mutated += (_, path, _) => { lock (writes) writes.Add(path); };
        sw.Restart();
        var result = ImportDetector.Import(store, ws, text, "big.yaml");
        var elapsed = sw.ElapsedMilliseconds;
        TestContext.Current.SendDiagnosticMessage($"5 MB OpenAPI import: {result.RequestCount} requests in {elapsed} ms");
        // About 0.9 s in a standalone Release process; the bound is loose because test hosts write files more slowly.
        Assert.True(elapsed < 4000, $"importing {result.RequestCount} requests took {elapsed} ms");
        Assert.Equal(writes.Count, writes.Distinct().Count()); // one write per file
        Assert.Equal(result.RequestCount + 51, writes.Count); // requests + collection + 50 tag folders

        // Same bytes as an ordinary save: re-saving the loaded tree changes nothing.
        writes.Clear();
        var loaded = new WorkspaceStore(_root).Load().Collections.Single();
        Assert.Equal(result.RequestCount, loaded.Folders.Sum(f => f.Requests.Count));
        foreach (var r in loaded.Folders.SelectMany(f => f.Requests)) store.Save(r);
        Assert.Empty(writes);
    }
}
