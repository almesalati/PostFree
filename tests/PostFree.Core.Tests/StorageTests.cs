using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

public sealed class StorageTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Tree_round_trips_through_disk_including_rename_and_move()
    {
        var ws = WorkspaceStore.Create(_root, "Test");
        var store = new WorkspaceStore(_root);
        var col = store.CreateCollection(ws, "Users: API");
        col.Variables.Add(new KeyValue { Key = "base", Value = "http://x" });
        store.Save(col);
        var admin = store.CreateFolder(col, "Admin");
        var get = store.CreateRequest(col, "Get user");
        get.Url = "{{base}}/users/1";
        store.Save(get);
        store.CreateRequest(admin, "Delete user");
        store.Rename(admin, "Admins");
        store.Move(get, admin);

        var loaded = store.Load();
        var lc = Assert.Single(loaded.Collections);
        Assert.Equal("Users: API", lc.Name);
        Assert.Equal("Users_ API", Path.GetFileName(lc.Path));
        var la = Assert.Single(lc.Folders);
        Assert.Equal("Admins", la.Name);
        Assert.Equal(["Delete user", "Get user"], la.Requests.Select(r => r.Name));
        Assert.Same(la, la.Requests[1].Parent);
        Assert.Throws<InvalidOperationException>(() => store.Move(la, la));
    }

    /// <summary>The on-disk format, spelled out without the source-generated context: the bytes must not drift.</summary>
    static readonly JsonSerializerOptions Reference = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        NewLine = "\n",
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    [Fact]
    public void Environments_sit_in_folders_that_move_and_go_when_empty()
    {
        var ws = WorkspaceStore.Create(_root, "Test");
        var store = new WorkspaceStore(_root);
        var eu = store.CreateEnvironment(ws, "Frankfurt", @"staging\eu ");
        store.CreateEnvironment(ws, "Local");
        store.CreateEnvironment(ws, "Shared", "staging");
        var envDir = Path.Combine(_root, "environments");

        Assert.Equal(Path.Combine(envDir, "staging", "eu", "Frankfurt" + WorkspaceStore.EnvExt), eu.Path);
        Assert.DoesNotContain("staging", File.ReadAllText(eu.Path)); // the folder is the file's place, not a field
        var loaded = store.Load();
        Assert.Equal(["Local", "staging / Shared", "staging / eu / Frankfurt"], loaded.Environments.Select(e => e.Display));
        Assert.Equal("staging/eu", store.EnvironmentFolderOf(eu.Path));

        // A move to the top leaves staging/eu empty: it goes; deleting the last one in staging removes staging too.
        store.MoveEnvironment(eu, "");
        Assert.Equal((Path.Combine(envDir, "Frankfurt" + WorkspaceStore.EnvExt), ""), (eu.Path, eu.Folder));
        Assert.False(Directory.Exists(Path.Combine(envDir, "staging", "eu")));
        store.Delete(ws, ws.Environments.Single(e => e.Name == "Shared"));
        Assert.False(Directory.Exists(Path.Combine(envDir, "staging")));
        Assert.True(Directory.Exists(envDir));
        Assert.Throws<ArgumentException>(() => store.CreateEnvironment(ws, "x", "../outside"));
    }

    [Fact]
    public void Folder_variables_are_inherited_under_an_environments_own_and_move_with_the_folder()
    {
        var ws = WorkspaceStore.Create(_root, "Test");
        var store = new WorkspaceStore(_root);
        var fra = store.CreateEnvironment(ws, "Frankfurt", "regions/eu");
        fra.Variables.Add(new EnvVariable { Key = "region", Value = "eu-central" });
        store.Save(fra);
        store.SaveFolderVariables(ws, "regions", [new() { Key = "baseUrl", Value = "https://api" }, new() { Key = "region", Value = "any" }]);
        store.SaveFolderVariables(ws, "regions/eu", [new() { Key = "baseUrl", Value = "https://eu.api" }, new() { Key = "off", Value = "x", Enabled = false }]);

        var file = Path.Combine(_root, "environments", "regions", WorkspaceStore.EnvFolderFile);
        Assert.Equal("{\n  \"variables\": [\n    {\n      \"key\": \"baseUrl\",\n      \"value\": \"https://api\",\n      \"secret\": false,\n      \"enabled\": true\n    },\n"
            + "    {\n      \"key\": \"region\",\n      \"value\": \"any\",\n      \"secret\": false,\n      \"enabled\": true\n    }\n  ]\n}\n", File.ReadAllText(file));
        var loaded = store.Load();
        Assert.Equal(["Frankfurt"], loaded.Environments.Select(e => e.Name)); // the variables file is no environment
        var env = loaded.Environments.Single();
        var vars = new VariableContext();
        vars.AddEnvironment(env, null);
        Assert.Equal(("https://eu.api", "eu-central"), (vars.Environment["baseUrl"], vars.Environment["region"])); // inner folder, then its own, win
        Assert.False(vars.Environment.ContainsKey("off"));

        // A renamed folder takes its variables along; none left deletes the file.
        store.MoveFolderVariables(loaded, "regions", "zones");
        Assert.True(File.Exists(Path.Combine(_root, "environments", "zones", "eu", WorkspaceStore.EnvFolderFile)));
        store.SaveFolderVariables(loaded, "zones", []);
        Assert.False(File.Exists(Path.Combine(_root, "environments", "zones", WorkspaceStore.EnvFolderFile)));
        Assert.Throws<ArgumentException>(() => store.SaveFolderVariables(loaded, "", []));
    }

    [Fact]
    public void On_disk_json_is_pinned_and_uses_lf_line_endings()
    {
        var store = new WorkspaceStore(_root);
        var ws = WorkspaceStore.Create(_root, "Wörkspace <&>");
        ws.Info.Globals.Add(new KeyValue { Key = "g", Value = "\"quoted\" é", Enabled = false, Description = "d" });
        store.SaveInfo(ws.Info);
        var col = store.CreateCollection(ws, "C");
        col.Description = "desc";
        col.Auth = new AuthConfig { Type = AuthType.OAuth2, Values = { [AuthKeys.ClientId] = "id", [AuthKeys.Scope] = "a b" } };
        col.Scripts = new ScriptSet { PreRequest = "pf.environment.set('x', 1);\n// ünïcode" };
        col.Variables.Add(new KeyValue { Key = "base", Value = "http://x" });
        store.Save(col);
        var req = store.CreateRequest(col, "R", RequestKind.Grpc);
        req.Headers.Add(new KeyValue { Key = "Accept", Value = "*/*", IsFile = true });
        req.Body = new RequestBody { Mode = BodyMode.FormData, Raw = "{\n  \"a\": 1\n}", Form = [new() { Key = "f", Value = "C:\\file.bin", IsFile = true }] };
        req.Examples.Add(new ResponseExample { Name = "OK", Status = 201, Headers = [new() { Key = "Content-Type", Value = "application/json" }], Body = "{}" });
        req.ResponseSchemas = [new() { Status = "2XX", Schema = JsonSerializer.SerializeToElement(new { type = "object", required = new[] { "id" } }) }];
        req.WebSocket = new WebSocketSettings { Messages = ["hi"], Subprotocols = ["chat"] };
        req.Grpc!.ProtoFiles.Add("a.proto");
        req.Sse = new SseSettings { AutoReconnect = false };
        req.SocketIo = new SocketIoSettings
        {
            Namespace = "/chat", Listeners = [new() { Event = "news", Enabled = false }],
            Emit = new() { Event = "say", Args = [new() { Value = "hi", Json = false }], Ack = true },
        };
        req.Mqtt = new MqttSettings
        {
            Version = MqttVersion.V311, ClientId = "c1", KeepAliveSeconds = 30, AutoReconnect = true,
            Subscriptions = [new() { Topic = "a/#", Qos = 1 }, new() { Topic = "b/+", Enabled = false }],
            Publish = new() { Topic = "a/1", Payload = "{}", Qos = 2, Retain = true, ContentType = "application/json", UserProperties = [new() { Key = "k", Value = "v" }] },
            Will = new() { Topic = "a/will", Payload = "gone" },
        };
        store.Save(req);
        var env = store.CreateEnvironment(ws, "Dev");
        env.Variables.Add(new EnvVariable { Key = "k", Value = "v", Secret = true });
        store.Save(env);
        var monitor = store.CreateMonitor(ws, "M", col.Id);
        monitor.FolderId = Guid.NewGuid();
        store.Save(monitor);

        void Pin<T>(string path, T value) =>
            Assert.Equal(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, Reference) + "\n"), File.ReadAllBytes(path));
        Pin(Path.Combine(_root, WorkspaceStore.WorkspaceFile), ws.Info);
        Pin(Path.Combine(col.Path, WorkspaceStore.FolderFile), col);
        Pin(req.Path, req);
        Pin(env.Path, env);
        Pin(monitor.Path, monitor);
        Assert.DoesNotContain((byte)'\r', File.ReadAllBytes(req.Path)); // LF on every OS
        Assert.Contains("\"kind\": \"Grpc\"", File.ReadAllText(req.Path)); // camelCase + string enums
        Assert.DoesNotContain("\"description\"", File.ReadAllText(req.Path)); // nulls omitted
        Assert.Contains("\"sse\": {\n    \"autoReconnect\": false\n  }", File.ReadAllText(req.Path));
        Assert.Equal(RequestKind.Sse, JsonSerializer.Deserialize<RequestItem>("""{"kind":"Sse"}""", WorkspaceStore.Json)!.Kind);
        Assert.Contains("""
              "socketIo": {
                "namespace": "/chat",
                "path": "/socket.io",
                "engineIo": 4,
                "reconnect": true,
                "allEvents": true,
                "listeners": [
                  {
                    "event": "news",
                    "enabled": false
                  }
                ],
                "emit": {
                  "event": "say",
                  "args": [
                    {
                      "value": "hi",
                      "json": false
                    }
                  ],
                  "ack": true
                }
              }
            """.ReplaceLineEndings("\n"), File.ReadAllText(req.Path));
        Assert.Equal(RequestKind.SocketIo, JsonSerializer.Deserialize<RequestItem>("""{"kind":"SocketIo"}""", WorkspaceStore.Json)!.Kind);
        Assert.Contains("\"mqtt\": {\n    \"version\": \"V311\",\n    \"clientId\": \"c1\",", File.ReadAllText(req.Path));
        Assert.Contains("\"subscriptions\": [\n      {\n        \"topic\": \"a/#\",\n        \"qos\": 1,\n        \"enabled\": true\n      },", File.ReadAllText(req.Path));
        Assert.Equal(RequestKind.Mqtt, JsonSerializer.Deserialize<RequestItem>("""{"kind":"Mqtt"}""", WorkspaceStore.Json)!.Kind);

        var loaded = store.Load().Collections.Single().Requests.Single();
        Assert.Equal(JsonSerializer.Serialize(req, Reference), JsonSerializer.Serialize(loaded, Reference));
    }

    [Fact]
    public void Saves_are_atomic_and_skip_unchanged_files()
    {
        var store = new WorkspaceStore(_root);
        var ws = WorkspaceStore.Create(_root, "Test");
        var req = store.CreateRequest(store.CreateCollection(ws, "C"), "R");
        var stamp = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(req.Path, stamp);

        store.Save(req);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(req.Path)); // same bytes: not rewritten

        req.Url = "http://changed";
        store.Save(req);
        Assert.NotEqual(stamp, File.GetLastWriteTimeUtc(req.Path));
        Assert.Equal("http://changed", WorkspaceStore.ReadFile<RequestItem>(req.Path)!.Url);
        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp", SearchOption.AllDirectories));

        File.WriteAllText(req.Path, File.ReadAllText(req.Path), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Assert.Equal("http://changed", WorkspaceStore.ReadFile<RequestItem>(req.Path)!.Url); // hand-edited with a BOM
    }

    [Fact]
    public void Load_reports_a_corrupt_file_as_json_error()
    {
        var store = new WorkspaceStore(_root);
        var ws = WorkspaceStore.Create(_root, "Test");
        var req = store.CreateRequest(store.CreateCollection(ws, "C"), "R");
        File.WriteAllText(req.Path, "{ not json");

        Assert.ThrowsAny<JsonException>(store.Load);
    }

    [Fact]
    public void Variables_resolve_narrowest_scope_first_and_auth_inherits()
    {
        var ws = WorkspaceStore.Create(_root, "Test");
        var store = new WorkspaceStore(_root);
        var col = store.CreateCollection(ws, "C");
        col.Auth = new AuthConfig { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = "{{tok}}" } };
        col.Variables.Add(new KeyValue { Key = "host", Value = "col" });
        var req = store.CreateRequest(store.CreateFolder(col, "F"), "R");
        ws.Info.Globals.Add(new KeyValue { Key = "host", Value = "global" });
        ws.Info.Globals.Add(new KeyValue { Key = "tok", Value = "g-{{host}}" });
        var env = new EnvironmentModel { Variables = { new EnvVariable { Key = "host", Value = "env" } } };

        var vars = VariableContext.For(ws, req, env, new Dictionary<string, string> { ["host"] = "current" });
        Assert.Equal("current/x/{{missing}}", vars.Resolve("{{host}}/x/{{missing}}"));
        Assert.Equal("{current} current {{ }}", vars.Resolve("{{{host}}} {{ host }} {{ }}"));
        const string untouched = "no {{vars}} here";
        Assert.Same(untouched, vars.Resolve(untouched));
        Assert.Equal("g-current", vars.Resolve(req.EffectiveAuth().Get(AuthKeys.Token)));
        Assert.Matches("^[0-9a-f-]{36}$", vars.Resolve("{{$guid}}"));
    }
}
