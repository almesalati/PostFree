using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PostFree.Core.CodeGen;
using PostFree.Core.Import;
using PostFree.Core.Mcp;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Sql;
using PostFree.Core.Storage;
using PostFree.Core.Text;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop;

/// <summary>
/// The app's MCP server (Preferences → MCP server): MCP clients work with the open workspace through the same funnel as the app:
/// they read requests, environments and responses, create requests, collections and environments, send requests and run collections. With full access they also edit and
/// delete, set variables, import and query databases. Plugins can add tools. Every tool touches the view-models in short UI-thread
/// steps; the work is awaited off it.
/// </summary>
// NOTE: a run reports when it ends; progress needs the server's SSE mode. SSE, Socket.IO and MQTT sessions run only in the app.
static partial class Mcp
{
    const int MaxBodyChars = 100_000, MaxIterations = 1000;
    static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The workspace file format, minus its <c>0022</c>-style escapes.</summary>
    static readonly JsonSerializerOptions RequestJson = new(WorkspaceStore.Json) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static McpServer? _server;
    static (int Port, string Token, bool Full, bool Ask, PluginService? Plugins) _running;

    /// <summary>Starts, restarts or stops the server to match the settings (generating the token on first use).
    /// Returns what to show in Preferences: the endpoint, an error, or "Off".</summary>
    public static string Apply(MainViewModel main, AppSettings settings)
    {
        var p = settings.Preferences;
        if (p.McpEnabled && p.McpToken.Length == 0)
        {
            p.McpToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            settings.Save();
        }
        if (_server is not null && p.McpEnabled && _running == (p.McpPort, p.McpToken, p.McpFullAccess, p.McpAskBeforeSend, PluginService.Current)) return $"Listening on {_server.Url}";
        _server?.Dispose();
        _server = null;
        AllowedHosts.Clear();
        AllowedCode.Clear();
        if (!p.McpEnabled) return "Off";
        try
        {
            _server = new McpServer(p.McpPort, p.McpToken, Tools(main, p.McpFullAccess, p.McpAskBeforeSend), instructions: Instructions(p.McpFullAccess, p.McpAskBeforeSend));
            _running = (p.McpPort, p.McpToken, p.McpFullAccess, p.McpAskBeforeSend, PluginService.Current);
            return $"Listening on {_server.Url}";
        }
        catch (HttpListenerException ex)
        {
            return $"Could not listen on port {p.McpPort}: {ex.Message}";
        }
    }

    public static void Stop()
    {
        _server?.Dispose();
        _server = null;
    }

    /// <summary>The clients Preferences has a ready command or config entry for: where it is pasted, and the text for a URL and token.</summary>
    public static readonly IReadOnlyList<McpClientSetup> Clients =
    [
        new("Claude Code", "Run it in a terminal. It applies to all your projects.",
            (url, token) => $"claude mcp add --transport http --scope user postfree {url} --header \"Authorization: Bearer {token}\""),
        new("Codex", "Add it to ~/.codex/config.toml.",
            (url, token) => $"[mcp_servers.postfree]\nurl = \"{url}\"\nhttp_headers = {{ \"Authorization\" = \"Bearer {token}\" }}"),
        new("Gemini CLI", "Run it in a terminal. It applies to all your projects.",
            (url, token) => $"gemini mcp add --transport http --scope user --header \"Authorization: Bearer {token}\" postfree {url}"),
        new("opencode", "Run it in a terminal. It applies to all your projects.",
            (url, token) => $"opencode mcp add --global postfree --url {url} --header \"Authorization=Bearer {token}\""),
        new("Other (JSON)", "Add it to the client's config file, for example mcp.json.", ClientConfig),
    ];

    /// <summary>The <c>mcpServers</c> entry most MCP clients accept in their config file.</summary>
    static string ClientConfig(string url, string token) => new JsonObject
    {
        ["mcpServers"] = new JsonObject
        {
            ["postfree"] = new JsonObject
            {
                ["type"] = "http",
                ["url"] = url,
                ["headers"] = new JsonObject { ["Authorization"] = $"Bearer {token}" },
            },
        },
    }.ToJsonString(new JsonSerializerOptions(McpServer.Json) { WriteIndented = true, NewLine = "\n" });

    internal static IReadOnlyList<McpTool> Tools(MainViewModel main, bool fullAccess, bool askFirst = false)
    {
        List<McpTool> tools = [.. BaseTools(main, fullAccess, askFirst)];
        if (fullAccess) tools.AddRange(FullAccessTools(main, askFirst));
        if (PluginService.Current is { } plugins)
            foreach (var tool in plugins.McpTools)
            {
                var name = tool.Name;
                while (tools.Any(t => t.Name == name)) name += "_"; // two plugins, or a plugin and the app, can arrive at one name
                var schema = tool.InputSchema is { } s ? JsonObject.Create(s)! : Schema();
                tools.Add(new(name, tool.Description, schema, (a, c) => plugins.CallMcpToolAsync(tool, a, c.Token)));
            }
        return [.. tools.Select(t => t with { Call = (a, c) => HidingSecretsAsync(main, t.Call, a, c) })];
    }

    static readonly (string, string, string, bool) Filter = ("filter", "string", "JSONPath into a JSON body, e.g. $.items[0:5].id; only what matches is returned", false);
    static readonly (string, string, string, bool) Environment = ("environment", "string", "Environment name or id; default the active one", false);

    static McpTool[] BaseTools(MainViewModel main, bool fullAccess, bool askFirst) =>
    [
        new("get_workspace",
            "Describes the workspace open in PostFree: its name, collections, active environment, the request the user is looking at, database connections, and whether edits are allowed.",
            Schema(), (_, _) => OnUi(() => Describe(Workspace(main), fullAccess, askFirst))) { ReadOnly = true },
        new("list_requests",
            "Lists the open PostFree workspace's collections, folders and requests, one per line: id, method (or kind), path, URL. " +
            "Folder ids are the parents for create_request.",
            Schema(("query", "string", "Only lines containing this text (case-insensitive)", false)),
            (a, _) => OnUi(() => ListRequests(Workspace(main), Str(a, "query")))) { ReadOnly = true },
        new("get_request",
            "Returns a saved request, folder or collection as JSON. Requests: method, URL, params, headers, body, auth, scripts, settings. Folders and collections: auth, scripts, variables.",
            Schema(("id", "string", "Id from list_requests", true)),
            (a, _) => OnUi(() => ToJson(FindItem(Workspace(main), a, "id")))) { ReadOnly = true },
        new("list_environments",
            "Lists the workspace's environments and their variables (current values; secret values are hidden). The active one is marked.",
            Schema(),
            (_, _) => OnUi(() => ListEnvironments(Workspace(main)))) { ReadOnly = true },
        new("get_response",
            "Returns an earlier response of a request from PostFree's local history, without sending anything: status, headers and body, and a list of the others kept.",
            Schema(("id", "string", "Request id from list_requests", true),
                ("index", "integer", "0 is the newest (default), 1 the one before it, …", false), Filter),
            (a, _) => GetResponseAsync(main, a)) { ReadOnly = true },
        new("generate_code",
            "Generates client code for a saved request. {{variables}} stay as they are.",
            Schema(("id", "string", "Request id from list_requests", true),
                ("language", "string", "One of: " + string.Join(", ", Enum.GetNames<CodeTarget>()), true)),
            (a, _) => OnUi(() => Enum.TryParse<CodeTarget>(Str(a, "language"), ignoreCase: true, out var target) && Enum.IsDefined(target)
                ? CodeGenerator.Generate(FindRequest(Workspace(main), a), null, target)
                : throw new McpToolException("language must be one of: " + string.Join(", ", Enum.GetNames<CodeTarget>())))) { ReadOnly = true },
        new("send_request",
            "Sends an HTTP or GraphQL request as the Send button does (pre-request and test scripts run, variables resolve) and " +
            "returns status, time, headers, test results, console output and the body. Opens the request in PostFree. " +
            "Sends the tab's unsaved edits if it has any.",
            Schema(("id", "string", "Request id from list_requests", true), Environment, Filter),
            (a, c) => SendAsync(main, a, askFirst, c)),
        new("http_request",
            "Sends a one-off HTTP request without saving it, with the app's proxy, certificates and cookies. {{variables}} resolve from the environment and globals.",
            Schema([.. RequestFields, Environment, Filter]),
            (a, c) => SendOnceAsync(main, a, fullAccess, askFirst, c)),
        new("run_collection",
            "Runs every HTTP and GraphQL request of a collection or folder in order, with their scripts, and returns each result with its failed tests. Answers when the run ends.",
            Schema(("id", "string", "Collection or folder id from list_requests", true), Environment,
                ("iterations", "integer", $"How many times, at most {MaxIterations}; default one per data row, or 1", false),
                ("data", "array", "One object per iteration: its values are the iteration's {{variables}}", false),
                ("stopOnError", "boolean", "Stop at the first request that fails to send or whose script fails", false)),
            (a, c) => RunCollectionAsync(main, a, askFirst, c)),
        new("create_request",
            "Creates a request in a collection or folder, saves it and opens it in PostFree. Returns its id. Auth is inherited from the folder or collection unless set.",
            Schema([("parentId", "string", "Collection or folder id from list_requests", true), ("name", "string", "Request name", true), .. RequestFields,
                ("description", "string", "Notes, Markdown", false), ("kind", "string", "One of: " + string.Join(", ", Enum.GetNames<RequestKind>()) + "; default Http", false),
                ("open", "boolean", "false: don't open it in a tab; use it when creating several", false)]),
            (a, _) => CreateAsync(main, a, fullAccess)),
        new("create_folder",
            "Creates a folder, or a collection when parentId is left out. Returns its id.",
            Schema([("name", "string", "Its name", true), ("parentId", "string", "Collection or folder id from list_requests", false), .. FolderFields]),
            (a, _) => CreateFolderAsync(main, a, fullAccess, collection: false)),
        new("create_collection",
            "Creates a collection. Its auth and variables apply to every request in it. Returns its id, the parentId for create_request and create_folder.",
            Schema([("name", "string", "Its name", true), .. FolderFields]),
            (a, _) => CreateFolderAsync(main, a, fullAccess, collection: true)),
        new("duplicate_item",
            "Copies a request, folder or collection next to the original. Returns the copy's id.",
            Schema(("id", "string", "Id from list_requests", true)),
            (a, _) => DuplicateAsync(main, a)),
        .. EnvironmentTools(main),
        .. AppTools(main, askFirst),
        .. ResponseTools(main, askFirst),
        .. SessionTools(main, askFirst),
    ];

    static readonly (string, string, string, bool)[] FolderFields =
    [
        ("description", "string", "Notes, Markdown", false), ("auth", "object", AuthHelp, false),
        ("variables", "object", "Collection variables, name → value. They are shared through git: secrets belong in an environment", false),
        ("scripts", "object", "Run around every request in it, as in create_request; needs full access", false),
    ];

    static McpTool[] FullAccessTools(MainViewModel main, bool askFirst) =>
    [
        new("update_item",
            "Edits a saved request, folder or collection with a JSON Merge Patch over what get_request returns: only what you name changes, null clears a field, and a list is replaced whole. " +
            """Examples: {"name":"Get user"}, {"url":"{{baseUrl}}/users/1"}, {"headers":[{"key":"Accept","value":"application/json"}]}, """ +
            """{"body":{"mode":"Json","raw":"{\"a\":1}"}}, {"auth":{"type":"Bearer","values":{"token":"{{token}}"}}}, """ +
            """{"scripts":{"test":"pf.test('ok', () => pf.response.to.have.status(200));"}}. """ +
            "Refused while the item has unsaved edits in PostFree.",
            Schema(("id", "string", "Id from list_requests", true), ("patch", "object", "The merge patch", true)),
            (a, _) => UpdateAsync(main, a)) { Destructive = true },
        new("move_item",
            "Moves requests or folders into another folder or collection, or in front of a sibling to order them.",
            Schema(("id", "string", "Id of what to move", false), ("ids", "array", "Instead of id: several, in the order they should have", false), ("parentId", "string", "The folder or collection to move it into", false),
                ("beforeId", "string", "Instead of parentId: the item of the same kind to put it in front of", false)),
            (a, _) => MoveAsync(main, a)) { Destructive = true },
        .. EnvironmentEditTools(main, askFirst),
        .. AppEditTools(main, askFirst),
        new("delete_item",
            "Deletes requests, folders or collections and everything in them.",
            Schema(("id", "string", "Id from list_requests", false), ("ids", "array", "Instead of id: several", false)),
            (a, c) => DeleteAsync(main, a, askFirst, c)) { Destructive = true },
        new("set_variable",
            "Sets a variable, adding it if needed. The value is written to the workspace's shared files unless it is secret; a secret stays on this computer and can only be in an environment. " +
            "The user is asked before the value of an existing secret is replaced.",
            Schema(("name", "string", "Variable name, without braces", true), ("value", "string", "Its value", true),
                ("scope", "string", "environment (default), collection or globals", false),
                ("id", "string", "For the collection scope: the collection's id, or that of anything in it", false),
                Environment, ("secret", "boolean", "Keep the value out of the shared files; default true when the name looks like a secret's", false)),
            (a, c) => SetVariableAsync(main, a, c)) { Destructive = true },
        new("import_collection",
            "Imports the text of a Postman or Insomnia export, an OpenAPI or Swagger document (JSON or YAML), or a cURL command as new collections and environments.",
            Schema(("content", "string", "The text", true), ("name", "string", "Collection name for formats without one", false)),
            (a, _) => ImportAsync(main, a)),
        .. SqlTools(main),
    ];

    static readonly (string, string, string, bool)[] RequestFields =
    [
        ("method", "string", "HTTP method; default GET", false),
        ("url", "string", "URL; {{variables}} and :name path segments allowed", true),
        ("params", "object", "Query parameters, name → value; added to the URL", false),
        ("pathVariables", "object", "Values of the URL's :name segments, name → value", false),
        ("headers", "object", "Header name → value", false),
        ("body", "string|object", "Text (JSON is sent as application/json), or an object with a mode: " +
            """{"mode":"Json|Raw","raw":"…","contentType":"…"}, {"mode":"FormUrlEncoded|FormData","form":[{"key":"a","value":"b"}]}, {"mode":"GraphQL","raw":"query…","graphQLVariables":"{}"}. """ +
            """With full access also files: a form row with "isFile":true and a path as its value, or {"mode":"Binary","filePath":"…"}""", false),
        ("auth", "object", AuthHelp, false),
        ("settings", "object", """{"timeoutMs":0,"followRedirects":true,"maxRedirects":10,"validateCertificates":true,"httpVersion":"Default|1.1|2|3"}; leave out what should follow the app""", false),
        ("scripts", "object", """{"preRequest":"…","test":"pf.test('ok', () => pf.response.to.have.status(200));"}; needs full access""", false),
    ];

    const string AuthHelp = """{"type":"Bearer","values":{"token":"{{token}}"}}. Types and values: Inherit, None, Basic/Digest/Ntlm (username, password, domain), """ +
        "Bearer (token), ApiKey (key, value, in: header or query), OAuth2 (grantType: client_credentials, authorization_code or password; tokenUrl, authUrl, clientId, clientSecret, scope, redirectUri, username, password)";

    // ---- Tools ----

    static string ListRequests(WorkspaceViewModel ws, string? query)
    {
        var sb = new StringBuilder();
        void Line(string line)
        {
            if (string.IsNullOrEmpty(query) || line.Contains(query, StringComparison.OrdinalIgnoreCase)) sb.AppendLine(line);
        }
        void Walk(Folder f, string path)
        {
            Line($"{f.Id}  {(f.Parent is null ? "collection" : "folder")}  {path}");
            foreach (var r in f.Requests)
                Line($"{r.Id}  {(r.Kind == RequestKind.Http ? r.Method : r.Kind.ToString())}  {path}/{r.Name}  {r.Url}");
            foreach (var sub in f.Folders) Walk(sub, $"{path}/{sub.Name}");
        }
        foreach (var c in ws.Workspace.Collections) Walk(c, c.Name);
        return sb.Length > 0 ? sb.ToString() : query is null ? "The workspace has no collections." : "Nothing matches.";
    }

    static string ListEnvironments(WorkspaceViewModel ws)
    {
        var sb = new StringBuilder();
        foreach (var env in ws.Workspace.Environments)
        {
            sb.Append(env.Display).Append("  ").Append(env.Id).Append(ws.CollectionNameOf(env) is { Length: > 0 } only ? $"  (only for {only})" : "")
                .AppendLine(env == ws.ActiveEnvironment ? "  (active)" : "");
            var current = ws.State.CurrentValues(env.Id);
            foreach (var v in env.Variables)
                sb.Append("  ").Append(v.Key).Append(" = ")
                    .Append(v.Secret ? "<secret>" : current.GetValueOrDefault(v.Key) ?? v.Value)
                    .AppendLine(v.Enabled ? "" : "  (disabled)");
        }
        return sb.Length > 0 ? sb.ToString() : "The workspace has no environments.";
    }

    static async Task<string> SendAsync(MainViewModel main, JsonElement a, bool askFirst, McpCall call)
    {
        if (askFirst)
            await AskToSendAsync(call, "Send this request?", () =>
            {
                var ws = Workspace(main);
                var saved = FindRequest(ws, a);
                // What would be sent: the open tab's unsaved edits, else the file.
                var tab = ws.Tabs.OfType<RequestTabViewModel>().FirstOrDefault(t => t.ItemModel.Id == saved.Id);
                return ShownRequest(ws, tab?.BuildRequest() ?? saved, saved, FindEnvironment(ws, a, saved.Collection));
            }).ConfigureAwait(false);
        var run = await OnUi(() =>
        {
            var ws = Workspace(main);
            var request = FindRequest(ws, a);
            if (request.Kind is not (RequestKind.Http or RequestKind.GraphQL))
                throw new McpToolException(request.Kind switch
                {
                    RequestKind.Grpc => "That is a gRPC request; use call_grpc.",
                    RequestKind.WebSocket => "That is a WebSocket request; use send_websocket.",
                    _ => "Only HTTP and GraphQL requests can be sent here; this kind of session runs in the app.",
                });
            var env = FindEnvironment(ws, a, request.Collection);
            ws.Open(request);
            return ((RequestTabViewModel)ws.SelectedTab!).SendCoreAsync(env == ws.ActiveEnvironment ? null : env);
        }).ConfigureAwait(false);
        return Format(await run.ConfigureAwait(false) ?? throw new McpToolException("This request is already being sent."), Str(a, "filter"));
    }

    static async Task<string> SendOnceAsync(MainViewModel main, JsonElement a, bool fullAccess, bool askFirst, McpCall call)
    {
        var request = ReadRequest(a, fullAccess, saved: false);
        Folder? scope = null; // one for both looks: each has its own id
        if (askFirst)
            await AskToSendAsync(call, "Send this request?", () =>
            {
                var ws = Workspace(main);
                var env = FindEnvironment(ws, a, null);
                return ShownRequest(ws, request, scope ??= ws.NoCollection(env), env);
            }).ConfigureAwait(false);
        var result = await Start(() =>
        {
            var ws = Workspace(main);
            return ws.SendDetachedAsync(request, FindEnvironment(ws, a, null), call.Token);
        }).ConfigureAwait(false);
        return Format(result, Str(a, "filter"));
    }

    static async Task<string> RunCollectionAsync(MainViewModel main, JsonElement a, bool askFirst, McpCall call)
    {
        List<Dictionary<string, string>>? data = null;
        if (Prop(a, "data", JsonValueKind.Array) is { } rows)
        {
            if (rows.EnumerateArray().Any(row => row.ValueKind != JsonValueKind.Object)) throw new McpToolException("data must be a list of objects.");
            data = CollectionRunner.ParseJsonData(rows.GetRawText());
        }
        var iterations = Int(a, "iterations") ?? 0;
        if (iterations is < 0 or > MaxIterations || data?.Count > MaxIterations) throw new McpToolException($"At most {MaxIterations} iterations.");
        var options = new CollectionRunOptions(iterations, data, StopOnError: Prop(a, "stopOnError", JsonValueKind.True) is not null);
        if (askFirst)
            await AskToSendAsync(call, "Run these requests?", () =>
            {
                var ws = Workspace(main);
                var folder = FindItem(ws, a, "id") as Folder ?? throw new McpToolException("That is a request; use send_request.");
                return ShownRun(ws, folder, FindEnvironment(ws, a, folder.Collection), Math.Max(1, iterations > 0 ? iterations : data?.Count ?? 1), data);
            }).ConfigureAwait(false);
        var run = await Start(() =>
        {
            var ws = Workspace(main);
            var folder = FindItem(ws, a, "id") as Folder ?? throw new McpToolException("That is a request; use send_request.");
            return ws.RunFolderAsync(folder, FindEnvironment(ws, a, folder.Collection), options, call.Token);
        }).ConfigureAwait(false);

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"{run.Results.Count} requests in {(int)run.Duration.TotalMilliseconds} ms. Tests: {run.PassedTests}/{run.TotalTests} passed. Errors: {run.Errors}.");
        foreach (var r in run.Results)
        {
            if (sb.Length > MaxBodyChars)
            {
                sb.AppendLine("… (truncated)");
                break;
            }
            sb.Append(r.Iteration + 1).Append(". ").Append(r.Request.Id).Append("  ").Append(r.Request.Method).Append(' ').Append(r.Request.Name).Append("  ")
                .AppendLine(r.Response is { } res ? $"{res.StatusCode} {res.ReasonPhrase}  {(int)res.Elapsed.TotalMilliseconds} ms" : "no response");
            foreach (var t in r.Tests.Where(t => !t.Passed)) sb.Append("    FAIL ").Append(t.Name).Append(": ").AppendLine(t.Error);
            if (r.Error is { } error) sb.Append("    ").AppendLine(error);
        }
        return sb.ToString();
    }

    static async Task<string> GetResponseAsync(MainViewModel main, JsonElement a)
    {
        var (root, id) = await OnUi(() =>
        {
            var ws = Workspace(main);
            return (ws.Workspace.Root, FindRequest(ws, a).Id);
        }).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var history = new ResponseHistory(root);
            var entries = history.List(id);
            if (entries.Count == 0) throw new McpToolException("No responses are kept for this request. Send it first.");
            var index = Int(a, "index") ?? 0;
            if (index < 0 || index >= entries.Count) throw new McpToolException($"index must be from 0 to {entries.Count - 1}.");
            var entry = history.Load(id, entries[index]) ?? throw new McpToolException("That response is no longer there.");
            var sb = new StringBuilder("Kept responses:\n");
            for (var i = 0; i < entries.Count; i++)
                sb.AppendLine(CultureInfo.InvariantCulture, $"{(i == index ? "> " : "  ")}{i}  {entries[i].At:u}  {entries[i].Method} {entries[i].Url}  {entries[i].Status} {entries[i].Reason}  {entries[i].Size} bytes");
            sb.AppendLine();
            AppendResponse(sb, entry.ToResponse(), Str(a, "filter"));
            if (entry.BodyTruncated) sb.Append("\n(The history keeps only the first ").Append(ResponseHistory.MaxBodyBytes / 1024).Append(" KB of a body.)");
            return sb.ToString();
        }).ConfigureAwait(false);
    }

    static async Task<string> CreateFolderAsync(MainViewModel main, JsonElement a, bool fullAccess, bool collection)
    {
        var name = Required(a, "name");
        var patch = Fields(a, fullAccess, "description", "auth", "scripts");
        if (Prop(a, "variables", JsonValueKind.Object) is { } variables)
        {
            if (!collection && Str(a, "parentId") is { Length: > 0 }) throw new McpToolException("Only a collection has variables; leave out parentId, or set them on the collection.");
            foreach (var v in variables.EnumerateObject()) RefuseSharedSecret(VariableName(v.Name), Text(v.Value));
            patch["variables"] = Rows(variables);
        }
        RefuseLiteralSecrets(patch);
        var fields = WorkspaceViewModel.Patched(new Folder(), patch);
        var folder = await StartQuietly(() =>
        {
            var ws = Workspace(main);
            var parent = !collection && Str(a, "parentId") is { Length: > 0 } ? FindFolder(ws, a) : null;
            return ws.CreateAsync(parent, parent is null ? "Add collection" : $"Add folder to {parent.Name}", (w, p) =>
            {
                var f = p is null ? ws.Store.CreateCollection(w, name) : ws.Store.CreateFolder(p, name);
                (f.Description, f.Auth, f.Scripts, f.Variables) = (fields.Description, fields.Auth, fields.Scripts, fields.Variables);
                ws.Store.Save(f);
                return f;
            }, rename: false);
        }).ConfigureAwait(false) ?? throw new McpToolException("The folder could not be written (see PostFree).");
        return $"Created {folder.Id}  {folder.Name}";
    }

    static async Task<string> UpdateAsync(MainViewModel main, JsonElement a)
    {
        var patch = Prop(a, "patch", JsonValueKind.Object) is { } p ? JsonObject.Create(p)! : throw new McpToolException("patch must be an object.");
        return await StartQuietly(async () =>
        {
            var ws = Workspace(main);
            var item = FindItem(ws, a, "id");
            RefuseLiteralSecrets(patch);
            await ws.PatchAsync(item, patch);
            return "Saved. It is now:\n" + ToJson(item);
        }).ConfigureAwait(false);
    }

    static async Task<string> DeleteAsync(MainViewModel main, JsonElement a, bool askFirst, McpCall call)
    {
        string Look() => string.Join('\n', FindItems(Workspace(main), a).Select(i => OneLine(string.Join(" / ", i.Chain().Select(c => c.Name)))
            + (i is Folder f ? $"  ({new Workspace { Root = "", Info = new(), Collections = { f } }.AllItems().OfType<RequestItem>().Count()} requests)" : "")));
        if (askFirst)
        {
            var before = await OnUi(Look).ConfigureAwait(false);
            await AskAsync(call, "Delete this?", before, "Delete").ConfigureAwait(false);
            if (await OnUi(Look).ConfigureAwait(false) != before) throw new McpToolException("It changed while the user was asked. Nothing was deleted.");
        }
        return await StartQuietly(async () =>
        {
            var ws = Workspace(main);
            var items = FindItems(ws, a);
            foreach (var item in items)
            {
                if (ws.FindItem(item.Id) is null) continue; // went with its folder
                await ws.DeleteCoreAsync(item);
                if (ws.FindItem(item.Id) is not null) throw new McpToolException($"{item.Name} could not be deleted.");
            }
            return $"Deleted {string.Join(", ", items.Select(i => i.Name))}";
        }).ConfigureAwait(false);
    }

    static Task<string> SetVariableAsync(MainViewModel main, JsonElement a, McpCall call) => Start(async () =>
    {
        var ws = Workspace(main);
        var (name, value) = (VariableName(Required(a, "name")), Str(a, "value") ?? throw new McpToolException("value is required, as a string."));
        var scope = (Str(a, "scope") ?? "environment").ToLowerInvariant() switch
        {
            "environment" => VariableScope.Environment,
            "collection" => VariableScope.Collection,
            "globals" => VariableScope.Globals,
            _ => throw new McpToolException("scope must be environment, collection or globals."),
        };
        var secret = Prop(a, "secret", JsonValueKind.True) is not null;
        if (secret && scope != VariableScope.Environment) throw new McpToolException("Only an environment can hold a secret.");
        var plain = Prop(a, "secret", JsonValueKind.False) is not null;
        if (scope != VariableScope.Environment && !plain) RefuseSharedSecret(name, value);
        var item = scope == VariableScope.Collection ? FindItem(ws, a, "id") : null;
        EnvironmentModel? env = null;
        if (scope == VariableScope.Environment)
        {
            env = FindEnvironment(ws, a, null) ?? ws.ActiveEnvironment ?? throw new McpToolException("No environment is active. Name one, or use another scope.");
            secret |= !plain && env.Variables.All(v => v.Key != name) && LooksSecret(name, value);
            await AskToReplaceSecretsAsync(call, env, [name]);
        }
        var where = ws.SetVariable(scope, item, name, value, secret, env) ?? throw new McpToolException("It could not be set (see PostFree).");
        return $"Set {name} in {where}{(secret ? " as a secret, kept on this computer only" : "")}";
    });

    static async Task<string> ImportAsync(MainViewModel main, JsonElement a)
    {
        var (content, name) = (Required(a, "content"), Str(a, "name") is { Length: > 0 } n ? n : "Imported");
        var result = await Start(() => Workspace(main).AddImportedAsync(name, (store, scratch) => ImportDetector.Import(store, scratch, content, name + ".txt"))).ConfigureAwait(false);
        var sb = new StringBuilder();
        foreach (var c in result.Collections) sb.Append("Collection ").Append(c.Id).Append("  ").AppendLine(c.Name);
        foreach (var e in result.Environments) sb.Append("Environment ").Append(e.Id).Append("  ").AppendLine(e.Name);
        sb.Append(result.RequestCount).AppendLine(" requests");
        foreach (var w in result.Warnings.Take(50)) sb.Append("Warning: ").AppendLine(w);
        return sb.ToString();
    }

    static string Describe(WorkspaceViewModel ws, bool fullAccess, bool askFirst)
    {
        var sb = new StringBuilder();
        sb.Append("Workspace: ").AppendLine(ws.Name);
        sb.Append("Active environment: ").AppendLine(ws.ActiveEnvironment?.Name ?? "none");
        if (ws.SelectedTab is RequestTabViewModel tab)
            sb.Append("The user has open: ").Append(tab.ItemModel.Id).Append("  ").Append(tab.Method).Append("  ").Append(tab.Title).AppendLine(tab.IsDirty ? "  (unsaved edits)" : "");
        sb.AppendLine("Open tabs:");
        foreach (var t in ws.Tabs) sb.Append("  ").Append(t.Item is TreeItem open ? $"{open.Id}  " : "").Append(t.Title).AppendLine(t.IsDirty ? "  (unsaved edits)" : "");
        sb.AppendLine("Collections:");
        foreach (var c in ws.Workspace.Collections) sb.Append("  ").Append(c.Id).Append("  ").AppendLine(c.Name);
        if (fullAccess)
        {
            sb.AppendLine("Database connections:");
            foreach (var d in ws.Databases.Connections) sb.Append("  ").Append(d.Name).Append("  (").Append(d.Engine).AppendLine(")");
        }
        if (askFirst) sb.AppendLine("The user is asked before each send, sync and delete.");
        if (fullAccess) sb.AppendLine("The user is asked before each execute_sql.");
        sb.Append(fullAccess ? "Access: full." : "Access: read, create, send and run. Editing, moving, deleting, scripts, sending files, importing, setting variables and database queries need Preferences > MCP server > Full access.");
        return sb.ToString();
    }

    static async Task<string> CreateAsync(MainViewModel main, JsonElement a, bool fullAccess)
    {
        var name = Required(a, "name");
        var kind = Str(a, "kind") is not { Length: > 0 } k ? RequestKind.Http
            : Enum.TryParse<RequestKind>(k, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed
            : throw new McpToolException("kind must be one of: " + string.Join(", ", Enum.GetNames<RequestKind>()));
        var fields = ReadRequest(a, fullAccess, saved: true, kind);
        var request = await StartQuietly(() =>
        {
            var ws = Workspace(main);
            var parent = FindFolder(ws, a);
            return ws.CreateAsync(parent, $"Add request to {parent.Name}", (_, p) =>
            {
                var r = ws.Store.CreateRequest(p!, name, kind);
                (fields.WebSocket, fields.Grpc, fields.Sse, fields.SocketIo, fields.Mqtt) = (r.WebSocket, r.Grpc, r.Sse, r.SocketIo, r.Mqtt); // the kind's defaults
                RequestTabViewModel.CopyInto(fields, r);
                ws.Store.Save(r);
                return r;
            }, rename: false);
        }).ConfigureAwait(false) ?? throw new McpToolException("The request could not be written (see PostFree).");
        if (Prop(a, "open", JsonValueKind.False) is null) await Ui.InvokeAsync(() => main.Workspace?.Open(request)).ConfigureAwait(false);
        return $"Created {request.Id}  {request.Method}  {request.Name}";
    }

    /// <summary>The request the <see cref="RequestFields"/> of a call describe. <paramref name="saved"/>: it goes into a shared file.</summary>
    static RequestItem ReadRequest(JsonElement a, bool fullAccess, bool saved, RequestKind kind = RequestKind.Http)
    {
        var graphQL = kind == RequestKind.GraphQL;
        var url = Required(a, "url");
        if (Prop(a, "params", JsonValueKind.Object) is { } query)
            foreach (var p in query.EnumerateObject())
                url += $"{(url.Contains('?') ? '&' : '?')}{Escape(p.Name)}={Escape(Text(p.Value))}";
        var patch = Fields(a, fullAccess, "description", "auth", "settings", "scripts");
        patch["url"] = url;
        patch["method"] = (Str(a, "method") is { Length: > 0 } m ? m : graphQL ? "POST" : "GET").ToUpperInvariant();
        if (Prop(a, "headers", JsonValueKind.Object) is { } h) patch["headers"] = Rows(h);
        if (Prop(a, "pathVariables", JsonValueKind.Object) is { } pathVariables) patch["pathVariables"] = Rows(pathVariables);
        if (Prop(a, "body", JsonValueKind.Object) is { } body)
        {
            if (Str(body, "mode") is null) throw new McpToolException("body needs a mode: " + string.Join(", ", Enum.GetNames<BodyMode>()));
            patch["body"] = JsonObject.Create(body);
        }
        else if (Str(a, "body") is { Length: > 0 } raw)
            patch["body"] = new JsonObject { ["mode"] = (graphQL ? BodyMode.GraphQL : IsJson(raw) ? BodyMode.Json : BodyMode.Raw).ToString(), ["raw"] = raw };
        else if (graphQL) patch["body"] = new JsonObject { ["mode"] = nameof(BodyMode.GraphQL) };
        if (saved) RefuseLiteralSecrets(patch);
        var request = WorkspaceViewModel.Patched(new RequestItem { Name = "MCP request" }, patch);
        // It would let a client read any file on this computer by sending it somewhere.
        if (!fullAccess && (request.Body.FilePath is { Length: > 0 } || request.Body.Form.Any(f => f.IsFile))) throw new McpToolException("Sending files needs full access (Preferences > MCP server).");
        return request;

        // A value with a variable stays as written: escaping would break the braces.
        static string Escape(string text) => text.Contains("{{", StringComparison.Ordinal) ? text : Uri.EscapeDataString(text);
    }

    /// <summary>The named arguments that are given, as a patch in the file format.</summary>
    static JsonObject Fields(JsonElement a, bool fullAccess, params string[] names)
    {
        var patch = new JsonObject();
        foreach (var name in names)
            if (a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null)
            {
                // Scripts can set variables, send requests and query databases.
                if (name == "scripts" && !fullAccess) throw new McpToolException("Scripts need full access (Preferences > MCP server).");
                if (name == "auth" && Str(value, "type") is null) throw new McpToolException("auth needs a type: " + string.Join(", ", Enum.GetNames<AuthType>()));
                patch[name] = JsonNode.Parse(value.GetRawText());
            }
        return patch;
    }

    static JsonArray Rows(JsonElement values) => [.. values.EnumerateObject().Select(p => (JsonNode)new JsonObject { ["key"] = p.Name, ["value"] = Text(p.Value) })];

    /// <summary>A string as it is; a number or boolean as its JSON text.</summary>
    static string Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();

    static string Format(RunResult r, string? filter)
    {
        if (r.Response is not { } res) throw new McpToolException(Failure(r.Error));
        var sb = new StringBuilder();
        if (res.RequestUrl is { } u) sb.Append(r.Request.Method).Append(' ').AppendLine(u);
        if (r.Tests.Count > 0)
        {
            sb.AppendLine().Append("Tests: ").Append(r.Tests.Count(t => t.Passed)).Append('/').Append(r.Tests.Count).AppendLine(" passed");
            foreach (var t in r.Tests) sb.Append(t.Passed ? "  PASS " : "  FAIL ").Append(t.Name).AppendLine(t.Error is null ? "" : $": {t.Error}");
        }
        if (r.Console.Count > 0)
        {
            sb.AppendLine().AppendLine("Console:");
            foreach (var c in r.Console) sb.Append("  ").AppendLine(c);
        }
        if (r.Error is { } e) sb.AppendLine().Append("Script error: ").AppendLine(e);
        if (Core.Http.Diagnosis.ForResponse(res) is { } hint) sb.AppendLine().Append("Hint: ").AppendLine(hint);
        if (sb.Length > 0) sb.AppendLine();
        AppendResponse(sb, res, filter);
        return sb.ToString();
    }

    static void AppendResponse(StringBuilder sb, Core.Http.ResponseData res, string? filter)
    {
        sb.Append(res.StatusCode).Append(' ').Append(res.ReasonPhrase).Append("  ").Append((int)res.Elapsed.TotalMilliseconds)
            .Append(" ms  ").Append(res.Body.Length).AppendLine(" bytes");
        sb.AppendLine().AppendLine("Headers:");
        foreach (var (k, v) in res.Headers) sb.Append("  ").Append(k).Append(": ").AppendLine(v);
        sb.AppendLine().AppendLine(string.IsNullOrEmpty(filter) ? "Body:" : $"Body, {filter}:");
        if (IsBinary(res.ContentType, res.Body)) sb.Append('(').Append(res.Body.Length).Append(" bytes of ").Append(res.ContentType).Append(')');
        else if (string.IsNullOrEmpty(filter)) sb.Append(Cut(res.BodyText));
        else
        {
            // The send has happened, so a bad filter must not hide the response behind an error.
            string shown;
            try { shown = JsonFilter.Apply(res.BodyText, filter); }
            catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException) { shown = $"(filter not applied: {ex.Message})\n{res.BodyText}"; }
            sb.Append(Cut(shown));
        }
    }

    static string Cut(string text) => text.Length > MaxBodyChars ? $"{text.AsSpan(0, MaxBodyChars)}\n… (truncated, {text.Length:N0} characters in all)" : text;

    // ---- Helpers ----

    /// <summary>Runs <paramref name="f"/> on the UI thread; its exceptions (a <see cref="McpToolException"/>) reach the caller.</summary>
    static async Task<T> OnUi<T>(Func<T> f)
    {
        T result = default!;
        await Ui.InvokeAsync(() => result = f()).ConfigureAwait(false);
        return result;
    }

    /// <summary>Starts <paramref name="f"/> on the UI thread and awaits it off it.</summary>
    static async Task<T> Start<T>(Func<Task<T>> f) => await (await OnUi(f).ConfigureAwait(false)).ConfigureAwait(false);

    static WorkspaceViewModel Workspace(MainViewModel main) =>
        main.Workspace ?? throw new McpToolException("No workspace is open in PostFree.");

    static RequestItem FindRequest(WorkspaceViewModel ws, JsonElement a) =>
        Guid.TryParse(Str(a, "id"), out var id) && ws.FindItem(id) is RequestItem r
            ? r : throw new McpToolException("No request with that id. Use list_requests.");

    static TreeItem FindItem(WorkspaceViewModel ws, JsonElement a, string name) =>
        Guid.TryParse(Str(a, name), out var id) && ws.FindItem(id) is { } item ? item : throw new McpToolException($"Nothing has that {name}. Use list_requests.");

    /// <summary>The items of a call's <c>ids</c>, or its one <c>id</c>.</summary>
    static List<TreeItem> FindItems(WorkspaceViewModel ws, JsonElement a) => Strings(a, "ids") is { Count: > 0 } ids
        ? [.. ids.Distinct().Select(text => Guid.TryParse(text, out var id) && ws.FindItem(id) is { } item ? item : throw new McpToolException($"Nothing has the id {text}. Use list_requests."))]
        : [FindItem(ws, a, "id")];

    static Folder FindFolder(WorkspaceViewModel ws, JsonElement a) =>
        Guid.TryParse(Str(a, "parentId"), out var id) && ws.FindItem(id) is Folder f ? f : throw new McpToolException("No collection or folder with that parentId. Use list_requests.");

    /// <summary>The environment a call names, or null for the active one. One locked to another collection than <paramref name="collection"/> is refused, not silently ignored.</summary>
    static EnvironmentModel? FindEnvironment(WorkspaceViewModel ws, JsonElement a, Folder? collection) => FindEnvironment(ws, Str(a, "environment"), collection);

    static EnvironmentModel? FindEnvironment(WorkspaceViewModel ws, string? name, Folder? collection)
    {
        if (string.IsNullOrEmpty(name)) return null;
        var env = ws.Workspace.Environments.FirstOrDefault(e => e.Id.ToString() == name || string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new McpToolException($"No environment \"{name}\". Use list_environments.");
        return collection is null || env.AppliesTo(collection) ? env : throw new McpToolException($"The environment \"{env.Name}\" is locked to another collection.");
    }

    static string ToJson(TreeItem item) => JsonSerializer.Serialize(item, item.GetType(), RequestJson);

    static string Required(JsonElement a, string name) => Str(a, name) is { Length: > 0 } text ? text : throw new McpToolException($"{name} is required.");

    static JsonElement? Prop(JsonElement a, string name, JsonValueKind kind) => a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind == kind ? v : null;

    static int? Int(JsonElement a, string name) => Prop(a, name, JsonValueKind.Number) is { } n ? n.TryGetInt32(out var i) ? i : throw new McpToolException($"{name} must be a whole number.") : null;

    static string? Str(JsonElement a, string name) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static bool IsJson(string text)
    {
        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException) { return false; }
    }

    static bool IsBinary(string? contentType, byte[] body) =>
        contentType is { } ct && (ct.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || ct.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
            || ct.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || ct.Contains("octet-stream", StringComparison.OrdinalIgnoreCase)
            || ct.Contains("pdf", StringComparison.OrdinalIgnoreCase) || ct.Contains("zip", StringComparison.OrdinalIgnoreCase))
        || body.AsSpan(0, Math.Min(body.Length, 512)).Contains((byte)0);

    static JsonObject Schema(params (string Name, string Type, string Description, bool Required)[] props)
    {
        var properties = new JsonObject();
        foreach (var (name, type, description, _) in props)
        {
            var p = new JsonObject { ["type"] = type.Split('|') is { Length: > 1 } types ? new JsonArray([.. types.Select(t => (JsonNode)t)]) : type, ["description"] = description };
            if (name is "headers" or "params" or "pathVariables") p["additionalProperties"] = new JsonObject { ["type"] = "string" };
            if (name == "data") p["items"] = new JsonObject { ["type"] = "object" };
            if (name == "parameters") p["items"] = new JsonObject();
            if (name is "ids" or "paths" or "remove" or "messages" or "environments") p["items"] = new JsonObject { ["type"] = "string" };
            properties[name] = p;
        }
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray([.. props.Where(p => p.Required).Select(p => (JsonNode)p.Name)]),
        };
    }
}

/// <param name="Hint">Where the text goes.</param>
/// <param name="Snippet">The text for a URL and a token.</param>
public sealed record McpClientSetup(string Name, string Hint, Func<string, string, string> Snippet);
