using System.Text.Json.Nodes;
using PostFree.Core.Export;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

public sealed class ExportTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-export-" + Guid.NewGuid().ToString("N"));
    readonly WorkspaceStore _store;
    readonly Workspace _ws;
    readonly Folder _shop, _users, _admin, _other;
    readonly RequestItem _list, _get, _create, _purge, _live, _greet;
    readonly EnvironmentModel _prod;

    const string Token = "s3cret-token", Password = "hunter2", EnvSecret = "env-secret";

    public ExportTests()
    {
        _ws = WorkspaceStore.Create(_root, "Workspace");
        _store = new WorkspaceStore(_root);

        _shop = _store.CreateCollection(_ws, "Shop");
        _shop.Variables.Add(new KeyValue { Key = "baseUrl", Value = "https://api.shop.test" });
        _shop.Auth = new AuthConfig { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = Token } };
        _users = _store.CreateFolder(_shop, "Users");
        _users.Description = "User operations";
        _list = _store.CreateRequest(_users, "List users");
        _list.Url = "{{baseUrl}}/users?page=1";
        _list.Headers = [new() { Key = "X-Trace", Value = "abc" }, new() { Key = "X-Off", Value = "0", Enabled = false }];
        _list.DisabledParams = [new() { Key = "limit", Value = "10", Enabled = false, Index = 1 }];
        _get = _store.CreateRequest(_users, "Get user");
        _get.Url = "{{baseUrl}}/users/{{id}}";
        _get.Auth = new AuthConfig { Type = AuthType.Basic, Values = { [AuthKeys.Username] = "ann", [AuthKeys.Password] = Password } };
        _create = _store.CreateRequest(_users, "Create user");
        (_create.Method, _create.Url) = ("POST", "{{baseUrl}}/users");
        _create.Body = new RequestBody { Mode = BodyMode.Json, Raw = """{"name":"{{name}}"}""" };
        _create.Examples = [new() { Name = "Created", Status = 201, Body = """{"id":1}""" }];
        _admin = _store.CreateFolder(_shop, "Admin");
        _purge = _store.CreateRequest(_admin, "Purge");
        (_purge.Method, _purge.Url) = ("DELETE", "{{baseUrl}}/purge");
        _purge.Auth = new AuthConfig { Type = AuthType.ApiKey, Values = { [AuthKeys.Key] = "X-Key", [AuthKeys.Value] = "{{apiKey}}", [AuthKeys.In] = "header" } };
        _live = _store.CreateRequest(_shop, "Live", RequestKind.WebSocket);
        _live.Url = "wss://api.shop.test/live";
        _live.WebSocket!.Messages = ["hello"];
        _greet = _store.CreateRequest(_shop, "Greet", RequestKind.Grpc);
        _greet.Url = "https://api.shop.test:5001";
        (_greet.Grpc!.Service, _greet.Grpc.Method) = ("greet.Greeter", "SayHello");

        _other = _store.CreateCollection(_ws, "Other");
        _store.CreateRequest(_other, "Ping").Url = "https://other.test/ping";

        _prod = _store.CreateEnvironment(_ws, "Prod");
        _prod.Variables = [new() { Key = "baseUrl", Value = "https://prod.shop.test" }, new() { Key = "apiKey", Secret = true }];
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    ExportOptions Options(ExportFormat format, params Guid[] items) => new(format, items.ToHashSet(), []);

    ExportFile Single(ExportOptions options) => Assert.Single(Exporter.Export(_ws, options));

    [Fact]
    public void Every_format_is_listed()
    {
        Assert.Equal(Enum.GetValues<ExportFormat>(), Exporter.Formats.Select(f => f.Format));
        Assert.Equal([ExportFormat.Postman, ExportFormat.Insomnia, ExportFormat.Http], Exporter.Formats.Where(f => f.SupportsEnvironments).Select(f => f.Format));
    }

    [Fact]
    public void Request_selection_keeps_its_folders_only()
    {
        var file = Single(Options(ExportFormat.Postman, _get.Id));
        Assert.Equal("Shop.postman_collection.json", file.Name);
        var root = JsonNode.Parse(file.Content)!;
        Assert.Equal("Shop", (string?)root["info"]!["name"]);
        var users = Assert.Single(root["item"]!.AsArray())!;
        Assert.Equal("Users", (string?)users["name"]);
        Assert.Equal("Get user", (string?)Assert.Single(users["item"]!.AsArray())!["name"]);
    }

    [Fact]
    public void Folder_selection_takes_the_subtree_and_two_collections_become_folders()
    {
        var root = JsonNode.Parse(Single(Options(ExportFormat.Postman, _users.Id, _other.Id)).Content)!;
        Assert.Equal("Workspace", (string?)root["info"]!["name"]);
        var items = root["item"]!.AsArray();
        Assert.Equal(["Shop", "Other"], items.Select(i => (string?)i!["name"]));
        Assert.Equal(["List users", "Get user", "Create user"], items[0]!["item"]![0]!["item"]!.AsArray().Select(i => (string?)i!["name"]));
        Assert.Equal("bearer", (string?)items[0]!["auth"]!["type"]); // auth kept on the wrapped collection
    }

    [Fact]
    public void Secrets_are_left_out_of_every_format_unless_included()
    {
        foreach (var format in Enum.GetValues<ExportFormat>())
        {
            var files = Exporter.Export(_ws, new(format, new HashSet<Guid> { _shop.Id }, [_prod], ActiveEnvironment: _prod,
                EnvironmentValues: _ => new Dictionary<string, string> { ["apiKey"] = EnvSecret }));
            var all = string.Concat(files.Select(f => f.Content));
            Assert.DoesNotContain(Token, all, StringComparison.Ordinal);
            Assert.DoesNotContain(Password, all, StringComparison.Ordinal);
            Assert.DoesNotContain(EnvSecret, all, StringComparison.Ordinal);
        }

        var included = Exporter.Export(_ws, new(ExportFormat.Postman, new HashSet<Guid> { _shop.Id }, [_prod], IncludeSecrets: true,
            ActiveEnvironment: _prod, EnvironmentValues: _ => new Dictionary<string, string> { ["apiKey"] = EnvSecret }));
        Assert.Equal(["Shop.postman_collection.json", "Prod.postman_environment.json"], included.Select(f => f.Name));
        Assert.Contains(Token, included[0].Content, StringComparison.Ordinal);
        Assert.Contains(EnvSecret, included[1].Content, StringComparison.Ordinal);
        // The workspace itself is untouched.
        Assert.Equal(Token, _shop.Auth.Get(AuthKeys.Token));
    }

    [Fact]
    public void Included_secrets_come_from_every_selected_environment()
    {
        var staging = _store.CreateEnvironment(_ws, "Staging");
        staging.Variables = [new() { Key = "apiKey", Secret = true }];
        var files = Exporter.Export(_ws, new(ExportFormat.Postman, new HashSet<Guid> { _shop.Id }, [_prod, staging], IncludeSecrets: true, ActiveEnvironment: _prod,
            EnvironmentValues: id => new Dictionary<string, string> { ["apiKey"] = id == staging.Id ? "staging-secret" : EnvSecret }));
        string File(string name) => files.Single(f => f.Name == name).Content;
        Assert.Contains(EnvSecret, File("Prod.postman_environment.json"), StringComparison.Ordinal);
        Assert.Contains("staging-secret", File("Staging.postman_environment.json"), StringComparison.Ordinal);
    }

    [Fact]
    public void An_exported_environment_carries_its_folders_shared_variables()
    {
        var eu = _store.CreateEnvironment(_ws, "Frankfurt", "regions");
        eu.Variables.Add(new EnvVariable { Key = "region", Value = "eu" });
        _store.Save(eu);
        _store.SaveFolderVariables(_ws, "regions", [new() { Key = "baseUrl", Value = "https://regions.api" }, new() { Key = "region", Value = "any" }]);

        var file = Exporter.Export(_ws, new(ExportFormat.Postman, new HashSet<Guid> { _shop.Id }, [eu]))[1];
        var values = JsonNode.Parse(file.Content)!["values"]!.AsArray().ToDictionary(v => (string)v!["key"]!, v => (string)v!["value"]!);
        Assert.Equal(("https://regions.api", "eu"), (values["baseUrl"], values["region"])); // its own value wins
        Assert.Single(eu.Variables); // the workspace's environment is untouched
    }

    [Fact]
    public void Resolving_uses_the_active_environment_but_keeps_secret_placeholders()
    {
        var options = new ExportOptions(ExportFormat.Curl, new HashSet<Guid> { _purge.Id }, [], ResolveVariables: true, ActiveEnvironment: _prod,
            EnvironmentValues: _ => new Dictionary<string, string> { ["apiKey"] = EnvSecret });
        var script = Single(options).Content;
        Assert.Contains("'https://prod.shop.test/purge'", script, StringComparison.Ordinal);
        Assert.Contains("X-Key: {{apiKey}}", script, StringComparison.Ordinal);
        Assert.Contains("X-Key: " + EnvSecret, Single(options with { IncludeSecrets = true }).Content, StringComparison.Ordinal);
        Assert.Contains("'{{baseUrl}}/purge'", Single(options with { ResolveVariables = false }).Content, StringComparison.Ordinal);
    }

    [Fact]
    public void Postman_round_trips_through_the_importer()
    {
        var result = ImportDetector.Import(_store, _ws, Single(Options(ExportFormat.Postman, _shop.Id)).Content, "shop.json");
        var col = Assert.Single(result.Collections);
        Assert.Equal(("Shop", "https://api.shop.test"), (col.Name, col.Variables.Single().Value));
        Assert.Equal((AuthType.Bearer, ""), (col.Auth.Type, col.Auth.Get(AuthKeys.Token)));
        var list = col.Folders[0].Requests[0];
        Assert.Equal((_list.Url, "limit"), (list.Url, list.DisabledParams!.Single().Key));
        Assert.Equal(["X-Trace", "X-Off"], list.Headers.Select(h => h.Key));
        Assert.False(list.Headers[1].Enabled);
        var create = col.Folders[0].Requests[2];
        Assert.Equal((BodyMode.Json, _create.Body.Raw, 201), (create.Body.Mode, create.Body.Raw, create.Examples.Single().Status));
        Assert.Equal("{{apiKey}}", col.Folders[1].Requests[0].Auth.Get(AuthKeys.Value));
    }

    [Fact]
    public void Insomnia_round_trips_through_the_importer()
    {
        var file = Single(new ExportOptions(ExportFormat.Insomnia, new HashSet<Guid> { _shop.Id }, [_prod], IncludeSecrets: true,
            ActiveEnvironment: _prod, EnvironmentValues: _ => new Dictionary<string, string> { ["apiKey"] = EnvSecret }));
        Assert.Equal("Shop.insomnia.json", file.Name);
        var root = JsonNode.Parse(file.Content)!;
        Assert.Equal(("export", 4), ((string?)root["_type"], (int?)root["__export_format"]));

        var result = ImportDetector.Import(_store, _ws, file.Content, file.Name);
        Assert.Equal(ImportFormat.InsomniaV4, result.Format);
        var col = Assert.Single(result.Collections);
        Assert.Equal("Shop", col.Name);
        Assert.Equal("https://api.shop.test", col.Variables.Single(v => v.Key == "baseUrl").Value);
        Assert.Equal(["Users", "Admin"], col.Folders.Select(f => f.Name));
        Assert.Equal((AuthType.Bearer, "User operations"), (col.Folders[0].Auth.Type, col.Folders[0].Description)); // collection auth moved down
        var list = col.Folders[0].Requests.Single(r => r.Name == "List users");
        Assert.Equal((_list.Url, "limit"), (list.Url, list.DisabledParams!.Single().Key));
        Assert.Equal(["X-Trace", "X-Off"], list.Headers.Select(h => h.Key));
        var get = col.Folders[0].Requests.Single(r => r.Name == "Get user");
        Assert.Equal((AuthType.Basic, "ann", Password), (get.Auth.Type, get.Auth.Get(AuthKeys.Username), get.Auth.Get(AuthKeys.Password)));
        var create = col.Folders[0].Requests.Single(r => r.Name == "Create user");
        Assert.Equal(("POST", BodyMode.Json, _create.Body.Raw), (create.Method, create.Body.Mode, create.Body.Raw));
        var live = col.Requests.Single(r => r.Kind == RequestKind.WebSocket);
        Assert.Equal((_live.Url, "hello"), (live.Url, live.WebSocket!.Messages.Single()));
        var greet = col.Requests.Single(r => r.Kind == RequestKind.Grpc);
        Assert.Equal((_greet.Url, "greet.Greeter", "SayHello"), (greet.Url, greet.Grpc!.Service, greet.Grpc.Method));

        var env = Assert.Single(result.Environments);
        Assert.Equal("Prod", env.Name);
        Assert.True(env.Variables.Single(v => v.Key == "apiKey").Secret);
        Assert.Equal(EnvSecret, result.Secrets[env.Id]["apiKey"]);
    }

    [Fact]
    public void OpenApi_has_servers_paths_parameters_tags_and_security()
    {
        var file = Single(Options(ExportFormat.OpenApi, _shop.Id));
        Assert.Equal("Shop.openapi.json", file.Name);
        var doc = JsonNode.Parse(file.Content)!;
        Assert.Equal("3.1.0", (string?)doc["openapi"]);
        var server = doc["servers"]![0]!;
        Assert.Equal(("{baseUrl}", "https://api.shop.test"), ((string?)server["url"], (string?)server["variables"]!["baseUrl"]!["default"]));

        var paths = doc["paths"]!.AsObject();
        Assert.Equal(["/users", "/users/{id}", "/purge"], paths.Select(p => p.Key)); // WebSocket and gRPC skipped
        Assert.Equal(["get", "post"], paths["/users"]!.AsObject().Select(m => m.Key));
        var list = paths["/users"]!["get"]!;
        Assert.Equal(["Users"], list["tags"]!.AsArray().Select(t => (string?)t));
        Assert.Equal([("page", "query", true), ("limit", "query", false), ("X-Trace", "header", true), ("X-Off", "header", false)],
            list["parameters"]!.AsArray().Select(p => ((string?)p!["name"], (string?)p["in"], (bool)p["required"]!)));
        Assert.Equal("bearerAuth", list["security"]![0]!.AsObject().Single().Key);
        Assert.Equal("path", (string?)paths["/users/{id}"]!["get"]!["parameters"]![0]!["in"]);
        var post = paths["/users"]!["post"]!;
        Assert.Equal("{{name}}", (string?)post["requestBody"]!["content"]!["application/json"]!["example"]!["name"]);
        Assert.Equal(1, (int?)post["responses"]!["201"]!["content"]!["application/json"]!["example"]!["id"]);
        Assert.Equal(["bearerAuth", "basicAuth", "apiKey_X_Key"], doc["components"]!["securitySchemes"]!.AsObject().Select(s => s.Key));
        Assert.Equal(["Users", "Admin"], doc["tags"]!.AsArray().Select(t => (string?)t!["name"]));
    }

    [Fact]
    public void Har_has_one_entry_per_http_request()
    {
        var file = Single(Options(ExportFormat.Har, _shop.Id));
        Assert.Equal("Shop.har", file.Name);
        var log = JsonNode.Parse(file.Content)!["log"]!;
        Assert.Equal("1.2", (string?)log["version"]);
        var entries = log["entries"]!.AsArray();
        Assert.Equal(["{{baseUrl}}/users?page=1", "{{baseUrl}}/users/{{id}}", "{{baseUrl}}/users", "{{baseUrl}}/purge"],
            entries.Select(e => (string?)e!["request"]!["url"]));
        var list = entries[0]!["request"]!;
        Assert.Equal([("page", "1")], list["queryString"]!.AsArray().Select(q => ((string?)q!["name"], (string?)q["value"])));
        Assert.DoesNotContain(list["headers"]!.AsArray(), h => (string?)h!["name"] == "X-Off");
        Assert.Equal("application/json", (string?)entries[2]!["request"]!["postData"]!["mimeType"]);
        Assert.Equal(0, (int?)entries[0]!["response"]!["status"]);
    }

    [Fact]
    public void Http_file_has_named_requests_and_an_environment_file()
    {
        var files = Exporter.Export(_ws, new(ExportFormat.Http, new HashSet<Guid> { _users.Id }, [_prod]));
        Assert.Equal(["Shop.http", "http-client.env.json"], files.Select(f => f.Name));
        var http = files[0].Content;
        Assert.Contains("@baseUrl = https://api.shop.test\n", http, StringComparison.Ordinal);
        Assert.Contains("### List users\n# Shop / Users\n# @name List_users\nGET {{baseUrl}}/users?page=1\n", http, StringComparison.Ordinal);
        Assert.Contains("Authorization: Basic ann \n", http, StringComparison.Ordinal); // password left out
        Assert.Contains("POST {{baseUrl}}/users\nContent-Type: application/json\n", http, StringComparison.Ordinal);
        Assert.DoesNotContain("X-Off", http, StringComparison.Ordinal);
        var env = JsonNode.Parse(files[1].Content)!;
        Assert.Equal(("https://prod.shop.test", ""), ((string?)env["Prod"]!["baseUrl"], (string?)env["Prod"]!["apiKey"]));
    }

    [Fact]
    public void Curl_script_has_one_command_per_http_request()
    {
        var file = Single(Options(ExportFormat.Curl, _shop.Id, _other.Id));
        Assert.Equal("Workspace.sh", file.Name);
        Assert.StartsWith("#!/usr/bin/env bash\n", file.Content, StringComparison.Ordinal);
        Assert.Contains("# ==== Shop / Admin ====", file.Content, StringComparison.Ordinal);
        Assert.Equal(5, file.Content.Split("\ncurl ").Length - 1);
        Assert.Contains("curl 'https://other.test/ping'", file.Content, StringComparison.Ordinal);
    }
}
