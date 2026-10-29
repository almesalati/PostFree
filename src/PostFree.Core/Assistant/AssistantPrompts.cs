using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Assistant;

/// <summary>
/// Builds the prompts for the assistant's actions on a request and its response. Privacy rules, applied by every builder:
/// <list type="bullet">
/// <item>The request is described as authored: <c>{{variables}}</c> are never resolved, so environment and secret values never
/// reach a prompt. Resolved data (<see cref="ResponseData.RequestUrl"/>, <see cref="ResponseData.SentHeaders"/>) is not used.</item>
/// <item>Values of headers, query params and form fields whose name looks secret (<see cref="IsSecretName"/>: Authorization,
/// Proxy-Authorization, Cookie, Set-Cookie, X-Api-Key, anything with key/token/secret/auth/session/password...) become
/// <see cref="Redacted"/>; the names are kept. A value that is only a variable reference (<c>{{token}}</c>, <c>Bearer {{token}}</c>)
/// is kept, since it holds nothing secret. URL user-info is masked.</item>
/// <item>Auth config shows its type and only the non-secret fields (username, header name, URLs, scope, client id...).</item>
/// <item>Bodies, console lines, error text and free text the user types get <see cref="RedactText"/> (secret-named
/// <c>"name": value</c> / <c>name=value</c> pairs, <c>Bearer</c>/<c>Basic</c> credentials) and are cut to <see cref="MaxBodyChars"/>
/// with a note saying so. Binary bodies are described, not included. Scripts are not included (they may hold literal secrets).</item>
/// </list>
/// The replies of <see cref="GenerateTests"/>, <see cref="WritePreRequestScript"/> and <see cref="GenerateRequest"/> are one fenced
/// code block: take it with <see cref="ExtractCode"/>.
/// </summary>
public static partial class AssistantPrompts
{
    public const string Redacted = "<redacted>";
    /// <summary>Largest body (characters; bytes for response bodies) put in a prompt.</summary>
    public const int MaxBodyChars = 16 * 1024;
    const int MaxConsoleLines = 50, MaxLineChars = 500;

    const string Preamble =
        "You are the assistant built into PostFree, an offline-first API client. Be concise and practical. " +
        "In the request and response details you are given, values shown as " + Redacted + " were masked for privacy and long bodies " +
        "may be truncated: never guess masked values or treat them as real data. Text like {{name}} is a PostFree variable, resolved " +
        "when the request is sent; keep such references as written.\n\n";

    const string ScriptApi =
        """
        PostFree scripts are JavaScript with a Postman-compatible API:
        - pm.test(name, fn) records a test; pm.expect(value) starts a Chai BDD chain (to.equal, to.eql, to.be.a/an, to.have.property, to.include, to.be.above, to.have.lengthOf, to.match, ...).
        - pm.response (post-response): code, status, responseTime, responseSize, headers.get(name), text(), json(), to.have.status(n), to.have.header(name), to.be.ok.
        - pm.request: url, method, headers (add, upsert, remove), body; changes made by a pre-request script are sent.
        - Variables: pm.environment, pm.collectionVariables, pm.globals, pm.iterationData and pm.variables (every scope, narrowest wins), each with get, set, has, unset. {{name}} in request fields resolves a variable at send time.
        - pm.sendRequest(urlOrOptions, callback) sends another request; without a callback it returns a promise of the response.
        - pm.visualizer.set(template, data), pm.execution.setNextRequest(name), console.log, btoa, atob, CryptoJS (hashes, HMAC, AES, PBKDF2, enc.*), _ (lodash), require('crypto-js' | 'lodash' | 'moment' | 'uuid'), and pm.crypto (hash, hmac, randomBytes, uuid, aesGcmEncrypt/Decrypt, rsaEncrypt/Decrypt/Sign/Verify, ecSign/ecVerify, jwt.sign/decode/verify).

        """;

    /// <summary>A post-response test script for the response. Reply: only JavaScript, one fenced block.</summary>
    public static AssistantPrompt GenerateTests(RequestItem request, ResponseData response) => Single(
        Preamble + ScriptApi +
        "Write a post-response test script for the request and response below. Cover the status code, important headers (such as " +
        "Content-Type), the shape of the body (types of the key fields, arrays and their items) and key values that look stable. " +
        "Use pm.test with clear names, pm.expect and pm.response.json(). Check masked or volatile values (ids, timestamps, tokens) " +
        "by type, never literally. Reply with ONLY the JavaScript in one ```javascript fenced block, no explanation.",
        Describe(request, response));

    /// <summary>A pre-request script doing <paramref name="instruction"/>. Reply: only JavaScript, one fenced block.</summary>
    public static AssistantPrompt WritePreRequestScript(RequestItem request, string instruction) => Single(
        Preamble + ScriptApi +
        "Write a pre-request script for the request below: it runs before the request is sent and can change pm.request and set " +
        "variables. Reply with ONLY the JavaScript in one ```javascript fenced block, no explanation.",
        "Task: " + Cut(RedactText(instruction)) + "\n\n" + Describe(request, null));

    /// <summary>Why the request failed and how to fix it: from the error response, or the <paramref name="error"/> text when no
    /// response came back, plus the last script console lines.</summary>
    public static AssistantPrompt ExplainError(RequestItem request, ResponseData? response, string? error, IReadOnlyList<string>? console)
    {
        var sb = new StringBuilder(Describe(request, response));
        if (!string.IsNullOrWhiteSpace(error)) sb.Append("\nError:\n").Append(Cut(RedactText(error))).Append('\n');
        if (console is { Count: > 0 })
        {
            sb.Append("\nConsole").Append(console.Count > MaxConsoleLines ? $" (last {MaxConsoleLines} of {console.Count} lines)" : "").Append(":\n");
            foreach (var line in console.Skip(Math.Max(0, console.Count - MaxConsoleLines)))
                sb.Append(RedactText(line.Length > MaxLineChars ? line[..MaxLineChars] + "…" : line)).Append('\n');
        }
        return Single(Preamble +
            "Explain in plain language why this request failed and how to fix it: the most likely cause first, then concrete steps " +
            "the user can take in PostFree. Keep it short.", sb.ToString());
    }

    /// <summary>What the response means.</summary>
    public static AssistantPrompt ExplainResponse(RequestItem request, ResponseData response) => Single(
        Preamble +
        "Explain what this response means: the status, notable headers, and the structure and meaning of the body. Point out " +
        "anything unusual (errors in the body, caching, pagination, rate limits). Keep it short.",
        Describe(request, response));

    /// <summary>
    /// A request from a description. Reply: one cURL command in one fenced block; turn it into a request with
    /// <c>PostFree.Core.Import.CurlConverter.Parse(ExtractCode(reply))</c> (check <c>CurlConverter.LooksLikeCurl</c> first).
    /// </summary>
    public static AssistantPrompt GenerateRequest(string description) => Single(
        Preamble +
        "Turn the description into one HTTP request. Reply with ONLY a single curl command in one ```bash fenced block " +
        "(curl -X METHOD 'url' -H 'Name: value' --data '...'), no explanation. Use variables such as {{baseUrl}}, {{token}} or {{id}} " +
        "for hosts, credentials and values you don't know; never invent secrets.",
        Cut(RedactText(description)));

    /// <summary>Free-form chat about APIs and PostFree scripting, optionally about the active request and response. The user's
    /// messages get <see cref="RedactText"/>; the assistant's earlier replies are sent as they were.</summary>
    public static AssistantPrompt Chat(IReadOnlyList<AssistantMessage> history, RequestItem? request = null, ResponseData? response = null)
    {
        var system = Preamble + ScriptApi +
            "Answer questions about APIs, HTTP and PostFree. Put code in fenced blocks: scripts as ```javascript, requests as a ```bash curl command.";
        if (request is not null) system += "\n\nThe user's active request:\n" + Describe(request, response);
        return new(system, [.. history.Select(m => m.Role == AssistantRole.User ? m with { Content = RedactText(m.Content) } : m)]);
    }

    /// <summary>The first fenced code block of <paramref name="reply"/> (also one cut off at the end of the reply), else the whole
    /// reply trimmed; null when the reply is empty.</summary>
    public static string? ExtractCode(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply)) return null;
        var m = Fence().Match(reply);
        return (m.Success ? m.Groups["code"].Value : reply).Trim();
    }

    /// <summary>Whether a header, param or field with this name holds a secret (case-insensitive substring match).</summary>
    /// <remarks>NOTE: a substring match over-redacts names like "author" or "monkey"; the safe side. Upgrade path: a word-boundary
    /// match if that hides too much.</remarks>
    public static bool IsSecretName(string name) => name.AsSpan().ContainsAny(SecretWords);

    static readonly SearchValues<string> SecretWords = SearchValues.Create(
        ["key", "token", "secret", "auth", "session", "password", "passwd", "pwd", "cookie", "credential", "signature"],
        StringComparison.OrdinalIgnoreCase);

    /// <summary>Auth config fields shown as they are; every other field is a secret.</summary>
    static readonly HashSet<string> PublicAuthKeys = [AuthKeys.Username, AuthKeys.Domain, AuthKeys.Key, AuthKeys.In, AuthKeys.GrantType,
        AuthKeys.AuthUrl, AuthKeys.TokenUrl, AuthKeys.ClientId, AuthKeys.Scope, AuthKeys.RedirectUri];

    /// <summary><paramref name="url"/> with user-info and secret-named query values masked.</summary>
    public static string RedactUrl(string url)
    {
        url = UserInfo().Replace(url, "://" + Redacted + "@");
        var q = url.IndexOf('?');
        if (q < 0) return url;
        var hash = url.IndexOf('#', q);
        var end = hash < 0 ? url.Length : hash;
        var parts = url[(q + 1)..end].Split('&');
        for (var i = 0; i < parts.Length; i++)
        {
            var eq = parts[i].IndexOf('=');
            if (eq > 0 && IsSecretName(Uri.UnescapeDataString(parts[i][..eq]))) parts[i] = parts[i][..(eq + 1)] + Mask(parts[i][(eq + 1)..]);
        }
        return string.Concat(url.AsSpan(0, q + 1), string.Join('&', parts), url.AsSpan(end));
    }

    /// <summary>Masks secret-named <c>"name": value</c>, <c>name: value</c> and <c>name=value</c> pairs and <c>Bearer</c>/<c>Basic</c>
    /// credentials in free text (bodies, console lines, errors).</summary>
    /// <remarks>NOTE: pattern-based: a secret nested in an array or object under a secret name, inside XML elements, or in a URL
    /// path is not found. Upgrade path: a structural pass per content type.</remarks>
    public static string RedactText(string text)
    {
        text = Credential().Replace(text, m => m.Groups[1].Value + Redacted);
        return Pair().Replace(text, m => IsSecretName(m.Groups["name"].Value) ? m.Groups["head"].Value + MaskQuoted(m.Groups["value"].Value) : m.Value);
    }

    static string Mask(string value) => value.Length == 0 || VariableOnly().IsMatch(value) ? value : Redacted;

    static string MaskQuoted(string value) =>
        value.Length >= 2 && value[0] == '"' ? '"' + Mask(value[1..^1]) + '"' : Mask(value);

    static AssistantPrompt Single(string system, string user) => new(system, [new AssistantMessage(AssistantRole.User, user)]);

    /// <summary>The request as authored (variables unresolved), and the response, redacted.</summary>
    internal static string Describe(RequestItem r, ResponseData? response)
    {
        var sb = new StringBuilder("Request");
        if (r.Name.Length > 0) sb.Append(" \"").Append(r.Name).Append('"');
        sb.Append(" (").Append(r.Kind).Append("):\n");
        if (r.Kind is RequestKind.Http or RequestKind.GraphQL) sb.Append(r.Method).Append(' ');
        sb.Append(RedactUrl(r.Url)).Append('\n');
        Pairs(sb, "Headers", r.Headers.Where(h => h.Enabled).Select(h => (h.Key, h.Value)));

        var auth = r.EffectiveAuth();
        if (auth.Type is not (AuthType.None or AuthType.Inherit))
        {
            sb.Append("Auth: ").Append(auth.Type).Append('\n');
            foreach (var (key, value) in auth.Values.OrderBy(v => v.Key, StringComparer.Ordinal))
                sb.Append("  ").Append(key).Append(": ").Append(PublicAuthKeys.Contains(key) ? RedactUrl(value) : Mask(value)).Append('\n');
        }

        var body = r.Body;
        switch (body.Mode)
        {
            case BodyMode.Raw or BodyMode.Json when !string.IsNullOrEmpty(body.Raw):
                sb.Append("Body (").Append(body.Mode == BodyMode.Json ? "JSON" : body.ContentType ?? "text").Append("):\n").Append(BodyText(body.Raw)).Append('\n');
                break;
            case BodyMode.GraphQL:
                sb.Append("GraphQL query:\n").Append(BodyText(body.Raw ?? "")).Append('\n');
                if (!string.IsNullOrWhiteSpace(body.GraphQLVariables)) sb.Append("GraphQL variables:\n").Append(BodyText(body.GraphQLVariables)).Append('\n');
                break;
            case BodyMode.FormUrlEncoded or BodyMode.FormData:
                Pairs(sb, "Form", body.Form.Where(f => f.Enabled).Select(f => (f.Key, f.IsFile ? "file " + Path.GetFileName(f.Value) : f.Value)));
                break;
            case BodyMode.Binary when !string.IsNullOrEmpty(body.FilePath):
                sb.Append("Body: file ").Append(Path.GetFileName(body.FilePath)).Append('\n');
                break;
        }
        if (response is not null) AppendResponse(sb, response);
        return sb.ToString();
    }

    static void AppendResponse(StringBuilder sb, ResponseData r)
    {
        sb.Append("\nResponse: ").Append(r.StatusCode).Append(' ').Append(r.ReasonPhrase)
            .Append(", ").Append((long)r.Elapsed.TotalMilliseconds).Append(" ms, ").Append(r.Body.Length).Append(" bytes\n");
        Pairs(sb, "Headers", r.Headers.Select(h => (h.Key, h.Value)));
        var kind = ContentSniffer.Detect(r.ContentType, r.Body);
        if (kind == BodyKind.Empty) sb.Append("Body: empty\n");
        else if (kind is BodyKind.Image or BodyKind.Pdf or BodyKind.Binary) sb.Append("Body: ").Append(ContentSniffer.Describe(kind)).Append(", not shown\n");
        else
        {
            // Decode only what can be shown (plus a margin so a pair cut at the limit is still recognized and masked).
            var text = Encoding.UTF8.GetString(r.Body, 0, Math.Min(r.Body.Length, MaxBodyChars + Margin));
            sb.Append("Body:\n").Append(Cut(RedactText(text), r.Body.Length)).Append('\n');
        }
    }

    static void Pairs(StringBuilder sb, string title, IEnumerable<(string Key, string Value)> pairs)
    {
        var any = false;
        foreach (var (key, value) in pairs)
        {
            if (!any) sb.Append(title).Append(":\n");
            any = true;
            sb.Append("  ").Append(key).Append(": ").Append(IsSecretName(key) ? Mask(value) : value).Append('\n');
        }
    }

    /// <summary>Redacted and cut <paramref name="text"/>. Only the head is redacted (plus <see cref="Margin"/>, so a pair cut at the limit is
    /// still recognized and masked).</summary>
    static string BodyText(string text) => Cut(RedactText(text.Length > MaxBodyChars + Margin ? text[..(MaxBodyChars + Margin)] : text), text.Length);

    const int Margin = 1024;

    /// <summary>At most <see cref="MaxBodyChars"/> of <paramref name="text"/>, with a note when cut. <paramref name="total"/>: the original
    /// size when <paramref name="text"/> is its (redacted) head of up to <see cref="MaxBodyChars"/> + <see cref="Margin"/>.</summary>
    static string Cut(string text, int total = 0)
    {
        if (text.Length <= MaxBodyChars && total <= MaxBodyChars + Margin) return text;
        return string.Concat(text.AsSpan(0, Math.Min(text.Length, MaxBodyChars)),
            $"\n[truncated: the first {MaxBodyChars / 1024} KB of {Math.Max(total, text.Length) / 1024} KB are shown]");
    }

    [GeneratedRegex(@"```[^\n`]*\n(?<code>.*?)(?:\n?```|\z)", RegexOptions.Singleline)]
    private static partial Regex Fence();

    [GeneratedRegex(@"(?i)^\s*(?:(?:Bearer|Basic|Token|Digest)\s+)?\{\{[^{}]+\}\}\s*$")]
    private static partial Regex VariableOnly();

    [GeneratedRegex(@"://[^/?#@\s]+@")]
    private static partial Regex UserInfo();

    [GeneratedRegex(@"(?i)\b((?:Bearer|Basic)\s+)(?!\{\{)[A-Za-z0-9\-._~+/=]{8,}")]
    private static partial Regex Credential();

    [GeneratedRegex(@"(?<head>(?<name>""[^""\r\n]{1,100}""|[\w.\-]{1,100})\s*[:=]\s*)(?<value>""(?:[^""\\\r\n]|\\.)*""|[^\s""&,;{}\[\]<>]+)")]
    private static partial Regex Pair();
}
