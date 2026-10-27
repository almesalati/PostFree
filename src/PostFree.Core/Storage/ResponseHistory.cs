using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using PostFree.Core.Http;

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
    string Body,
    bool BodyIsBase64,
    bool BodyTruncated)
{
    /// <summary>Back to a <see cref="ResponseData"/> so the normal response viewer can show it.</summary>
    public ResponseData ToResponse()
    {
        var bytes = BodyIsBase64 ? Convert.FromBase64String(Body) : Encoding.UTF8.GetBytes(Body);
        return new ResponseData(Status, Reason, Headers, bytes, TimeSpan.FromMilliseconds(ElapsedMs), ContentType)
        {
            TimeToFirstByte = TtfbMs is { } t ? TimeSpan.FromMilliseconds(t) : null,
        };
    }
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

    public ResponseHistoryEntry Add(Guid requestId, string method, string url, ResponseData response)
    {
        var body = response.Body.AsSpan(0, Math.Min(response.Body.Length, MaxBodyBytes));
        var isText = Utf8.IsValid(body);
        var entry = new ResponseHistoryEntry(
            DateTimeOffset.UtcNow, method, url, response.StatusCode, response.ReasonPhrase,
            response.Elapsed.TotalMilliseconds, response.TimeToFirstByte?.TotalMilliseconds, response.Body.LongLength,
            [.. response.Headers], response.ContentType,
            isText ? Encoding.UTF8.GetString(body) : Convert.ToBase64String(body), !isText,
            response.Body.Length > MaxBodyBytes);

        var dir = Dir(requestId);
        Directory.CreateDirectory(dir);
        WorkspaceStore.WriteAtomic(Path.Combine(dir, $"{entry.At.UtcTicks:D19}.json"), JsonSerializer.SerializeToUtf8Bytes(entry));
        foreach (var old in Files(dir).Skip(Math.Max(1, maxEntries))) File.Delete(old);
        return entry;
    }

    /// <summary>Newest first. Unreadable entries are skipped.</summary>
    public IReadOnlyList<ResponseHistoryEntry> List(Guid requestId)
    {
        var dir = Dir(requestId);
        if (!Directory.Exists(dir)) return [];
        var list = new List<ResponseHistoryEntry>();
        foreach (var file in Files(dir))
        {
            try { if (JsonSerializer.Deserialize<ResponseHistoryEntry>(File.ReadAllBytes(file)) is { } e) list.Add(e); }
            catch (Exception ex) when (ex is JsonException or IOException) { } // NOTE: a corrupt entry just drops out of the list
        }
        return list;
    }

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
