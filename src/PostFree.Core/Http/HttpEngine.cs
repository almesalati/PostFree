using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;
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
    /// <summary>Time until the response headers arrived (server think time + network); <see cref="Elapsed"/> includes the body download.</summary>
    public TimeSpan? TimeToFirstByte { get; init; }
    /// <summary>The request URL as resolved for this send (before a query API key is appended), so callers needn't resolve it again.</summary>
    public string? RequestUrl { get; init; }
    /// <summary>The method as sent (GraphQL is always POST). Null for responses not produced by <see cref="HttpEngine.SendAsync(RequestItem, VariableContext, CancellationToken)"/>.</summary>
    public string? SentMethod { get; init; }
    /// <summary>The final request headers as sent: the request's, auth, User-Agent, cookies added by the jar and the body's content headers.
    /// Taken after the send, so a redirect's changes (such as a dropped Authorization header) show.</summary>
    public IReadOnlyList<KeyValuePair<string, string>>? SentHeaders { get; init; }
    /// <summary>The body as sent when it is text (raw, JSON, GraphQL, URL-encoded form) of at most <see cref="HttpEngine.MaxSentBody"/> UTF-8 bytes;
    /// a short description for multipart ("multipart/form-data, 3 parts") and file bodies ("file photo.png"); null for no body or a larger text body.</summary>
    public string? SentBody { get; init; }
}

/// <summary>A fetched OAuth2 access token. <see cref="ExpiresAt"/> is null when the token response had no <c>expires_in</c>.</summary>
public sealed record OAuth2Token(string Token, DateTimeOffset FetchedAt, DateTimeOffset? ExpiresAt)
{
    public bool Expired => ExpiresAt <= DateTimeOffset.UtcNow;
}

/// <summary>Sees one outgoing message just before it goes out, with everything resolved (URL, headers, auth, body), and may change it. Whoever sends
/// passes it for that one send; nothing in Core ever supplies one, so unattended runs and the server have none. The message exists only for this send, so a
/// change cannot reach the saved request. Anything but cancellation thrown here fails the send, so an implementation running untrusted code keeps its failures to itself.</summary>
/// <param name="message">The message to send. Replace its <see cref="HttpRequestMessage.Content"/> to change the body; the engine disposes the old one.</param>
/// <param name="sentBody">What <see cref="ResponseData.SentBody"/> would record: for a body that is not in memory, the only description of it.</param>
/// <param name="ct">The caller's cancellation of the send. The request's timeout starts after this returns.</param>
public delegate Task BeforeSendHook(HttpRequestMessage message, string? sentBody, CancellationToken ct);

/// <summary>Sends Http/GraphQL requests. One instance per workspace (owns the cookie jar).</summary>
public sealed partial class HttpEngine(CookieContainer cookies, HttpMessageHandler? handler = null)
{
    public const string DefaultUserAgent = "PostFree/1.0";
    /// <summary>Largest text body (UTF-8 bytes) kept in <see cref="ResponseData.SentBody"/>.</summary>
    public const int MaxSentBody = 64 * 1024;

    /// <summary>Set only for a handler passed in (tests); otherwise built from <see cref="Options"/> on demand.</summary>
    readonly HttpClient? _custom = handler is null ? null : new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    readonly Lock _gate = new();
    readonly Dictionary<HttpOptions, HttpClient> _built = [];
    readonly ConcurrentDictionary<(string TokenUrl, string ClientId, string Scope), (OAuth2Token Token, DateTimeOffset Until)> _tokens = new();

    public CookieContainer Cookies { get; } = cookies;

    /// <summary>App-wide request defaults; set by the app from Preferences. Handler-level settings (redirects, certificates,
    /// proxy) take effect on the next send. A handler passed to the constructor only gets the per-message ones (timeout, version).</summary>
    public HttpOptions Options { get; set; } = HttpOptions.Default;

    /// <summary>Sandbox limits for scripts run against this engine.</summary>
    public Scripting.ScriptOptions ScriptOptions { get; set; } = Scripting.ScriptOptions.Default;

    /// <summary>The workspace folder (holding workspace.json): scripts' file paths resolve against it. Null (server monitors, tests):
    /// scripts can't upload files.</summary>
    public string? WorkspaceRoot { get; init; }

    /// <summary>The workspace's database connections for <c>pf.sql.query</c>; null (server monitors, tests): scripts can't query databases.</summary>
    public Sql.SqlTargetResolver? SqlConnections { get; set; }

    /// <summary>False on the server (hosted monitors): a request's file body or file form parts are refused instead of being read
    /// from the server's own disk, so a workspace member can't make the server upload its files.</summary>
    public bool ReadsLocalFiles { get; init; } = true;

    void CheckLocalFiles(RequestBody body)
    {
        if (!ReadsLocalFiles && (body.Mode == BodyMode.Binary || body.Mode == BodyMode.FormData && body.Form.Any(f => f.Enabled && f.IsFile)))
            throw new InvalidOperationException("File bodies and file form parts aren't sent here: run this request in the app.");
    }

    SocketsHttpHandler CreateHandler(HttpOptions options)
    {
        var h = options.CreateHandler();
        h.CookieContainer = Cookies;
        h.UseCookies = true;
        return h;
    }

    /// <summary>The shared client for <paramref name="options"/>; rebuilt (keeping the cookie jar) when they changed.</summary>
    HttpClient Client(HttpOptions options)
    {
        if (_custom is not null) return _custom;
        lock (_gate)
        {
            if (_built.TryGetValue(options, out var built)) return built;
            // One client per distinct option set (the app's defaults, plus each request-level override in use), so a request
            // with its own redirect or certificate settings does not rebuild the shared client.
            // NOTE: evicted clients are left to the GC rather than disposed, since in-flight sends may still use them; their
            // idle pooled connections close after SocketsHttpHandler's idle timeout. Track and dispose when idle if it matters.
            if (_built.Count >= 8) _built.Clear();
            var client = new HttpClient(CreateHandler(options)) { Timeout = Timeout.InfiniteTimeSpan };
            _built[options] = client;
            return client;
        }
    }

    /// <summary>Applies <see cref="Options"/> with the request's own <see cref="RequestItem.Settings"/>. A timeout throws <see cref="HttpRequestException"/> (inner <see cref="TimeoutException"/>),
    /// so it reads as a request error; cancelling <paramref name="ct"/> still throws <see cref="OperationCanceledException"/>.</summary>
    public Task<ResponseData> SendAsync(RequestItem request, VariableContext vars, CancellationToken ct = default) => SendAsync(request, vars, null, ct);

    /// <inheritdoc cref="SendAsync(RequestItem, VariableContext, CancellationToken)"/>
    /// <param name="beforeSend">Null for no hook, which costs one null check.</param>
    public async Task<ResponseData> SendAsync(RequestItem request, VariableContext vars, BeforeSendHook? beforeSend, CancellationToken ct)
    {
        var options = Options.With(request.Settings);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try { return await SendAsync(request, vars, options, timeout, beforeSend, ct).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new HttpRequestException($"Request timed out after {options.TimeoutMs / 1000.0:0.###} s, body download included ({(request.Settings?.TimeoutMs is null ? "Preferences → Requests → Request timeout" : "the request's Settings tab")}).",
                new TimeoutException(ex.Message, ex));
        }
        catch (HttpRequestException ex) when (ex.InnerException is { } inner && ex.Message.Contains("see inner exception", StringComparison.Ordinal))
        {
            // "The SSL connection could not be established, see inner exception." says nothing; the inner one names the cause
            // (certificate chain, name mismatch, reset), which is what the response pane and Diagnosis show.
            while (inner.InnerException is { } deeper) inner = deeper;
            throw new HttpRequestException($"{ex.Message.Replace(", see inner exception.", "", StringComparison.Ordinal)}: {inner.Message}", ex.InnerException, ex.StatusCode);
        }
    }

    /// <param name="timeout">Armed for the OAuth2 token request (after any browser sign-in, which waits on the user), then re-armed for the request.</param>
    async Task<ResponseData> SendAsync(RequestItem request, VariableContext vars, HttpOptions options, CancellationTokenSource timeout, BeforeSendHook? beforeSend, CancellationToken ct)
    {
        var auth = request.EffectiveAuth();
        var resolvedUrl = vars.Resolve(request.UrlWithPathVariables());
        var url = WithQueryAuth(resolvedUrl, auth, vars);
        var graphQL = request.Kind == RequestKind.GraphQL || request.Body.Mode == BodyMode.GraphQL;
        CheckLocalFiles(request.Body);
        var content = BuildContent(request.Body, graphQL, vars, out var sentBody);
        using var msg = new HttpRequestMessage(graphQL ? HttpMethod.Post : new HttpMethod(request.Method), url) { Content = content };
        var sentMethod = msg.Method.Method;
        options.ApplyVersion(msg);

        foreach (var h in request.Headers.Where(h => h.Enabled && !string.IsNullOrWhiteSpace(h.Key)))
        {
            string key = vars.Resolve(h.Key), value = vars.Resolve(h.Value);
            if (msg.Headers.TryAddWithoutValidation(key, value) || msg.Content is null) continue;
            msg.Content.Headers.Remove(key); // user's Content-Type etc. wins over the body default
            msg.Content.Headers.TryAddWithoutValidation(key, value);
        }

        var token = auth.Type == AuthType.OAuth2
            ? vars.AccessToken(request) is { Length: > 0 } t ? t : (await GetOAuth2TokenAsync(auth, vars, options, timeout, cached: true, ct).ConfigureAwait(false)).Token
            : null;
        if (AuthHeader(auth, vars, token) is var (name, val) && !msg.Headers.Contains(name))
            msg.Headers.TryAddWithoutValidation(name, val);
        if (!msg.Headers.Contains("User-Agent")) msg.Headers.TryAddWithoutValidation("User-Agent", options.UserAgentOrDefault);
        if (options.SendNoCache && !msg.Headers.Contains("Cache-Control")) msg.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
        if (beforeSend is not null)
        {
            await beforeSend(msg, sentBody, ct).ConfigureAwait(false);
            sentMethod = msg.Method.Method;
            if (msg.RequestUri is { } changed && changed.OriginalString != url) resolvedUrl = HideQueryAuth(changed.OriginalString, auth, vars);
            if (!ReferenceEquals(msg.Content, content))
            {
                content?.Dispose();
                content = msg.Content;
                sentBody = content is ByteArrayContent ? SentText(await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false)) : null;
            }
        }
        if (options.TimeoutMs > 0) timeout.CancelAfter(options.TimeoutMs);

        var client = Client(options);
        HttpClient? perRequest = null;
        if (_custom is null && auth.Type is AuthType.Digest or AuthType.Ntlm)
        {
            // NOTE: Credentials live on the handler, so Digest/NTLM get a throwaway handler per request (no connection reuse).
            var h = CreateHandler(options);
            var prefix = new Uri(msg.RequestUri!.GetLeftPart(UriPartial.Authority));
            h.Credentials = new CredentialCache
            {
                { prefix, auth.Type == AuthType.Digest ? "Digest" : "NTLM", new NetworkCredential(
                    vars.Resolve(auth.Get(AuthKeys.Username)), vars.Resolve(auth.Get(AuthKeys.Password)), vars.Resolve(auth.Get(AuthKeys.Domain))) },
            };
            client = perRequest = new HttpClient(h) { Timeout = Timeout.InfiniteTimeSpan };
        }

        try
        {
            var sw = Stopwatch.StartNew();
            using var res = await client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var ttfb = sw.Elapsed;
            // Buffers through a pooled stream internally and returns an exactly-sized array (Body must be a byte[]).
            var body = await res.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            sw.Stop();
            var headers = res.Headers.Concat(res.Content.Headers)
                .SelectMany(h => h.Value.Select(v => KeyValuePair.Create(h.Key, v))).ToList();
            // NonValidated: the raw values as sent (parsing would split User-Agent and the like into tokens). The content's headers
            // come from our own object: a redirect to GET drops msg.Content.
            List<KeyValuePair<string, string>> sent = [];
            foreach (var h in msg.Headers.NonValidated) sent.Add(KeyValuePair.Create(h.Key, h.Value.ToString()));
            if (content is not null)
                foreach (var h in content.Headers.NonValidated) sent.Add(KeyValuePair.Create(h.Key, h.Value.ToString()));
            return new ResponseData((int)res.StatusCode, res.ReasonPhrase ?? "", headers, body, sw.Elapsed, res.Content.Headers.ContentType?.ToString())
            {
                TimeToFirstByte = ttfb,
                RequestUrl = resolvedUrl,
                SentMethod = sentMethod,
                SentHeaders = sent,
                SentBody = sentBody,
            };
        }
        finally { perRequest?.Dispose(); }
    }

    /// <param name="sent">What <see cref="ResponseData.SentBody"/> records.</param>
    HttpContent? BuildContent(RequestBody body, bool graphQL, VariableContext vars, out string? sent)
    {
        if (graphQL)
        {
            var variables = vars.Resolve(body.GraphQLVariables);
            var json = new JsonObject
            {
                ["query"] = vars.Resolve(body.Raw),
                ["variables"] = string.IsNullOrWhiteSpace(variables) ? null : JsonNode.Parse(variables),
            };
            var text = json.ToJsonString();
            sent = Capped(text);
            return new StringContent(text, Encoding.UTF8, "application/json");
        }

        var form = body.Form.Where(f => f.Enabled && !string.IsNullOrEmpty(f.Key)).ToList();
        sent = null;
        HttpContent? content;
        switch (body.Mode)
        {
            case BodyMode.Raw or BodyMode.Json:
                var raw = vars.Resolve(body.Raw);
                sent = Capped(raw);
                content = new StringContent(raw, Encoding.UTF8, body.Mode == BodyMode.Json ? "application/json" : "text/plain");
                break;
            case BodyMode.FormUrlEncoded:
                var pairs = form.Select(f => KeyValuePair.Create(vars.Resolve(f.Key), vars.Resolve(f.Value))).ToList();
                // The same encoding FormUrlEncodedContent writes.
                static string Enc(string s) => Uri.EscapeDataString(s).Replace("%20", "+", StringComparison.Ordinal);
                sent = Capped(string.Join('&', pairs.Select(p => Enc(p.Key) + "=" + Enc(p.Value))));
                content = new FormUrlEncodedContent(pairs);
                break;
            case BodyMode.FormData:
                sent = $"multipart/form-data, {form.Count} part{(form.Count == 1 ? "" : "s")}";
                content = Multipart(form, vars);
                break;
            case BodyMode.Binary:
                var path = FilePath(body.FilePath, vars);
                content = FileContent(path, "application/octet-stream");
                sent = "file " + Path.GetFileName(path);
                break;
            default:
                content = null;
                break;
        }
        if (content is not null && !string.IsNullOrWhiteSpace(body.ContentType) && body.Mode is BodyMode.Raw or BodyMode.Json or BodyMode.Binary)
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(vars.Resolve(body.ContentType));
        return content;
    }

    static string? Capped(string text) =>
        text.Length <= MaxSentBody && (text.Length <= MaxSentBody / 3 || Encoding.UTF8.GetByteCount(text) <= MaxSentBody) ? text : null;

    /// <summary>What a hook's replacement body records in <see cref="ResponseData.SentBody"/>.</summary>
    static string? SentText(byte[] body)
    {
        if (body.Length == 0) return null;
        try { return body.Length <= MaxSentBody ? StrictUtf8.GetString(body) : null; }
        catch (DecoderFallbackException) { return $"binary, {body.Length:N0} bytes"; }
    }

    static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>A query API key is left out of <see cref="ResponseData.RequestUrl"/>, which the console and the history show. A URL a hook rewrote may still hold it, so its value is masked.</summary>
    static string HideQueryAuth(string url, AuthConfig auth, VariableContext vars)
    {
        if (auth.Type != AuthType.ApiKey || !IsQueryApiKey(auth, vars) || vars.Resolve(auth.Get(AuthKeys.Value)) is not { Length: > 0 } value) return url;
        return url.Replace(Uri.EscapeDataString(value), Prompts.Mask, StringComparison.Ordinal).Replace(value, Prompts.Mask, StringComparison.Ordinal);
    }

    /// <summary>One part per enabled field, in row order; repeat a key for several files under one name.</summary>
    MultipartFormDataContent Multipart(List<KeyValue> form, VariableContext vars)
    {
        var mp = new MultipartFormDataContent(); // generates the boundary and the multipart Content-Type
        foreach (var f in form)
        {
            string key = vars.Resolve(f.Key), value = vars.Resolve(f.Value), type = vars.Resolve(f.ContentType);
            if (f.IsFile && FilePath(f.Value, vars) is var path) { mp.Add(FileContent(path, type), key, Path.GetFileName(path)); continue; }
            var text = new StringContent(value);
            if (type.Length > 0) SetContentType(text, type);
            mp.Add(text, key);
        }
        return mp;
    }

    /// <summary>Streams the file from disk while sending (never read into memory).</summary>
    /// <summary>The file to read for a request's file path. A path that reads a variable a script set in this context is checked like
    /// a script's own file (<see cref="Scripting.ScriptFiles"/>), so a script can't point the user's file part at another file.</summary>
    // Environment values a script wrote in an earlier run count too: local state keeps their mark (LocalState.ScriptSet).
    string FilePath(string? raw, VariableContext vars)
    {
        var path = vars.Resolve(raw);
        return vars.UsesScriptWritten(raw)
            ? Scripting.ScriptFiles.Resolve(path, WorkspaceRoot, ScriptOptions.AllowFilesOutsideWorkspace, "A file path using a variable set by a script")
            : path;
    }

    static StreamContent FileContent(string path, string? contentType)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"File not found: {path}", path);
        var content = new StreamContent(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan), 81920);
        SetContentType(content, string.IsNullOrWhiteSpace(contentType) ? GuessContentType(path) : contentType);
        return content;
    }

    // NOTE: a small map of common types; any other extension is sent as application/octet-stream. Grow the map as needed.
    static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".json"] = "application/json", [".xml"] = "application/xml", [".txt"] = "text/plain", [".csv"] = "text/csv",
        [".html"] = "text/html", [".htm"] = "text/html", [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif", [".webp"] = "image/webp", [".svg"] = "image/svg+xml", [".pdf"] = "application/pdf",
        [".zip"] = "application/zip", [".gz"] = "application/gzip", [".mp4"] = "video/mp4", [".mp3"] = "audio/mpeg",
        [".wasm"] = "application/wasm", [".proto"] = "text/plain", [".yaml"] = "application/yaml", [".yml"] = "application/yaml",
    };

    /// <summary>A form-data file part's Content-Type from its extension.</summary>
    internal static string GuessContentType(string path) => ContentTypes.GetValueOrDefault(Path.GetExtension(path), "application/octet-stream");

    static void SetContentType(HttpContent content, string type)
    {
        if (MediaTypeHeaderValue.TryParse(type, out var parsed)) content.Headers.ContentType = parsed;
        else
        {
            content.Headers.Remove("Content-Type");
            content.Headers.TryAddWithoutValidation("Content-Type", type);
        }
    }

    /// <summary>Header-style auth (Basic, Bearer, ApiKey-in-header, OAuth2 with a token). Null for none/handler-based auth.</summary>
    internal static (string Name, string Value)? AuthHeader(AuthConfig auth, VariableContext vars, string? oauthToken)
    {
        string V(string key) => vars.Resolve(auth.Get(key));
        return auth.Type switch
        {
            AuthType.Basic => ("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{V(AuthKeys.Username)}:{V(AuthKeys.Password)}"))),
            AuthType.Bearer => ("Authorization", "Bearer " + V(AuthKeys.Token)),
            AuthType.ApiKey when !IsQueryApiKey(auth, vars) && V(AuthKeys.Key) is { Length: > 0 } key => (key, V(AuthKeys.Value)),
            AuthType.OAuth2 when !string.IsNullOrEmpty(oauthToken) => ("Authorization", "Bearer " + oauthToken),
            _ => null,
        };
    }

    internal static string WithQueryAuth(string url, AuthConfig auth, VariableContext vars)
    {
        if (auth.Type != AuthType.ApiKey || !IsQueryApiKey(auth, vars) || vars.Resolve(auth.Get(AuthKeys.Key)) is not { Length: > 0 } key) return url;
        var pair = Uri.EscapeDataString(key) + "=" + Uri.EscapeDataString(vars.Resolve(auth.Get(AuthKeys.Value)));
        var hash = url.IndexOf('#');
        var (head, fragment) = hash < 0 ? (url, "") : (url[..hash], url[hash..]);
        return head + (head.Contains('?') ? "&" : "?") + pair + fragment;
    }

    static bool IsQueryApiKey(AuthConfig auth, VariableContext vars) => string.Equals(vars.Resolve(auth.Get(AuthKeys.In)).Trim(), "query", StringComparison.OrdinalIgnoreCase);

    /// <summary>Fetches an OAuth2 access token (client_credentials, password, or authorization_code + PKCE via the system browser).
    /// Always requests a new one, outside the in-memory cache that sends without an access token use (per tokenUrl, clientId, scope, until it expires).</summary>
    public Task<OAuth2Token> GetOAuth2TokenAsync(AuthConfig auth, VariableContext vars, CancellationToken ct = default) =>
        GetOAuth2TokenAsync(auth, vars, Options, null, cached: false, ct);

    /// <param name="timeout">When given, armed for the token request only (linked to <paramref name="ct"/>).</param>
    async Task<OAuth2Token> GetOAuth2TokenAsync(AuthConfig auth, VariableContext vars, HttpOptions options, CancellationTokenSource? timeout, bool cached, CancellationToken ct)
    {
        string V(string key) => vars.Resolve(auth.Get(key));
        var cacheKey = (V(AuthKeys.TokenUrl), V(AuthKeys.ClientId), V(AuthKeys.Scope));
        if (cached && _tokens.TryGetValue(cacheKey, out var hit) && hit.Until > DateTimeOffset.UtcNow) return hit.Token;

        var grant = V(AuthKeys.GrantType) is { Length: > 0 } g ? g : "client_credentials";
        var form = new Dictionary<string, string> { ["grant_type"] = grant, ["client_id"] = cacheKey.Item2 };
        if (V(AuthKeys.ClientSecret) is { Length: > 0 } secret) form["client_secret"] = secret;
        if (cacheKey.Item3.Length > 0) form["scope"] = cacheKey.Item3;
        switch (grant)
        {
            case "password":
                form["username"] = V(AuthKeys.Username);
                form["password"] = V(AuthKeys.Password);
                break;
            case "authorization_code":
                var (code, verifier, redirect) = await AuthorizeInBrowserAsync(V(AuthKeys.AuthUrl), cacheKey.Item2, cacheKey.Item3, V(AuthKeys.RedirectUri), ct).ConfigureAwait(false);
                form["code"] = code;
                form["code_verifier"] = verifier;
                form["redirect_uri"] = redirect;
                break;
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, cacheKey.Item1) { Content = new FormUrlEncodedContent(form) };
        req.Headers.Accept.ParseAdd("application/json");
        if (timeout is not null && options.TimeoutMs > 0) timeout.CancelAfter(options.TimeoutMs);
        var sendCt = timeout?.Token ?? ct;
        using var res = await Client(options).SendAsync(req, sendCt).ConfigureAwait(false);
        var text = await res.Content.ReadAsStringAsync(sendCt).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"Token request failed ({(int)res.StatusCode}): {text}", null, res.StatusCode);

        using var doc = JsonDocument.Parse(text);
        var token = doc.RootElement.TryGetProperty("access_token", out var at) ? at.GetString() : null;
        if (string.IsNullOrEmpty(token)) throw new HttpRequestException($"Token response has no access_token: {text}");
        double? seconds = doc.RootElement.TryGetProperty("expires_in", out var ei)
            ? ei.ValueKind == JsonValueKind.Number ? ei.GetDouble() : double.TryParse(ei.GetString(), CultureInfo.InvariantCulture, out var s) ? s : null
            : null;
        var now = DateTimeOffset.UtcNow;
        var result = new OAuth2Token(token, now, seconds is { } sec ? now.AddSeconds(sec - 30) : null); // 30 s early: no send with a just-expired token
        if (cached) _tokens[cacheKey] = (result, result.ExpiresAt ?? now.AddSeconds(3600 - 30));
        return result;
    }

    static async Task<(string Code, string Verifier, string RedirectUri)> AuthorizeInBrowserAsync(
        string authUrl, string clientId, string scope, string redirectUri, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(redirectUri)) redirectUri = $"http://127.0.0.1:{FreePort()}/callback";
        var redirect = new Uri(redirectUri);
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));
        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code", ["client_id"] = clientId, ["redirect_uri"] = redirectUri, ["state"] = state,
            ["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))), ["code_challenge_method"] = "S256",
        };
        if (scope.Length > 0) query["scope"] = scope;

        using var listener = new HttpListener();
        listener.Prefixes.Add($"{redirect.Scheme}://{redirect.Authority}/");
        listener.Start();
        var url = authUrl + (authUrl.Contains('?') ? "&" : "?") + string.Join("&", query.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();

        while (true)
        {
            var ctx = await listener.GetContextAsync().WaitAsync(ct).ConfigureAwait(false);
            var q = HttpUtility.ParseQueryString(ctx.Request.Url?.Query ?? "");
            var (code, error) = (q["code"], q["error"]);
            if (code is null && error is null) { ctx.Response.StatusCode = 404; ctx.Response.Close(); continue; } // favicon etc.

            var page = Encoding.UTF8.GetBytes(error is null ? "Signed in. You can close this window." : $"Authorization failed: {error}");
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            await ctx.Response.OutputStream.WriteAsync(page, ct).ConfigureAwait(false);
            ctx.Response.Close();
            if (error is not null) throw new HttpRequestException($"OAuth2 authorization failed: {error} {q["error_description"]}");
            if (q["state"] != state) throw new HttpRequestException("OAuth2 state mismatch.");
            return (code!, verifier, redirectUri);
        }
    }

    static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
