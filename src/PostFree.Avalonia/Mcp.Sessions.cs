using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Grpc.Core;
using PostFree.Core.Grpc;
using PostFree.Core.Http;
using PostFree.Core.Mcp;
using PostFree.Core.Model;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop;

/// <summary>gRPC calls and WebSocket exchanges that fit in one tool call: they send, collect what comes for a while, and end.</summary>
// NOTE: nothing stays open between calls, and a stream's messages come together at the end. A session a client keeps needs an id per connection and a tool to read from it.
static partial class Mcp
{
    /// <summary>Below the 60 s after which many clients give up on a call.</summary>
    const int MaxSeconds = 45;
    const int MaxMessages = 100;

    static McpTool[] SessionTools(MainViewModel main, bool askFirst) =>
    [
        new("call_grpc",
            $"Calls a gRPC method of a saved gRPC request and returns the status, trailers and messages. A stream is read until it ends, the time is up or {MaxMessages} messages came. " +
            "With an unknown method the error lists the server's methods; with a message that doesn't fit, it shows the expected one.",
            Schema(("id", "string", "Id of a gRPC request from list_requests", true), ("service", "string", "Instead of the saved one, such as greet.Greeter", false), ("method", "string", "Instead of the saved one", false),
                ("message", "string|object", "Instead of the saved one: JSON; for a client stream, text with one JSON message per line", false), Environment, ("seconds", "integer", $"Longest wait, default 15, at most {MaxSeconds}", false)),
            (a, c) => CallGrpcAsync(main, a, askFirst, c)),
        new("send_websocket",
            $"Connects a saved WebSocket request, sends messages, listens, closes, and returns the messages in order. It listens until the time is up, the server closes or {MaxMessages} messages came.",
            Schema(("id", "string", "Id of a WebSocket request from list_requests", true), ("messages", "array", "Texts to send after connecting; {{variables}} resolve", false), Environment,
                ("seconds", "integer", $"How long to listen, default 5, at most {MaxSeconds}", false), ("maxMessages", "integer", "Stop after this many received, such as 1 for one reply", false)),
            (a, c) => SendWebSocketAsync(main, a, askFirst, c)),
    ];

    static TimeSpan Seconds(JsonElement a, int normal) =>
        (Int(a, "seconds") ?? normal) is >= 1 and <= MaxSeconds and var seconds ? TimeSpan.FromSeconds(seconds) : throw new McpToolException($"seconds must be from 1 to {MaxSeconds}.");

    /// <summary>A copy of the saved request to change for one call, in the same place: its auth and variables apply.</summary>
    static (RequestItem Saved, RequestItem Copy, EnvironmentModel? Environment) SessionRequest(WorkspaceViewModel ws, JsonElement a, RequestKind kind)
    {
        var saved = FindRequest(ws, a);
        if (saved.Kind != kind) throw new McpToolException($"That is not a {kind} request.");
        var copy = WorkspaceViewModel.Patched(saved, []);
        copy.Parent = saved.Parent;
        return (saved, copy, FindEnvironment(ws, a, saved.Collection));
    }

    /// <summary>The variables of a send, with the user's answers to its prompts.</summary>
    static async Task<VariableContext> SessionVariablesAsync(WorkspaceViewModel ws, RequestItem request, EnvironmentModel? env, IEnumerable<string> texts, CancellationToken ct)
    {
        var vars = ws.CreateVariableContext(request, env);
        List<PromptField> prompts = [.. Prompts.Find(request), .. texts.SelectMany(t => Prompts.Find(t))];
        return await ws.FillPromptsAsync(vars, request.Name, [.. prompts.DistinctBy(p => p.Label)], ct) ? vars : throw new McpToolException("The user didn't fill in the values it asks for. Nothing was sent.");
    }

    static async Task<string> CallGrpcAsync(MainViewModel main, JsonElement a, bool askFirst, McpCall call)
    {
        var limit = Seconds(a, 15);
        (RequestItem Saved, RequestItem Copy, EnvironmentModel? Environment) Read()
        {
            var read = SessionRequest(Workspace(main), a, RequestKind.Grpc);
            var grpc = read.Copy.Grpc ??= new();
            if (Str(a, "service") is { Length: > 0 } service) grpc.Service = service;
            if (Str(a, "method") is { Length: > 0 } method) grpc.Method = method;
            if (Prop(a, "message", JsonValueKind.Object) is { } json) grpc.Message = json.GetRawText();
            else if (Str(a, "message") is { } text) grpc.Message = text;
            return read;
        }
        if (askFirst)
            await AskToSendAsync(call, "Call this gRPC method?", () =>
            {
                var (saved, copy, env) = Read();
                var look = ShownRequest(Workspace(main), copy, saved, env);
                // An allowed host means its certificate is checked, and https unless it says http.
                var weaker = copy.Grpc!.SkipTlsVerify == true || copy.Grpc.Plaintext && look.Hosts.Any(h => !h.StartsWith("http://", StringComparison.Ordinal));
                return look with { Hosts = weaker ? [] : look.Hosts, Shown = $"{look.Shown}{(weaker ? "\nNot encrypted, or its certificate isn't checked." : "")}\nMethod: {OneLine(copy.Grpc.Service)}/{OneLine(copy.Grpc.Method)}\nMessage:\n{Shorten(copy.Grpc.Message)}" };
            }).ConfigureAwait(false);
        var (request, vars, root, options) = await Start(async () =>
        {
            var ws = Workspace(main);
            var (_, copy, env) = Read();
            return (copy, await SessionVariablesAsync(ws, copy, env, [], call.Token), ws.Workspace.Root, ws.Engine.Options);
        }).ConfigureAwait(false);
        return await Task.Run(async () =>
        {
            using var loading = CancellationTokenSource.CreateLinkedTokenSource(call.Token);
            loading.CancelAfter(limit);
            try
            {
                var schema = await GrpcSchema.LoadAsync(request, vars, root, loading.Token, options).ConfigureAwait(false);
                var (service, name) = (vars.Resolve(request.Grpc!.Service), vars.Resolve(request.Grpc.Method));
                var method = schema.Services.FirstOrDefault(s => s.FullName == service)?.FindMethodByName(name) ?? throw new McpToolException($"There is no method {service}/{name}. The server has:\n"
                    + Cut(string.Join('\n', schema.Services.SelectMany(s => s.Methods).Select(m => $"{m.Service.FullName}/{m.Name}{(m.IsClientStreaming ? "  client stream" : "")}{(m.IsServerStreaming ? "  server stream" : "")}"))));
                if (!method.IsClientStreaming && GrpcTemplate.Validate(method.InputType, vars.Resolve(request.Grpc.Message)) is { Count: > 0 } problems)
                    throw new McpToolException($"Not sent, the message doesn't fit:\n{string.Join('\n', problems)}\n\nExpected:\n{GrpcTemplate.Skeleton(method.InputType)}");
                var (result, stopped) = await GrpcSession.CollectAsync(schema, request, vars, limit, MaxMessages, options, call.Token).ConfigureAwait(false);
                return ShowGrpc(result, stopped);
            }
            catch (RpcException ex) { throw new McpToolException($"{GrpcSession.StatusText(ex.StatusCode)}: {Failure(ex.Status.Detail)}"); }
            catch (OperationCanceledException) when (!call.Token.IsCancellationRequested) { throw new McpToolException($"The server didn't describe its methods within {limit.TotalSeconds} s."); }
        }).ConfigureAwait(false);
    }

    static string ShowGrpc(GrpcResult result, bool stopped)
    {
        var sb = new StringBuilder();
        sb.Append(stopped ? "Stopped by PostFree: the time was up, or enough messages came" : GrpcSession.StatusText(result.Status)).Append(result.Detail.Length > 0 && !stopped ? $": {result.Detail}" : "")
            .Append("  ").Append((int)result.Elapsed.TotalMilliseconds).AppendLine(" ms");
        foreach (var (title, pairs) in ((string, IReadOnlyList<KeyValuePair<string, string>>)[])[("Headers:", result.Headers), ("Trailers:", result.Trailers)])
        {
            if (pairs.Count > 0) sb.AppendLine(title);
            foreach (var (key, value) in pairs) sb.Append("  ").Append(key).Append(": ").AppendLine(value);
        }
        sb.Append(result.Messages.Count).AppendLine(result.Messages.Count == 1 ? " message:" : " messages:");
        foreach (var m in result.Messages) sb.AppendLine(m.Json);
        return Cut(sb.ToString());
    }

    static async Task<string> SendWebSocketAsync(MainViewModel main, JsonElement a, bool askFirst, McpCall call)
    {
        var (listen, messages, most) = (Seconds(a, 5), Strings(a, "messages"), Int(a, "maxMessages") ?? MaxMessages);
        if (most is < 1 or > MaxMessages) throw new McpToolException($"maxMessages must be from 1 to {MaxMessages}.");
        if (askFirst)
            await AskToSendAsync(call, "Connect and send these messages?", () =>
            {
                var (saved, copy, env) = SessionRequest(Workspace(main), a, RequestKind.WebSocket);
                var look = ShownRequest(Workspace(main), copy, saved, env);
                return look with { Shown = $"{look.Shown}\n{(messages.Count == 0 ? "Only listens" : $"Sends {messages.Count}:\n{string.Join('\n', messages.Take(MaxShownRequests).Select(Shorten))}")}"
                    + (messages.Count > MaxShownRequests ? $"\n… and {messages.Count - MaxShownRequests} more" : "") };
            }).ConfigureAwait(false);
        var (request, vars, options) = await Start(async () =>
        {
            var ws = Workspace(main);
            var (_, copy, env) = SessionRequest(ws, a, RequestKind.WebSocket);
            return (copy, await SessionVariablesAsync(ws, copy, env, messages, call.Token), ws.Engine.Options);
        }).ConfigureAwait(false);
        IReadOnlyList<WsMessage> log;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(call.Token);
        limit.CancelAfter(listen + TimeSpan.FromSeconds(10)); // connecting takes its own time
        try { log = await Task.Run(() => WebSocketSession.ExchangeAsync(request, vars, options, [.. messages.Select(m => vars.Resolve(m))], listen, most, limit.Token)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is WebSocketException or UriFormatException or ArgumentException or InvalidOperationException) { throw new McpToolException(Failure(ex.Message)); }
        catch (OperationCanceledException) when (!call.Token.IsCancellationRequested) { throw new McpToolException("The server didn't accept the connection in time."); }
        var sb = new StringBuilder();
        sb.Append("Connected. Received ").Append(log.Count(m => m.Direction == WsDirection.Received)).AppendLine(".");
        foreach (var m in log)
            sb.Append(m.Timestamp.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append(m.Direction switch { WsDirection.Sent => "  sent      ", WsDirection.Received => "  received  ", _ => "  closed by the server  " }).AppendLine(m.Text);
        return Cut(sb.ToString());
    }

    static string Shorten(string text) => text.Length > 400 ? text[..400] + "…" : text;
}
