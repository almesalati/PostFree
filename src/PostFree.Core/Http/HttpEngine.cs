using System.Diagnostics;
using System.Net;
using System.Text;
using PostFree.Core.Model;

namespace PostFree.Core.Http;

public sealed record ResponseData(
    int StatusCode,
    string ReasonPhrase,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    byte[] Body,
    TimeSpan Elapsed,
    string? ContentType)
{
    public string BodyText => Encoding.UTF8.GetString(Body);
}

/// <summary>Sends Http/GraphQL requests. One instance per workspace (owns the cookie jar).</summary>
public sealed class HttpEngine(CookieContainer cookies, HttpMessageHandler? handler = null)
{
    // ponytail: minimal stub (method/url/headers/raw body). Auth, forms, GraphQL, cookies persistence land in the HTTP-engine work.
    readonly HttpClient _client = new(handler ?? new SocketsHttpHandler { CookieContainer = cookies, UseCookies = true }) { Timeout = Timeout.InfiniteTimeSpan };

    public CookieContainer Cookies { get; } = cookies;

    public async Task<ResponseData> SendAsync(RequestItem request, VariableContext vars, CancellationToken ct = default)
    {
        using var msg = new HttpRequestMessage(new HttpMethod(request.Method), vars.Resolve(request.Url));
        if (request.Body.Mode is BodyMode.Raw or BodyMode.Json)
            msg.Content = new StringContent(vars.Resolve(request.Body.Raw), Encoding.UTF8,
                request.Body.ContentType ?? (request.Body.Mode == BodyMode.Json ? "application/json" : "text/plain"));
        foreach (var h in request.Headers.Where(h => h.Enabled))
            if (!msg.Headers.TryAddWithoutValidation(vars.Resolve(h.Key), vars.Resolve(h.Value)))
                msg.Content?.Headers.TryAddWithoutValidation(vars.Resolve(h.Key), vars.Resolve(h.Value));

        var sw = Stopwatch.StartNew();
        using var res = await _client.SendAsync(msg, ct);
        var body = await res.Content.ReadAsByteArrayAsync(ct);
        sw.Stop();
        var headers = res.Headers.Concat(res.Content.Headers)
            .SelectMany(h => h.Value.Select(v => KeyValuePair.Create(h.Key, v))).ToList();
        return new ResponseData((int)res.StatusCode, res.ReasonPhrase ?? "", headers, body, sw.Elapsed, res.Content.Headers.ContentType?.ToString());
    }
}
