using PostFree.Core.Export;
using PostFree.Core.Grpc;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>Imports that take more than one request or file: OpenAPI split over files, scripts of cURL commands, Insomnia's proto files.</summary>
public sealed class ImportFilesTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "pf-import-files-" + Guid.NewGuid().ToString("N"));
    readonly WorkspaceStore _store;
    readonly Workspace _ws;

    public ImportFilesTests()
    {
        var root = Path.Combine(_dir, "ws");
        _ws = WorkspaceStore.Create(root, "Import");
        _store = new WorkspaceStore(root);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    string Put(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    ImportResult Import(string path) => ImportDetector.Import(_store, _ws, File.ReadAllText(path), Path.GetFileName(path), path);

    [Fact]
    public void OpenApi_references_to_files_beside_it_are_followed()
    {
        var spec = Put("spec/api/openapi.yaml", """
            openapi: 3.0.0
            info: { title: Split }
            paths:
              /pets: { $ref: 'paths/pets.yaml' }
            components:
              schemas:
                Tag: { type: string, example: from-root }
            """);
        Put("spec/api/paths/pets.yaml", """
            post:
              summary: Add pet
              parameters:
                - $ref: '../../shared/params.json#/Limit'
              requestBody:
                content:
                  application/json:
                    schema: { $ref: '../../shared/pet.yaml#/Pet' }
            """);
        Put("spec/shared/params.json", """{ "Limit": { "name": "limit", "in": "query", "required": true, "example": 5 } }""");
        // A reference inside that file, one back to the first file and a loop.
        Put("spec/shared/pet.yaml", """
            Pet:
              type: object
              properties:
                name: { $ref: '#/Name' }
                tag: { $ref: '../api/openapi.yaml#/components/schemas/Tag' }
                parent: { $ref: 'pet.yaml#/Pet' }
            Name: { type: string, example: Rex }
            """);
        var result = Import(spec);
        var request = Assert.Single(Assert.Single(result.Collections).Requests);
        Assert.Equal(("Add pet", "POST", "{{baseUrl}}/pets?limit=5"), (request.Name, request.Method, request.Url));
        Assert.Contains("\"name\": \"Rex\"", request.Body.Raw, StringComparison.Ordinal);
        Assert.Contains("\"tag\": \"from-root\"", request.Body.Raw, StringComparison.Ordinal);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void OpenApi_references_that_leave_the_disk_or_name_other_files_are_only_reported()
    {
        var secret = Put("secret.txt", "example: leaked");
        var absolute = Put("absolute.yaml", "example: leaked");
        string[] references = ["https://x.test/a.yaml#/A", "//server/share/a.yaml", @"\\server\share\a.yaml", "../secret.txt", absolute, "file:///" + absolute, "missing.yaml#/A", "\u00017#/A"];
        foreach (var reference in references)
        {
            var spec = Put("spec/one.json", new System.Text.Json.Nodes.JsonObject
            {
                ["openapi"] = "3.0.0",
                ["paths"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["/a"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["post"] = new System.Text.Json.Nodes.JsonObject
                        {
                            ["requestBody"] = new System.Text.Json.Nodes.JsonObject
                            {
                                ["content"] = new System.Text.Json.Nodes.JsonObject
                                {
                                    ["application/json"] = new System.Text.Json.Nodes.JsonObject { ["schema"] = new System.Text.Json.Nodes.JsonObject { ["$ref"] = reference } },
                                },
                            },
                        },
                    },
                },
            }.ToJsonString());
            var result = Import(spec);
            Assert.Single(result.Warnings);
            Assert.DoesNotContain("leaked", result.Collections.Single().Requests.Single().Body.Raw ?? "", StringComparison.Ordinal);
        }
        Assert.True(File.Exists(secret));
    }

    [Fact]
    public void A_script_of_curl_commands_becomes_a_request_each()
    {
        var result = Import(Put("calls.sh", """
            #!/usr/bin/env bash
            # List users
            curl 'https://x.test/users' \
              -H 'Accept: application/json' ;

            curl https://x.test/users -d '{
            curl inside: "a value"
            }'
            # Don't stop at this quote
            curl -X DELETE https://x.test/users/1
            curl -H 'A: b'
            """));
        var requests = Assert.Single(result.Collections).Requests;
        Assert.Equal(["List users", "POST https://x.test/users", "Don't stop at this quote"], requests.Select(r => r.Name));
        Assert.Equal(["GET", "POST", "DELETE"], requests.Select(r => r.Method));
        Assert.Contains("curl inside", requests[1].Body.Raw, StringComparison.Ordinal);
        Assert.Contains("command 4", Assert.Single(result.Warnings), StringComparison.Ordinal);

        // cmd: a browser's "Copy all as cURL (cmd)".
        var cmd = Import(Put("cmd.txt", "curl ^\"https://x.test/a^\" ^\r\n  -H ^\"accept: */*^\" &\r\ncurl ^\"https://x.test/b^\" ^\r\n  --data-raw ^\"^{^\\^\"n^\\^\":1^}^\"\r\n"));
        Assert.Equal(["GET https://x.test/a", "POST https://x.test/b"], cmd.Collections.Single().Requests.Select(r => r.Name));
        Assert.Equal("""{"n":1}""", cmd.Collections.Single().Requests[1].Body.Raw);

        // PostFree's own cURL export comes back.
        var script = Exporter.Export(_ws, new(ExportFormat.Curl, new HashSet<Guid> { result.Collections[0].Id }, [])).Single();
        var back = ImportDetector.Import(_store, _ws, script.Content, script.Name);
        Assert.Equal(requests.Select(r => (r.Name, r.Method, r.Url)), back.Collections.Single().Requests.Select(r => (r.Name, r.Method, r.Url)));
    }

    const string Protos = """
        { "_type": "export", "__export_format": 4, "resources": [
          { "_id": "wrk_1", "_type": "workspace", "name": "Greeter" },
          { "_id": "pd_1", "_type": "proto_directory", "parentId": "wrk_1", "name": "api" },
          { "_id": "pd_2", "_type": "proto_directory", "parentId": "pd_1", "name": "common" },
          { "_id": "pf_1", "_type": "proto_file", "parentId": "pd_1", "name": "greet.proto",
            "protoText": "syntax = \"proto3\";\npackage greet;\nimport \"common/types.proto\";\nservice Greeter { rpc SayHello (common.Name) returns (common.Name); }" },
          { "_id": "pf_2", "_type": "proto_file", "parentId": "pd_2", "name": "types.proto", "protoText": "syntax = \"proto3\";\npackage common;\nmessage Name { string name = 1; }" },
          { "_id": "pf_3", "_type": "proto_file", "parentId": "wrk_1", "name": "../../../escape.proto", "protoText": "syntax = \"proto3\";" },
          { "_id": "greq_1", "_type": "grpc_request", "parentId": "wrk_1", "name": "Greet", "url": "grpc://x:1", "protoFileId": "pf_1", "protoMethodName": "/greet.Greeter/SayHello" },
          { "_id": "greq_2", "_type": "grpc_request", "parentId": "wrk_1", "name": "Lost", "url": "grpc://x:1", "protoFileId": "pf_9", "protoMethodName": "/greet.Greeter/SayHello" }
        ] }
        """;

    [Fact]
    public void Insomnia_proto_files_are_written_and_used()
    {
        var result = Import(Put("insomnia.json", Protos));
        var requests = result.Collections.Single().Requests;
        var greet = requests.Single(r => r.Name == "Greet").Grpc!;
        Assert.False(greet.UseReflection);
        Assert.Equal(["protos/Greeter/api/greet.proto"], greet.ProtoFiles);
        Assert.Equal(["protos/Greeter/api"], greet.ImportPaths!);
        var schema = GrpcSchema.FromProtoFiles(greet.ProtoFiles.Select(p => Path.Combine(_store.Root, p)), greet.ImportPaths!.Select(p => Path.Combine(_store.Root, p)));
        Assert.Equal("greet.Greeter", Assert.Single(schema.Services).FullName);
        Assert.True(requests.Single(r => r.Name == "Lost").Grpc!.UseReflection);
        Assert.Contains("1 gRPC request(s)", Assert.Single(result.Warnings), StringComparison.Ordinal);
        Assert.Equal(3, Directory.EnumerateFiles(_dir, "*.proto", SearchOption.AllDirectories).Count(f => f.StartsWith(Path.Combine(_store.Root, "protos", "Greeter"), StringComparison.Ordinal)));
        Assert.Equal(3, Directory.EnumerateFiles(_dir, "*.proto", SearchOption.AllDirectories).Count()); // none outside it
    }
}
