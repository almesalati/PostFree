using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PostFree.Core.Mcp;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop;

/// <summary>
/// The app's MCP server (Preferences → General → MCP server): MCP clients list the open workspace's requests and environments,
/// read and create requests, and send them as the Send button does (the tab opens; history, cookies and script variable changes
/// are kept). Every tool touches the view-models in one short UI-thread step; sends are awaited off it.
/// </summary>
// NOTE: HTTP/GraphQL requests only, no edits of existing items, no collection runs. Each is one more tool over the same funnel
// (WorkspaceViewModel), e.g. update_request through a tab's editor so dirty tabs keep working.
static class Mcp
{
    const int MaxBodyChars = 100_000;
    /// <summary>The workspace file format, minus its <c>0022</c>-style escapes.</summary>
    static readonly JsonSerializerOptions RequestJson = new(WorkspaceStore.Json) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static McpServer? _server;
    static (int Port, string Token) _running;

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
        if (_server is not null && p.McpEnabled && _running == (p.McpPort, p.McpToken)) return $"Listening on {_server.Url}";
        _server?.Dispose();
        _server = null;
        if (!p.McpEnabled) return "Off";
        try
        {
            _server = new McpServer(p.McpPort, p.McpToken, Tools(main));
            _running = (p.McpPort, p.McpToken);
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

    /// <summary>The <c>mcpServers</c> entry most MCP clients accept in their config file.</summary>
    public static string ClientConfig(Preferences p) => new JsonObject
    {
        ["mcpServers"] = new JsonObject
        {
            ["postfree"] = new JsonObject
            {
                ["type"] = "http",
                ["url"] = McpServer.Endpoint(p.McpPort),
                ["headers"] = new JsonObject { ["Authorization"] = $"Bearer {p.McpToken}" },
            },
        },
    }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    static IReadOnlyList<McpTool> Tools(MainViewModel main) =>
    [
        new("list_requests",
            "Lists the open PostFree workspace's collections, folders and requests, one per line: id, method (or kind), path, URL. " +
            "Folder ids are the parents for create_request.",
            Schema(("query", "string", "Only lines containing this text (case-insensitive)", false)),
            (a, _) => OnUi(() => ListRequests(Workspace(main), Str(a, "query")))),
        new("get_request",
            "Returns a saved request as JSON: method, URL, params, headers, body, auth, scripts, settings.",
            Schema(("id", "string", "Request id from list_requests", true)),
            (a, _) => OnUi(() => JsonSerializer.Serialize(FindRequest(Workspace(main), a), RequestJson))),
        new("list_environments",
            "Lists the workspace's environments and their variables (current values; secret values are hidden). The active one is marked.",
            Schema(),
            (_, _) => OnUi(() => ListEnvironments(Workspace(main)))),
        new("send_request",
            "Sends an HTTP or GraphQL request as the Send button does (pre-request and test scripts run, variables resolve) and " +
            "returns status, time, headers, test results, console output and the body. Opens the request in PostFree. " +
            "Sends the tab's unsaved edits if it has any.",
            Schema(("id", "string", "Request id from list_requests", true),
                ("environment", "string", "Environment name or id to send with; default the active one", false)),
            (a, _) => SendAsync(main, a)),
        new("create_request",
            "Creates an HTTP request in a collection or folder, saves it and opens it in PostFree. Returns its id.",
            Schema(("parentId", "string", "Collection or folder id from list_requests", true),
                ("name", "string", "Request name", true),
                ("method", "string", "HTTP method; default GET", false),
                ("url", "string", "URL; {{variables}} allowed", true),
                ("headers", "object", "Header name → value", false),
                ("body", "string", "Raw body; JSON text is sent as application/json", false)),
            (a, _) => CreateAsync(main, a)),
    ];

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
            sb.Append(env.Name).Append("  ").Append(env.Id).AppendLine(env == ws.ActiveEnvironment ? "  (active)" : "");
            var current = ws.State.CurrentValues(env.Id);
            foreach (var v in env.Variables)
                sb.Append("  ").Append(v.Key).Append(" = ")
                    .Append(v.Secret ? "<secret>" : current.GetValueOrDefault(v.Key) ?? v.Value)
                    .AppendLine(v.Enabled ? "" : "  (disabled)");
        }
        return sb.Length > 0 ? sb.ToString() : "The workspace has no environments.";
    }

    static async Task<string> SendAsync(MainViewModel main, JsonElement a)
    {
        var run = await OnUi(() =>
        {
            var ws = Workspace(main);
            var request = FindRequest(ws, a);
            if (request.Kind is not (RequestKind.Http or RequestKind.GraphQL))
                throw new McpToolException("Only HTTP and GraphQL requests can be sent here; WebSocket and gRPC sessions run in the app.");
            var env = Str(a, "environment") is { Length: > 0 } name
                ? ws.Workspace.Environments.FirstOrDefault(e => e.Id.ToString() == name || string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new McpToolException($"No environment \"{name}\". Use list_environments.")
                : null;
            ws.Open(request);
            return ((RequestTabViewModel)ws.SelectedTab!).SendCoreAsync(env == ws.ActiveEnvironment ? null : env);
        }).ConfigureAwait(false);
        return Format(await run.ConfigureAwait(false) ?? throw new McpToolException("This request is already being sent."));
    }

    static async Task<string> CreateAsync(MainViewModel main, JsonElement a)
    {
        var name = Str(a, "name") is { Length: > 0 } n ? n : throw new McpToolException("name is required.");
        var url = Str(a, "url") ?? throw new McpToolException("url is required.");
        var method = (Str(a, "method") is { Length: > 0 } m ? m : "GET").ToUpperInvariant();
        var body = Str(a, "body");
        List<KeyValue> headers = a.TryGetProperty("headers", out var h) && h.ValueKind == JsonValueKind.Object
            ? [.. h.EnumerateObject().Select(p => new KeyValue { Key = p.Name, Value = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText() })]
            : [];
        var created = await OnUi(() =>
        {
            var ws = Workspace(main);
            var parent = Guid.TryParse(Str(a, "parentId"), out var id) && ws.FindItem(id) is Folder f
                ? f : throw new McpToolException("No collection or folder with that parentId. Use list_requests.");
            return ws.CreateAsync(parent, $"Add request to {parent.Name}", (_, p) =>
            {
                var r = ws.Store.CreateRequest(p!, name, RequestKind.Http);
                (r.Method, r.Url, r.Headers) = (method, url, headers);
                if (!string.IsNullOrEmpty(body)) r.Body = new RequestBody { Mode = IsJson(body) ? BodyMode.Json : BodyMode.Raw, Raw = body };
                ws.Store.Save(r);
                return r;
            }, rename: false);
        }).ConfigureAwait(false);
        var request = await created.ConfigureAwait(false) ?? throw new McpToolException("The request could not be written (see PostFree).");
        await Ui.InvokeAsync(() => main.Workspace?.Open(request)).ConfigureAwait(false);
        return $"Created {request.Id}  {method}  {request.Name}";
    }

    static string Format(RunResult r)
    {
        if (r.Response is not { } res) throw new McpToolException(r.Error ?? "No response.");
        var sb = new StringBuilder();
        sb.Append(res.StatusCode).Append(' ').Append(res.ReasonPhrase).Append("  ").Append((int)res.Elapsed.TotalMilliseconds)
            .Append(" ms  ").Append(res.Body.Length).AppendLine(" bytes");
        if (res.RequestUrl is { } u) sb.Append(r.Request.Method).Append(' ').AppendLine(u);
        sb.AppendLine().AppendLine("Headers:");
        foreach (var (k, v) in res.Headers) sb.Append("  ").Append(k).Append(": ").AppendLine(v);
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
        sb.AppendLine().AppendLine("Body:");
        if (IsBinary(res.ContentType, res.Body)) sb.Append('(').Append(res.Body.Length).Append(" bytes of ").Append(res.ContentType).Append(')');
        else
        {
            var text = res.BodyText;
            sb.Append(text.Length > MaxBodyChars ? $"{text.AsSpan(0, MaxBodyChars)}\n… (truncated, {text.Length:N0} characters in all)" : text);
        }
        return sb.ToString();
    }

    // ---- Helpers ----

    /// <summary>Runs <paramref name="f"/> on the UI thread; its exceptions (a <see cref="McpToolException"/>) reach the caller.</summary>
    static async Task<T> OnUi<T>(Func<T> f)
    {
        T result = default!;
        await Ui.InvokeAsync(() => result = f()).ConfigureAwait(false);
        return result;
    }

    static WorkspaceViewModel Workspace(MainViewModel main) =>
        main.Workspace ?? throw new McpToolException("No workspace is open in PostFree.");

    static RequestItem FindRequest(WorkspaceViewModel ws, JsonElement a) =>
        Guid.TryParse(Str(a, "id"), out var id) && ws.FindItem(id) is RequestItem r
            ? r : throw new McpToolException("No request with that id. Use list_requests.");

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
            var p = new JsonObject { ["type"] = type, ["description"] = description };
            if (type == "object") p["additionalProperties"] = new JsonObject { ["type"] = "string" };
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
