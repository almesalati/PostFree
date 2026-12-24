using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PostFree.Core.Mcp;

/// <summary>A tool the server offers. <see cref="Call"/> gets the call's <c>arguments</c> object and returns the result text;
/// a <see cref="McpToolException"/> (or any other exception) becomes an error result the client sees.</summary>
public sealed record McpTool(string Name, string Description, JsonObject InputSchema, Func<JsonElement, CancellationToken, Task<string>> Call)
{
    /// <summary>It changes nothing, in the workspace or outside. Clients use these two hints to decide what to ask the user about.</summary>
    public bool ReadOnly { get; init; }
    /// <summary>It can overwrite or delete something.</summary>
    public bool Destructive { get; init; }
}

/// <summary>A tool failure the client should read (bad id, nothing open); its message is the result text.</summary>
public sealed class McpToolException(string message) : Exception(message);

/// <summary>
/// Model Context Protocol server over Streamable HTTP: one JSON-RPC message per POST, answered with a JSON body.
/// Listens on localhost only and requires <c>Authorization: Bearer &lt;token&gt;</c>; requests from a browser page on another
/// origin are refused (DNS rebinding).
/// </summary>
// NOTE: tools only, stateless, no SSE stream (GET answers 405, which the spec allows). Resources, prompts and server-initiated
// notifications would need a session id and the SSE response mode.
public sealed class McpServer : IDisposable
{
    static readonly string[] Versions = ["2025-11-25", "2025-06-18", "2025-03-26"];

    /// <summary>Quotes and non-ASCII text are written as they are, not as <c>"</c> escapes: replies are JSON (never HTML)
    /// and the client reads every character of them.</summary>
    public static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    readonly HttpListener _listener = new();
    readonly byte[] _token;
    readonly Dictionary<string, McpTool> _tools;
    readonly JsonArray _toolList;
    readonly string _name, _version;
    readonly string? _instructions;
    readonly CancellationTokenSource _stop = new();

    /// <param name="instructions">How to use the tools together; clients show it to their model.</param>
    /// <summary>Starts listening. Throws <see cref="HttpListenerException"/> when the port is taken.</summary>
    public McpServer(int port, string token, IReadOnlyList<McpTool> tools, string name = "PostFree", string version = "1.0", string? instructions = null)
    {
        (_token, _name, _version, _instructions) = (Encoding.UTF8.GetBytes(token), name, version, instructions);
        _tools = tools.ToDictionary(t => t.Name);
        _toolList = [.. tools.Select(t => new JsonObject
        {
            ["name"] = t.Name,
            ["description"] = t.Description,
            ["inputSchema"] = t.InputSchema.DeepClone(),
            ["annotations"] = new JsonObject { ["readOnlyHint"] = t.ReadOnly, ["destructiveHint"] = t.Destructive },
        })];
        Url = Endpoint(port);
        _listener.Prefixes.Add(Url); // "localhost" (not 127.0.0.1 or +) needs no URL reservation on Windows
        _listener.Start();
        _ = AcceptAsync();
    }

    public static string Endpoint(int port) => $"http://localhost:{port}/mcp/";

    public string Url { get; }

    async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    async Task HandleAsync(HttpListenerContext context)
    {
        var response = context.Response;
        try
        {
            var status = Check(context.Request);
            if (status != HttpStatusCode.OK)
            {
                response.StatusCode = (int)status;
                return;
            }
            JsonNode? message;
            try { message = await JsonNode.ParseAsync(context.Request.InputStream, cancellationToken: _stop.Token).ConfigureAwait(false); }
            catch (JsonException) { message = null; }
            var reply = message is JsonObject request ? await DispatchAsync(request).ConfigureAwait(false) : Error(null, -32700, "Parse error");
            if (reply is null)
            {
                response.StatusCode = (int)HttpStatusCode.Accepted; // a notification or a client response
                return;
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(reply, Json);
            response.ContentType = "application/json";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or OperationCanceledException or ObjectDisposedException) { }
        finally
        {
            try { response.Close(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
        }
    }

    HttpStatusCode Check(HttpListenerRequest request)
    {
        if (request.Headers["Origin"] is { } origin
            && !(Uri.TryCreate(origin, UriKind.Absolute, out var o) && (o.IsLoopback || o.Host == "localhost")))
            return HttpStatusCode.Forbidden;
        var auth = request.Headers["Authorization"] ?? "";
        var given = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? Encoding.UTF8.GetBytes(auth[7..].Trim()) : [];
        if (!CryptographicOperations.FixedTimeEquals(given, _token)) return HttpStatusCode.Unauthorized;
        return request.HttpMethod == "POST" ? HttpStatusCode.OK : HttpStatusCode.MethodNotAllowed;
    }

    async Task<JsonObject?> DispatchAsync(JsonObject request)
    {
        var id = request["id"]?.DeepClone();
        var method = Text(request["method"]);
        if (id is null || method is null) return null;
        var p = request["params"] as JsonObject;
        return method switch
        {
            "initialize" => Result(id, new JsonObject(_instructions is null ? [] : [new("instructions", _instructions)])
            {
                ["protocolVersion"] = Versions.Contains(Text(p?["protocolVersion"])) ? Text(p!["protocolVersion"]) : Versions[0],
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                ["serverInfo"] = new JsonObject { ["name"] = _name, ["version"] = _version },
            }),
            "ping" => Result(id, new JsonObject()),
            "tools/list" => Result(id, new JsonObject { ["tools"] = _toolList.DeepClone() }),
            "tools/call" => Text(p?["name"]) is { } name && _tools.TryGetValue(name, out var tool)
                ? Result(id, await CallAsync(tool, p!["arguments"]).ConfigureAwait(false))
                : Error(id, -32602, $"Unknown tool: {Text(p?["name"])}"),
            _ => Error(id, -32601, $"Method not found: {method}"),
        };
    }

    async Task<JsonObject> CallAsync(McpTool tool, JsonNode? arguments)
    {
        string text;
        var failed = false;
        try
        {
            using var args = JsonDocument.Parse(arguments?.ToJsonString() ?? "{}");
            text = await tool.Call(args.RootElement, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_stop.IsCancellationRequested)
        {
            (text, failed) = (ex.Message, true);
        }
        return new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = failed,
        };
    }

    /// <summary>A string value, or null for anything else (a client sending a number where a name belongs).</summary>
    static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    static JsonObject Result(JsonNode id, JsonObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Close();
        _stop.Dispose();
    }
}
