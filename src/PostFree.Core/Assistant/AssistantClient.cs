using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using PostFree.Core.Http;

namespace PostFree.Core.Assistant;

/// <summary>
/// Calls the model provider the user configured: OpenAI-compatible <c>POST {base}/chat/completions</c> or Anthropic
/// <c>POST {base}/messages</c>, streamed over server-sent events. Every failure surfaces as an <see cref="AssistantException"/>
/// with a readable message (cancellation through the caller's token stays an <see cref="OperationCanceledException"/>).
/// Give it an <see cref="HttpClient"/> with an infinite <see cref="HttpClient.Timeout"/>: <see cref="AssistantSettings.TimeoutSeconds"/>
/// bounds the waits instead, so a long answer that keeps streaming is never cut off.
/// </summary>
public sealed class AssistantClient(HttpClient http)
{
    public const string AnthropicVersion = "2023-06-01";

    /// <summary>Streams the reply's text as it arrives. <paramref name="apiKey"/> may be empty for local servers (no auth header is sent).</summary>
    public async IAsyncEnumerable<string> StreamAsync(AssistantSettings settings, string apiKey, IReadOnlyList<AssistantMessage> messages,
        string? system, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var anthropic = settings.Provider == AssistantProvider.Anthropic;
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint(settings, anthropic ? "messages" : "chat/completions"))
        {
            Content = ChatBody(settings, messages, system, anthropic),
        };
        Authorize(request, settings, apiKey);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var response = await SendAsync(request, settings, timeout, ct).ConfigureAwait(false);
        using var body = await Guard(response.Content.ReadAsStreamAsync(timeout.Token), settings, ct).ConfigureAwait(false);
        var parser = new SseParser();
        List<SseEvent> events = [];
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                Arm(timeout, settings);
                var read = await Guard(body.ReadAsync(buffer, timeout.Token), settings, ct).ConfigureAwait(false);
                if (read == 0) yield break;
                parser.Feed(buffer.AsSpan(0, read), events);
                foreach (var e in events)
                {
                    var (text, done) = anthropic ? AnthropicDelta(e) : OpenAIDelta(e);
                    if (!string.IsNullOrEmpty(text)) yield return text;
                    if (done) yield break;
                }
                events.Clear();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>The whole reply: <see cref="StreamAsync"/> joined.</summary>
    public async Task<string> CompleteAsync(AssistantSettings settings, string apiKey, IReadOnlyList<AssistantMessage> messages,
        string? system, CancellationToken ct = default)
    {
        var text = new StringBuilder();
        await foreach (var delta in StreamAsync(settings, apiKey, messages, system, ct).ConfigureAwait(false)) text.Append(delta);
        return text.ToString();
    }

    /// <summary>The provider's model ids (<c>GET {base}/models</c>, <c>data[].id</c>), sorted, for a model picker.</summary>
    public async Task<IReadOnlyList<string>> ListModelsAsync(AssistantSettings settings, string apiKey, CancellationToken ct = default)
    {
        var anthropic = settings.Provider == AssistantProvider.Anthropic;
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint(settings, anthropic ? "models?limit=1000" : "models"));
        Authorize(request, settings, apiKey);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var response = await SendAsync(request, settings, timeout, ct).ConfigureAwait(false);
        var json = await Guard(response.Content.ReadAsStringAsync(timeout.Token), settings, ct).ConfigureAwait(false);
        using var doc = Parse(json);
        List<string> ids = [];
        if (doc.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            foreach (var model in data.EnumerateArray())
                if (model.ValueKind == JsonValueKind.Object && model.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                    && id.GetString() is { Length: > 0 } name)
                    ids.Add(name);
        ids.Sort(StringComparer.OrdinalIgnoreCase);
        return ids;
    }

    async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, AssistantSettings settings, CancellationTokenSource timeout, CancellationToken ct)
    {
        Arm(timeout, settings);
        var response = await Guard(http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token), settings, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            string text;
            try { text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested) { text = ""; }
            throw HttpError(response.StatusCode, response.ReasonPhrase, text);
        }
    }

    internal static AssistantException HttpError(HttpStatusCode status, string? reason, string body)
    {
        var message = ProviderMessage(body);
        var hint = (int)status switch
        {
            401 or 403 => " Check the API key.",
            404 => " Check the model and the base URL.",
            429 => " Rate limited or out of quota: wait and try again, or check the plan.",
            >= 500 => " The provider had a problem: try again later.",
            _ => "",
        };
        var head = $"{(int)status} {(string.IsNullOrEmpty(reason) ? status.ToString() : reason)}";
        return new AssistantException(message is null ? head + "." + hint : $"{head}: {message.TrimEnd('.')}.{hint}", status);
    }

    /// <summary>The error text of an OpenAI-style (<c>{"error":{"message"}}</c>), Anthropic, Ollama (<c>{"error":"..."}</c>) or plain
    /// <c>{"message"}</c> body; a short non-HTML text body as is; else null.</summary>
    static string? ProviderMessage(string body)
    {
        body = body.Trim();
        if (body.Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("error", out var error)) return ErrorText(error);
            return root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        }
        catch (JsonException)
        {
            return body.Length <= 300 && body[0] != '<' ? body : null;
        }
    }

    static string? ErrorText(JsonElement error) => error.ValueKind switch
    {
        JsonValueKind.String => error.GetString(),
        JsonValueKind.Object when error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String => m.GetString(),
        _ => error.ToString(),
    };

    static (string? Text, bool Done) OpenAIDelta(SseEvent e)
    {
        if (e.Data == "[DONE]") return (null, true);
        using var doc = Parse(e.Data);
        if (doc.RootElement is not { ValueKind: JsonValueKind.Object } root) return (null, false);
        if (root.TryGetProperty("error", out var error)) throw new AssistantException("The provider reported an error: " + ErrorText(error));
        return root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0
            && choices[0] is { ValueKind: JsonValueKind.Object } choice && choice.TryGetProperty("delta", out var delta)
            && delta.ValueKind == JsonValueKind.Object && delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
            ? (content.GetString(), false)
            : (null, false);
    }

    static (string? Text, bool Done) AnthropicDelta(SseEvent e)
    {
        switch (e.Type)
        {
            case "message_stop":
                return (null, true);
            case "content_block_delta":
            {
                using var doc = Parse(e.Data);
                return doc.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("delta", out var delta)
                    && delta.ValueKind == JsonValueKind.Object && delta.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String
                    ? (text.GetString(), false)
                    : (null, false); // e.g. a thinking or tool-input delta
            }
            case "error":
            {
                using var doc = Parse(e.Data);
                var root = doc.RootElement;
                var message = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error) ? ErrorText(error) : e.Data;
                throw new AssistantException("The provider reported an error: " + message);
            }
            default:
                return (null, false); // message_start, content_block_start/stop, message_delta, ping
        }
    }

    static JsonDocument Parse(string json)
    {
        try { return JsonDocument.Parse(json); }
        catch (JsonException e) { throw new AssistantException("The provider sent a reply that isn't valid JSON.", null, e); }
    }

    static ReadOnlyMemoryContent ChatBody(AssistantSettings s, IReadOnlyList<AssistantMessage> messages, string? system, bool anthropic)
    {
        var model = s.EffectiveModel;
        if (model.Length == 0) throw new AssistantException("Choose a model in the assistant settings.");
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("model", model);
            w.WriteBoolean("stream", true);
            // NOTE: api.openai.com's newer models reject max_tokens, while other compatible servers may not know max_completion_tokens;
            // chosen by host. Upgrade path: a per-settings field name if a gateway needs the other one.
            var openAI = !anthropic && Uri.TryCreate(s.EffectiveBaseUrl, UriKind.Absolute, out var uri) && uri.Host == "api.openai.com";
            w.WriteNumber(openAI ? "max_completion_tokens" : "max_tokens", s.MaxTokens);
            if (s.Temperature is { } temperature) w.WriteNumber("temperature", temperature);
            if (anthropic && !string.IsNullOrEmpty(system)) w.WriteString("system", system);
            w.WriteStartArray("messages");
            if (!anthropic && !string.IsNullOrEmpty(system)) Message(w, "system", system);
            foreach (var m in messages) Message(w, m.Role == AssistantRole.Assistant ? "assistant" : "user", m.Content);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        var content = new ReadOnlyMemoryContent(buffer.WrittenMemory);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;

        static void Message(Utf8JsonWriter w, string role, string text)
        {
            w.WriteStartObject();
            w.WriteString("role", role);
            w.WriteString("content", text);
            w.WriteEndObject();
        }
    }

    static void Authorize(HttpRequestMessage request, AssistantSettings s, string? apiKey)
    {
        var key = apiKey?.Trim() ?? "";
        if (s.Provider == AssistantProvider.Anthropic)
        {
            if (key.Length > 0) request.Headers.TryAddWithoutValidation("x-api-key", key);
            request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        }
        else if (key.Length > 0) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
    }

    static Uri Endpoint(AssistantSettings s, string path) =>
        Uri.TryCreate(s.EffectiveBaseUrl + "/" + path, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri
            : throw new AssistantException($"The base URL \"{s.EffectiveBaseUrl}\" is not an http(s) URL.");

    static void Arm(CancellationTokenSource timeout, AssistantSettings s) =>
        timeout.CancelAfter(s.TimeoutSeconds > 0 ? TimeSpan.FromSeconds(s.TimeoutSeconds) : Timeout.InfiniteTimeSpan);

    /// <summary>Awaits <paramref name="task"/>, turning timeouts and network failures into <see cref="AssistantException"/>s.</summary>
    static ValueTask<T> Guard<T>(Task<T> task, AssistantSettings s, CancellationToken ct) => Guard(new ValueTask<T>(task), s, ct);

    /// <inheritdoc cref="Guard{T}(Task{T}, AssistantSettings, CancellationToken)"/>
    static async ValueTask<T> Guard<T>(ValueTask<T> task, AssistantSettings s, CancellationToken ct)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new AssistantException($"No reply from {Host(s)} within {s.TimeoutSeconds} s.", null, e);
        }
        catch (HttpRequestException e)
        {
            var local = Uri.TryCreate(s.EffectiveBaseUrl, UriKind.Absolute, out var uri) && uri.IsLoopback;
            var hint = local && e.HttpRequestError == HttpRequestError.ConnectionError ? " Is Ollama (or the local model server) running?" : "";
            throw new AssistantException($"Could not reach {Host(s)}: {e.Message}{hint}", e.StatusCode, e);
        }
        catch (IOException e)
        {
            throw new AssistantException($"The connection to {Host(s)} was lost: {e.Message}", null, e);
        }
    }

    static string Host(AssistantSettings s) =>
        Uri.TryCreate(s.EffectiveBaseUrl, UriKind.Absolute, out var uri) ? uri.Authority : s.EffectiveBaseUrl;
}
