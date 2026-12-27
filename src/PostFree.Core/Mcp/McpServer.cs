using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PostFree.Core.Mcp;

/// <summary>A tool the server offers. <see cref="Call"/> gets the call's <c>arguments</c> object and returns the result text;
/// a <see cref="McpToolException"/> (or any other exception) becomes an error result the client sees.</summary>
public sealed record McpTool(string Name, string Description, JsonObject InputSchema, Func<JsonElement, McpCall, Task<string>> Call)
{
    /// <summary>It changes nothing, in the workspace or outside. Clients use these two hints to decide what to ask the user about.</summary>
    public bool ReadOnly { get; init; }
    /// <summary>It can overwrite or delete something.</summary>
    public bool Destructive { get; init; }
}

/// <summary>One call of a tool.</summary>
/// <param name="Token">Cancelled when the client cancels the call or the server stops.</param>
public sealed record McpCall(CancellationToken Token = default)
{
    /// <summary>Shows a message in the client and has the user pick one of the choices there (MCP elicitation). Null when the client can't.</summary>
    public Func<string, IReadOnlyList<string>, CancellationToken, Task<McpAnswer>>? Ask { get; init; }
}

public enum McpAnswerKind
{
    /// <summary>The user picked <see cref="McpAnswer.Choice"/>.</summary>
    Chosen,
    /// <summary>The user said no.</summary>
    Declined,
    /// <summary>The question closed without a choice. Clients also answer this by themselves when they have nowhere to show it (a run without a terminal).</summary>
    Closed,
    /// <summary>No answer came: it timed out, or the client went away.</summary>
    NoAnswer,
    /// <summary>The client couldn't show it.</summary>
    Unsupported,
}

public sealed record McpAnswer(McpAnswerKind Kind, string? Choice = null);

/// <summary>A tool failure the client should read (bad id, nothing open); its message is the result text.</summary>
public sealed class McpToolException(string message) : Exception(message);

/// <summary>
/// Model Context Protocol server over Streamable HTTP: one JSON-RPC message per POST, answered with a JSON body, or with an event
/// stream when a tool asks the user something (<see cref="McpCall.Ask"/>): the question goes out on it, the answer comes in its own POST.
/// Listens on localhost only and requires <c>Authorization: Bearer &lt;token&gt;</c>; requests from a browser page on another
/// origin are refused (DNS rebinding).
/// </summary>
// NOTE: tools only, and no standing stream (GET answers 405, which the spec allows), so no resources, prompts or list-changed
// notifications. A stream that breaks can't be resumed: an open question on it counts as unanswered.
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

    /// <summary>Ends the id of a session whose client can ask the user. Kept in the id, so it survives a restart of the server.</summary>
    const string AskSuffix = "-ask";
    const string SessionHeader = "Mcp-Session-Id";
    static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(10);
    /// <summary>Open questions by request id, and running calls by session and request id.</summary>
    readonly ConcurrentDictionary<string, (string Session, TaskCompletionSource<JsonObject> Reply)> _questions = new();
    readonly ConcurrentDictionary<(string Session, string Id), CancellationTokenSource> _calls = new();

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
            using var stream = new EventStream(response);
            var session = context.Request.Headers[SessionHeader] ?? "";
            var canAsk = session.EndsWith(AskSuffix, StringComparison.Ordinal) && (context.Request.Headers["Accept"] ?? "").Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);
            var reply = message is JsonObject request ? await DispatchAsync(request, session, canAsk ? stream : null).ConfigureAwait(false) : Error(null, -32700, "Parse error");
            if (stream.Started)
            {
                await stream.SendAsync(reply!, _stop.Token).ConfigureAwait(false);
                return;
            }
            if (reply is null)
            {
                response.StatusCode = (int)HttpStatusCode.Accepted; // a notification or a client response
                return;
            }
            if (message is JsonObject first && Text(first["method"]) == "initialize")
                response.Headers[SessionHeader] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) + (CanAsk(first["params"]?["capabilities"]) ? AskSuffix : "");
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

    /// <summary>The client can show a form: <c>elicitation</c> is empty (the original shape) or has <c>form</c>.</summary>
    static bool CanAsk(JsonNode? capabilities) => capabilities is JsonObject c && c["elicitation"] is JsonObject e && (e.Count == 0 || e.ContainsKey("form"));

    async Task<JsonObject?> DispatchAsync(JsonObject request, string session, EventStream? stream)
    {
        var id = request["id"]?.DeepClone();
        var method = Text(request["method"]);
        var p = request["params"] as JsonObject;
        if (method is null)
        {
            // The answer to a question. Only the session that was asked can give it.
            if (Text(id) is { } asked && _questions.TryGetValue(asked, out var question) && question.Session == session) question.Reply.TrySetResult(request);
            return null;
        }
        if (id is null)
        {
            if (method == "notifications/cancelled" && p?["requestId"] is { } cancelled && _calls.TryGetValue((session, cancelled.ToJsonString()), out var call)) Cancel(call);
            return null;
        }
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
                ? Result(id, await CallAsync(tool, p!["arguments"], (session, id.ToJsonString()), stream).ConfigureAwait(false))
                : Error(id, -32602, $"Unknown tool: {Text(p?["name"])}"),
            _ => Error(id, -32601, $"Method not found: {method}"),
        };
    }

    static void Cancel(CancellationTokenSource source)
    {
        try { source.Cancel(); }
        catch (ObjectDisposedException) { } // the call just ended
    }

    async Task<JsonObject> CallAsync(McpTool tool, JsonNode? arguments, (string Session, string Id) key, EventStream? stream)
    {
        string text;
        var failed = false;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var known = key.Session.Length > 0 && _calls.TryAdd(key, cancel); // without a session, two clients can use the same id
        try
        {
            using var args = JsonDocument.Parse(arguments?.ToJsonString() ?? "{}");
            text = await tool.Call(args.RootElement, new McpCall(cancel.Token)
            {
                Ask = stream is null ? null : (message, choices, ct) => AskAsync(stream, key.Session, message, choices, ct),
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_stop.IsCancellationRequested)
        {
            (text, failed) = (ex.Message, true);
        }
        finally
        {
            if (known) _calls.TryRemove(key, out _);
        }
        return new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = failed,
        };
    }

    async Task<McpAnswer> AskAsync(EventStream stream, string session, string message, IReadOnlyList<string> choices, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        var reply = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _questions[id] = (session, reply);
        try
        {
            await stream.SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = "elicitation/create",
                ["params"] = new JsonObject
                {
                    ["message"] = message,
                    ["requestedSchema"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["answer"] = new JsonObject { ["type"] = "string", ["title"] = "Answer", ["enum"] = new JsonArray([.. choices.Select(c => (JsonNode)c)]) },
                        },
                        ["required"] = new JsonArray("answer"),
                    },
                },
            }, ct).ConfigureAwait(false);
            // The comments keep the connection open, and fail when the client is gone.
            while (await Task.WhenAny(reply.Task, Task.Delay(KeepAlive, ct)).ConfigureAwait(false) != reply.Task)
            {
                ct.ThrowIfCancellationRequested();
                await stream.PingAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Answered elsewhere, or too late: the client can take its question away.
            if (ex is OperationCanceledException && stream.Started && !_stop.IsCancellationRequested)
            {
                try
                {
                    await stream.SendAsync(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["method"] = "notifications/cancelled",
                        ["params"] = new JsonObject { ["requestId"] = id, ["reason"] = "No answer is needed any more." },
                    }, _stop.Token).ConfigureAwait(false);
                }
                catch (Exception gone) when (gone is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException) { }
            }
            return new(McpAnswerKind.NoAnswer);
        }
        finally { _questions.TryRemove(id, out _); }

        var answer = await reply.Task.ConfigureAwait(false);
        if (answer["result"] is not JsonObject result) return new(McpAnswerKind.Unsupported);
        if (Text(result["action"]) == "cancel") return new(McpAnswerKind.Closed);
        return Text(result["action"]) == "accept" && result["content"] is JsonObject content && Text(content["answer"]) is { } choice && choices.Contains(choice)
            ? new(McpAnswerKind.Chosen, choice) : new(McpAnswerKind.Declined);
    }

    /// <summary>A response turned into server-sent events by its first message.</summary>
    sealed class EventStream(HttpListenerResponse response) : IDisposable
    {
        readonly SemaphoreSlim _writing = new(1, 1);

        public bool Started { get; private set; }

        public Task SendAsync(JsonObject message, CancellationToken ct) => WriteAsync($"event: message\ndata: {message.ToJsonString(Json)}\n\n", ct);

        public Task PingAsync(CancellationToken ct) => WriteAsync(": waiting\n\n", ct);

        async Task WriteAsync(string text, CancellationToken ct)
        {
            await _writing.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!Started)
                {
                    (Started, response.ContentType, response.SendChunked) = (true, "text/event-stream", true);
                    response.Headers["Cache-Control"] = "no-cache";
                }
                await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);
                await response.OutputStream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally { _writing.Release(); }
        }

        public void Dispose() => _writing.Dispose();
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
