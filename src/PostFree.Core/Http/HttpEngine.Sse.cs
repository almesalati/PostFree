using System.Net;
using PostFree.Core.Model;

namespace PostFree.Core.Http;

/// <summary>Opening server-sent event streams (read by <see cref="SseSession"/>).</summary>
public sealed partial class HttpEngine
{
    /// <summary>
    /// Sends <paramref name="request"/> (its method, URL, headers, body and auth, resolved as <see cref="SendAsync(RequestItem, VariableContext, CancellationToken)"/>
    /// does) with <c>Accept: text/event-stream</c> unless the request sets Accept, and returns once the response headers arrive:
    /// the request timeout covers only that. The caller reads and disposes the response, then <c>Owned</c> (a per-request client
    /// for Digest/NTLM, else null). <paramref name="lastEventId"/>, when given, replaces any Last-Event-ID header.
    /// </summary>
    // NOTE: mirrors the request build of SendAsync (kept apart so both can change independently); share one builder if they drift.
    internal async Task<(HttpResponseMessage Response, HttpClient? Owned)> OpenEventStreamAsync(
        RequestItem request, VariableContext vars, string? lastEventId, CancellationToken ct)
    {
        var options = Options.With(request.Settings);
        var auth = request.EffectiveAuth();
        CheckLocalFiles(request.Body);
        using var msg = new HttpRequestMessage(new HttpMethod(request.Method), WithQueryAuth(vars.Resolve(request.UrlWithPathVariables()), auth, vars))
        {
            Content = BuildContent(request.Body, graphQL: false, vars, out _),
        };
        options.ApplyVersion(msg);
        foreach (var h in request.Headers.Where(h => h.Enabled && !string.IsNullOrWhiteSpace(h.Key)))
        {
            string key = vars.Resolve(h.Key), value = vars.Resolve(h.Value);
            if (msg.Headers.TryAddWithoutValidation(key, value) || msg.Content is null) continue;
            msg.Content.Headers.Remove(key);
            msg.Content.Headers.TryAddWithoutValidation(key, value);
        }
        if (!msg.Headers.Contains("Accept")) msg.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
        if (!msg.Headers.Contains("Cache-Control")) msg.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
        if (!string.IsNullOrEmpty(lastEventId))
        {
            msg.Headers.Remove("Last-Event-ID");
            msg.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = auth.Type == AuthType.OAuth2
            ? vars.AccessToken(request) is { Length: > 0 } t ? t : (await GetOAuth2TokenAsync(auth, vars, options, timeout, cached: true, ct).ConfigureAwait(false)).Token
            : null;
        if (AuthHeader(auth, vars, token) is var (name, val) && !msg.Headers.Contains(name)) msg.Headers.TryAddWithoutValidation(name, val);
        if (!msg.Headers.Contains("User-Agent")) msg.Headers.TryAddWithoutValidation("User-Agent", options.UserAgentOrDefault);
        if (options.TimeoutMs > 0) timeout.CancelAfter(options.TimeoutMs);

        var client = Client(options);
        HttpClient? owned = null;
        if (_custom is null && auth.Type is AuthType.Digest or AuthType.Ntlm)
        {
            var h = CreateHandler(options);
            h.Credentials = new CredentialCache
            {
                { new Uri(msg.RequestUri!.GetLeftPart(UriPartial.Authority)), auth.Type == AuthType.Digest ? "Digest" : "NTLM", new NetworkCredential(
                    vars.Resolve(auth.Get(AuthKeys.Username)), vars.Resolve(auth.Get(AuthKeys.Password)), vars.Resolve(auth.Get(AuthKeys.Domain))) },
            };
            client = owned = new HttpClient(h) { Timeout = Timeout.InfiniteTimeSpan };
        }
        try
        {
            return (await client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false), owned);
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            owned?.Dispose();
            throw new HttpRequestException($"Connect timed out after {options.TimeoutMs / 1000.0:0.###} s.", new TimeoutException(ex.Message, ex));
        }
        catch
        {
            owned?.Dispose();
            throw;
        }
    }
}
