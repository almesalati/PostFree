using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using PostFree.Core.Assistant;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Storage;

public sealed record ResponseHistoryEntry(
    DateTimeOffset At,
    string Method,
    string Url,
    int Status,
    string Reason,
    double ElapsedMs,
    double? TtfbMs,
    long Size,
    List<KeyValuePair<string, string>> Headers,
    string? ContentType,
    [property: JsonPropertyOrder(1)] string Body, // written last: List reads the metadata ahead of it and stops there
    bool BodyIsBase64,
    bool BodyTruncated)
{
    /// <summary>The request behind this response; null in entries from before it was recorded. After the body in the file, so
    /// <see cref="ResponseHistory.List"/> never reads it.</summary>
    [JsonPropertyOrder(2), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public HistoryRequest? Request { get; init; }

    /// <summary>Back to a <see cref="ResponseData"/> so the normal response viewer can show it.</summary>
    public ResponseData ToResponse()
    {
        var bytes = BodyIsBase64 ? Convert.FromBase64String(Body) : Encoding.UTF8.GetBytes(Body);
        return new ResponseData(Status, Reason, Headers, bytes, TimeSpan.FromMilliseconds(ElapsedMs), ContentType)
        {
            TimeToFirstByte = TtfbMs is { } t ? TimeSpan.FromMilliseconds(t) : null,
            RequestUrl = Url,
            SentMethod = Method,
            SentHeaders = Request?.Headers,
            SentBody = Request?.Body,
        };
    }
}

/// <summary>What produced a recorded response.</summary>
/// <param name="Headers">Headers as sent, credentials masked (null: nothing reached the network).</param>
/// <param name="Body">The text body as sent (<see cref="ResponseData.SentBody"/>), secrets masked.</param>
/// <param name="Item">The request as it was in the editor, variables unresolved (workspace item JSON, without its examples, schemas
/// and description); null when its body is over <see cref="ResponseHistory.MaxBodyBytes"/>.</param>
public sealed record HistoryRequest(List<KeyValuePair<string, string>>? Headers, string? Body, JsonElement? Item)
{
    /// <summary>Resolved credentials don't go to disk: secret-named headers are masked whole, <paramref name="secrets"/> wherever they occur.</summary>
    public static HistoryRequest From(RequestItem request, ResponseData? response, IReadOnlyCollection<string> secrets)
    {
        // A form body escapes spaces as '+'.
        secrets = [.. secrets.Concat(secrets.Select(s => Uri.EscapeDataString(s).Replace("%20", "+", StringComparison.Ordinal))).Distinct()];
        var item = JsonSerializer.SerializeToNode(request, WorkspaceStore.Json)!.AsObject();
        foreach (var kept in (string[])["examples", "responseSchemas", "description"]) item.Remove(kept);
        return new(
            response?.SentHeaders is { } headers
                ? [.. headers.Select(h => KeyValuePair.Create(h.Key, AssistantPrompts.IsSecretName(h.Key) ? Prompts.Mask : Prompts.MaskSecrets(h.Value, secrets)!))]
                : null,
            Prompts.MaskSecrets(response?.SentBody, secrets),
            (request.Body.Raw?.Length ?? 0) + (request.Body.GraphQLVariables?.Length ?? 0) > ResponseHistory.MaxBodyBytes ? null : JsonSerializer.SerializeToElement(item));
    }

    /// <summary>The recorded editor state as a detached request; null when it wasn't kept.</summary>
    public RequestItem? ToRequest() => Item?.Deserialize<RequestItem>(WorkspaceStore.Json);
}

/// <summary>
/// Per-request response history, local only: .postfree/responses/&lt;requestId&gt;/&lt;utc ticks&gt;.json, newest kept.
/// One file per response so recording is a single small write.
/// </summary>
/// <param name="maxEntries">Responses kept per request (at least 1); older ones are deleted on the next <see cref="Add"/>.</param>
public sealed class ResponseHistory(string workspaceRoot, int maxEntries = ResponseHistory.MaxEntries)
{
    /// <summary>The default for <c>maxEntries</c>.</summary>
    public const int MaxEntries = 25;
    public const int MaxBodyBytes = 1024 * 1024;

    readonly string _root = Path.Combine(workspaceRoot, WorkspaceStore.LocalDir, "responses");

    string Dir(Guid requestId) => Path.Combine(_root, requestId.ToString("N"));

    public ResponseHistoryEntry Add(Guid requestId, string method, string url, ResponseData response, HistoryRequest? request = null)
    {
        var body = response.Body.AsSpan(0, Math.Min(response.Body.Length, MaxBodyBytes));
        var isText = Utf8.IsValid(body);
        var entry = new ResponseHistoryEntry(
            DateTimeOffset.UtcNow, method, url, response.StatusCode, response.ReasonPhrase,
            response.Elapsed.TotalMilliseconds, response.TimeToFirstByte?.TotalMilliseconds, response.Body.LongLength,
            [.. response.Headers], response.ContentType,
            isText ? Encoding.UTF8.GetString(body) : Convert.ToBase64String(body), !isText,
            response.Body.Length > MaxBodyBytes) { Request = request };

        var dir = Dir(requestId);
        Directory.CreateDirectory(dir);
        WorkspaceStore.WriteAtomic(Path.Combine(dir, $"{entry.At.UtcTicks:D19}.json"), JsonSerializer.SerializeToUtf8Bytes(entry, Write));
        foreach (var old in Files(dir).Skip(Math.Max(1, maxEntries))) File.Delete(old);
        return entry;
    }

    /// <summary>
    /// Newest first, metadata only: <see cref="ResponseHistoryEntry.Body"/> is empty (up to 1 MB each is skipped, not read into a
    /// string); <see cref="Load"/> reads one entry in full. Unreadable entries are skipped.
    /// </summary>
    public IReadOnlyList<ResponseHistoryEntry> List(Guid requestId)
    {
        var dir = Dir(requestId);
        if (!Directory.Exists(dir)) return [];
        var list = new List<ResponseHistoryEntry>();
        foreach (var file in Files(dir))
        {
            try
            {
                using var stream = File.OpenRead(file);
                if ((ReadHead(stream) ?? JsonSerializer.Deserialize<Metadata>(Rewound(stream))) is { } m)
                    list.Add(new(m.At, m.Method, m.Url, m.Status, m.Reason, m.ElapsedMs, m.TtfbMs, m.Size, m.Headers, m.ContentType, "", m.BodyIsBase64, m.BodyTruncated));
            }
            catch (Exception ex) when (ex is JsonException or IOException) { } // NOTE: a corrupt entry just drops out of the list
        }
        return list;

        static Stream Rewound(Stream s)
        {
            s.Position = 0;
            return s;
        }
    }

    /// <summary>Relaxed escaping: a JSON body is stored as its text (the default writes every quote as a six-character Unicode
    /// escape, nearly doubling a JSON body).</summary>
    static readonly JsonSerializerOptions Write = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // NOTE: metadata past the first 16 KB (very large headers) takes the full read; read on in chunks if such entries are common.
    const int HeadBytes = 16 * 1024;

    /// <summary>
    /// The metadata of an entry written with its body last (<see cref="Add"/>), read from the start of the file only: the members
    /// before "Body", closed into an object. Null for an older entry (body ahead of the flags) or metadata over 16 KB, which
    /// <see cref="List"/> reads in full.
    /// </summary>
    static Metadata? ReadHead(Stream stream)
    {
        var buffer = new byte[HeadBytes];
        var length = stream.ReadAtLeast(buffer, HeadBytes, throwOnEndOfStream: false);
        var reader = new Utf8JsonReader(buffer.AsSpan(0, length), isFinalBlock: length < HeadBytes, default);
        var flags = false;
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;
            if (reader.ValueTextEquals("BodyIsBase64"u8)) flags = true;
            else if (reader.ValueTextEquals("Body"u8))
            {
                var start = (int)reader.TokenStartIndex;
                if (!flags || buffer[start - 1] != (byte)',') return null;
                buffer[start - 1] = (byte)'}'; // the comma ahead of "Body" (written compact)
                return JsonSerializer.Deserialize<Metadata>(buffer.AsSpan(0, start));
            }
        }
        return null;
    }

    /// <summary><paramref name="entry"/> (from <see cref="List"/>) with its body; null when it is gone or unreadable.</summary>
    public ResponseHistoryEntry? Load(Guid requestId, ResponseHistoryEntry entry)
    {
        try { return JsonSerializer.Deserialize<ResponseHistoryEntry>(File.ReadAllBytes(Path.Combine(Dir(requestId), $"{entry.At.UtcTicks:D19}.json"))); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>An entry file without its body: the serializer skips the Body value instead of materializing it.</summary>
    sealed record Metadata(
        DateTimeOffset At, string Method, string Url, int Status, string Reason, double ElapsedMs, double? TtfbMs, long Size,
        List<KeyValuePair<string, string>> Headers, string? ContentType, bool BodyIsBase64, bool BodyTruncated);

    public void Delete(Guid requestId, ResponseHistoryEntry entry) =>
        File.Delete(Path.Combine(Dir(requestId), $"{entry.At.UtcTicks:D19}.json"));

    public void Clear(Guid requestId)
    {
        if (Directory.Exists(Dir(requestId))) Directory.Delete(Dir(requestId), recursive: true);
    }

    /// <summary>Deletes the saved responses of every request in the workspace.</summary>
    public void ClearAll()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    static IEnumerable<string> Files(string dir) =>
        Directory.EnumerateFiles(dir, "*.json").OrderByDescending(Path.GetFileName, StringComparer.Ordinal);
}
