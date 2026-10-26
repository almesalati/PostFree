using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Google.Protobuf.Reflection;
using Grpc.Core;
using Grpc.Net.Client;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Grpc;

public sealed record GrpcMessage(DateTimeOffset Time, string Json);

public sealed record GrpcResult(
    StatusCode Status,
    string Detail,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    IReadOnlyList<KeyValuePair<string, string>> Trailers,
    IReadOnlyList<GrpcMessage> Messages,
    TimeSpan Elapsed);

/// <summary>One gRPC call of any type. Read responses with <see cref="ReadAllAsync"/>; client/bidi streams send with <see cref="SendAsync"/> then <see cref="CompleteAsync"/>.</summary>
public sealed class GrpcSession : IAsyncDisposable
{
    static readonly Marshaller<byte[]> Bytes = Marshallers.Create(b => b, b => b);

    readonly GrpcChannel _channel;
    readonly IDisposable _call;
    readonly Task<Metadata> _headers;
    readonly Func<Status> _status;
    readonly Func<Metadata> _trailers;
    readonly IClientStreamWriter<byte[]>? _writer;
    readonly IAsyncStreamReader<byte[]>? _stream;
    Task<byte[]>? _single;
    readonly List<GrpcMessage> _messages = [];
    readonly Stopwatch _sw = Stopwatch.StartNew();

    GrpcSession(MethodDescriptor method, GrpcChannel channel, IDisposable call, Task<Metadata> headers, Func<Status> status,
        Func<Metadata> trailers, IClientStreamWriter<byte[]>? writer, IAsyncStreamReader<byte[]>? stream, Task<byte[]>? single)
    {
        (Method, _channel, _call, _headers, _status, _trailers, _writer, _stream, _single) =
            (method, channel, call, headers, status, trailers, writer, stream, single);
    }

    public MethodDescriptor Method { get; }

    /// <summary>Sends, waits for and returns the whole call. Client/bidi streams send every JSON value in the message, then complete.</summary>
    public static async Task<GrpcResult> InvokeAsync(GrpcSchema schema, RequestItem req, VariableContext vars, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var session = await StartAsync(schema, req, vars, timeout, ct).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            if (session._writer is not null) await session.CompleteAsync().ConfigureAwait(false);
            return await session.ResultAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Starts the call. Unary/server-streaming send the message; client/bidi send each JSON value in it (may be none) and stay open.</summary>
    public static async Task<GrpcSession> StartAsync(GrpcSchema schema, RequestItem req, VariableContext vars, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var g = req.Grpc ?? throw new ArgumentException("Request has no gRPC settings.", nameof(req));
        var md = schema.FindMethod(vars.Resolve(g.Service), vars.Resolve(g.Method));
        var requests = SplitJson(vars.Resolve(g.Message)).Select(j => GrpcCodec.Encode(md.InputType, j)).ToList();
        var method = new Method<byte[], byte[]>(
            (md.IsClientStreaming, md.IsServerStreaming) switch
            {
                (false, false) => MethodType.Unary,
                (false, true) => MethodType.ServerStreaming,
                (true, false) => MethodType.ClientStreaming,
                (true, true) => MethodType.DuplexStreaming,
            }, md.Service.FullName, md.Name, Bytes, Bytes);

        var channel = CreateChannel(req, vars);
        var invoker = channel.CreateCallInvoker();
        var opts = new CallOptions(CreateMetadata(req, vars), timeout is { } t ? DateTime.UtcNow + t : null, ct);
        var single = method.Type is MethodType.Unary or MethodType.ServerStreaming
            ? requests.Count == 1 ? requests[0] : requests.Count == 0 ? [] : throw new FormatException($"{md.Name} takes exactly one message.")
            : null;

        GrpcSession session;
        switch (method.Type)
        {
            case MethodType.Unary:
                var u = invoker.AsyncUnaryCall(method, null, opts, single!);
                session = new(md, channel, u, u.ResponseHeadersAsync, u.GetStatus, u.GetTrailers, null, null, u.ResponseAsync);
                break;
            case MethodType.ServerStreaming:
                var ss = invoker.AsyncServerStreamingCall(method, null, opts, single!);
                session = new(md, channel, ss, ss.ResponseHeadersAsync, ss.GetStatus, ss.GetTrailers, null, ss.ResponseStream, null);
                break;
            case MethodType.ClientStreaming:
                var cs = invoker.AsyncClientStreamingCall(method, null, opts);
                session = new(md, channel, cs, cs.ResponseHeadersAsync, cs.GetStatus, cs.GetTrailers, cs.RequestStream, null, cs.ResponseAsync);
                break;
            default:
                var d = invoker.AsyncDuplexStreamingCall(method, null, opts);
                session = new(md, channel, d, d.ResponseHeadersAsync, d.GetStatus, d.GetTrailers, d.RequestStream, d.ResponseStream, null);
                break;
        }
        if (session._writer is not null)
            foreach (var r in requests) await session._writer.WriteAsync(r, ct).ConfigureAwait(false);
        return session;
    }

    public Task SendAsync(string json, CancellationToken ct = default) =>
        (_writer ?? throw new InvalidOperationException($"{Method.Name} is not client-streaming."))
            .WriteAsync(GrpcCodec.Encode(Method.InputType, json), ct);

    /// <summary>Ends the request stream (no-op for unary/server-streaming).</summary>
    public Task CompleteAsync() => _writer?.CompleteAsync() ?? Task.CompletedTask;

    /// <summary>Received messages as they arrive. Ends on completion or error; see <see cref="ResultAsync"/> for the status.</summary>
    public async IAsyncEnumerable<GrpcMessage> ReadAllAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        while (true)
        {
            byte[]? next;
            try
            {
                if (_single is not null) { next = await _single.WaitAsync(ct).ConfigureAwait(false); _single = null; }
                else next = _stream is not null && await _stream.MoveNext(ct).ConfigureAwait(false) ? _stream.Current : null;
            }
            catch (RpcException) { _single = null; next = null; }
            if (next is null) yield break;
            var msg = new GrpcMessage(DateTimeOffset.Now, GrpcCodec.Decode(Method.OutputType, next));
            _messages.Add(msg);
            yield return msg;
        }
    }

    /// <summary>Drains remaining responses and returns status, metadata and all received messages. Complete client streams first.</summary>
    public async Task<GrpcResult> ResultAsync(CancellationToken ct = default)
    {
        await foreach (var _ in ReadAllAsync(ct).ConfigureAwait(false)) { }
        Metadata headers;
        try { headers = await _headers.ConfigureAwait(false); }
        catch (RpcException) { headers = []; }
        Metadata trailers;
        try { trailers = _trailers(); }
        catch (InvalidOperationException) { trailers = []; }
        var status = _status();
        return new(status.StatusCode, status.Detail, Pairs(headers), Pairs(trailers), [.. _messages], _sw.Elapsed);
    }

    public ValueTask DisposeAsync()
    {
        _call.Dispose();
        _channel.Dispose();
        return ValueTask.CompletedTask;
    }

    static List<KeyValuePair<string, string>> Pairs(Metadata m) =>
        [.. m.Select(e => KeyValuePair.Create(e.Key, e.IsBinary ? Convert.ToBase64String(e.ValueBytes) : e.Value))];

    /// <summary>Splits text into JSON values (one per line, or any whitespace-separated sequence).</summary>
    static List<string> SplitJson(string text)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text),
            new JsonReaderOptions { AllowMultipleValues = true, CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var list = new List<string>();
        while (reader.Read())
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            list.Add(doc.RootElement.GetRawText());
        }
        return list;
    }

    internal static GrpcChannel CreateChannel(RequestItem req, VariableContext vars)
    {
        var url = vars.Resolve(req.Url).Trim();
        var plain = req.Grpc?.Plaintext == true;
        if (!url.Contains("://", StringComparison.Ordinal)) url = (plain ? "http://" : "https://") + url;
        else if (plain && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) url = "http://" + url[8..];
        // http:// → HTTP/2 prior knowledge (h2c); .NET 5+ needs no Http2UnencryptedSupport switch for gRPC.
        return GrpcChannel.ForAddress(url);
    }

    /// <summary>Enabled headers (keys ending "-bin" take base64 values) plus Bearer/Basic/ApiKey/OAuth2-token auth.</summary>
    internal static Metadata CreateMetadata(RequestItem req, VariableContext vars)
    {
        var md = new Metadata();
        foreach (var h in req.Headers.Where(h => h.Enabled && h.Key != ""))
        {
            var key = vars.Resolve(h.Key).Trim().ToLowerInvariant();
            if (key.EndsWith("-bin", StringComparison.Ordinal)) md.Add(key, Convert.FromBase64String(vars.Resolve(h.Value)));
            else md.Add(key, vars.Resolve(h.Value));
        }
        var auth = req.EffectiveAuth();
        string Get(string k) => vars.Resolve(auth.Get(k));
        switch (auth.Type)
        {
            case AuthType.Bearer: md.Add("authorization", $"Bearer {Get(AuthKeys.Token)}"); break;
            case AuthType.OAuth2 when Get(AuthKeys.AccessToken) is { Length: > 0 } token: md.Add("authorization", $"Bearer {token}"); break;
            case AuthType.Basic:
                md.Add("authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Get(AuthKeys.Username)}:{Get(AuthKeys.Password)}")));
                break;
            case AuthType.ApiKey when Get(AuthKeys.Key) is { Length: > 0 } key: md.Add(key.ToLowerInvariant(), Get(AuthKeys.Value)); break;
            // NOTE: Digest/NTLM are HTTP challenge schemes with no gRPC metadata equivalent; ignored.
        }
        return md;
    }
}
