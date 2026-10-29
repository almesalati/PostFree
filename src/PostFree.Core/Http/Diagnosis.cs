using System.Text.RegularExpressions;

namespace PostFree.Core.Http;

/// <summary>
/// Plain-language hints for a failed send or a suspicious response, shown under the response status and in the console.
/// Errors are matched on the messages .NET and <see cref="HttpEngine"/> produce; null when there is nothing useful to add.
/// </summary>
// NOTE: English message matching. .NET's socket/TLS messages are not localized on Linux/macOS but can be on Windows;
// matching on SocketError codes instead needs the exception kept through RunResult (today only its message is).
public static partial class Diagnosis
{
    /// <summary>A hint for a send that failed with <paramref name="error"/>.</summary>
    public static string? ForError(string? error)
    {
        if (string.IsNullOrEmpty(error)) return null;
        bool Has(string s) => error.Contains(s, StringComparison.OrdinalIgnoreCase);
        if (Has("actively refused") || Has("connection refused"))
            return "Nothing is listening at that host and port. Check that the server is running and the port is right"
                + (Has("localhost") || Has("127.0.0.1") ? " (on localhost, also check http vs https)." : ".");
        if (Has("no such host") || Has("name or service not known") || Has("nodename nor servname") || Has("name does not resolve"))
            return "The host name doesn't resolve. Check its spelling, the environment's base URL, and your VPN or DNS.";
        if (Has("ssl connection could not be established") || Has("remote certificate") || Has("certificate"))
            return Has("UntrustedRoot") || Has("self-signed") || Has("self signed")
                ? "The server's certificate isn't trusted (self-signed or a private CA). Trust it on this machine, or turn off certificate verification in the request's Settings tab for local testing."
                : Has("RemoteCertificateNameMismatch") || Has("name mismatch")
                    ? "The certificate doesn't match the host name. Use the host the certificate was issued for."
                    : "The TLS handshake failed. Check the certificate, http vs https, and the port (an http port answering https fails like this).";
        if (Has("timed out"))
            return "No complete response in time. The server may be slow or unreachable; raise the timeout in the request's Settings tab or Preferences.";
        if (Has("invalid uri") || Has("invalid request uri") || Has("hostname could not be parsed"))
            return error.Contains("{{", StringComparison.Ordinal)
                ? "The URL still holds a {{variable}}: select an environment that defines it, or add it to the collection."
                : "The URL isn't valid. It needs a scheme and a host, like https://api.example.com/path.";
        if (Has("connection was reset") || Has("forcibly closed") || Has("connection reset") || Has("response ended prematurely"))
            return "The server closed the connection. It may have crashed, or expects a different protocol (http vs https, HTTP/2).";
        if (Has("proxy"))
            return "The proxy refused or failed the request. Check Preferences > Proxy.";
        if (Has("needs user input"))
            return "Send the request from its tab so PostFree can ask for the {{$prompt}} values.";
        return null;
    }

    /// <summary>A hint for an unexpected status or body, or for <c>{{variables}}</c> left unresolved in what was sent.</summary>
    public static string? ForResponse(ResponseData r)
    {
        if (UnresolvedVariables(r) is [_, ..] names)
            return $"Not resolved: {string.Join(", ", names.Select(n => "{{" + n + "}}"))}. Select an environment that defines "
                + (names.Count == 1 ? "it" : "them") + ", or add " + (names.Count == 1 ? "it" : "them") + " to the collection or globals.";
        string? Header(string name) => r.Headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        return r.StatusCode switch
        {
            401 => "Unauthorized: check the Auth tab (or the auth the request inherits) and whether the token has expired.",
            403 => "Forbidden: the credentials were accepted but lack permission for this resource or method.",
            404 => "Not found: check the path and the environment's base URL.",
            405 => Header("Allow") is { Length: > 0 } allow ? $"Method not allowed: this URL accepts {allow}." : "Method not allowed: try another method for this URL.",
            406 => "Not acceptable: the server can't produce what the Accept header asks for.",
            413 => "Payload too large: the body is over the server's limit.",
            415 => "Unsupported media type: check that the Content-Type header matches the body.",
            429 => Header("Retry-After") is { Length: > 0 } retry ? $"Rate limited: retry after {retry}{(int.TryParse(retry, out _) ? " s" : "")}." : "Rate limited: slow down and retry later.",
            502 or 504 => "The gateway or proxy in front of the server got no good answer from it: the upstream service may be down or slow.",
            503 => "Service unavailable: the server is overloaded or in maintenance" + (Header("Retry-After") is { Length: > 0 } after ? $" (retry after {after})." : "."),
            >= 200 and < 300 when ExpectsJson(r) && r.ContentType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true
                => "Asked for JSON but got HTML: often a login page, a proxy error page or the wrong base URL.",
            _ => null,
        };
    }

    /// <summary>Hint for a run: the error's, else the response's.</summary>
    public static string? For(string? error, ResponseData? response) =>
        ForError(error) ?? (response is null ? null : ForResponse(response));

    /// <summary>Names left as <c>{{name}}</c> in the URL, headers or text body as sent (dynamic <c>{{$…}}</c> ones included).</summary>
    public static IReadOnlyList<string> UnresolvedVariables(ResponseData r)
    {
        List<string>? names = null;
        void Scan(string? text)
        {
            if (string.IsNullOrEmpty(text) || !text.Contains("{{", StringComparison.Ordinal)) return;
            foreach (Match m in Placeholder().Matches(text))
                if (!(names ??= []).Contains(m.Groups[1].Value)) names.Add(m.Groups[1].Value);
        }
        // The URL as sent may be percent-encoded by HttpClient; RequestUrl is the resolved text before that.
        Scan(r.RequestUrl);
        if (r.SentHeaders is { } headers) foreach (var h in headers) Scan(h.Value);
        Scan(r.SentBody);
        return names ?? [];
    }

    static bool ExpectsJson(ResponseData r) =>
        r.SentHeaders?.Any(h => h.Key.Equals("Accept", StringComparison.OrdinalIgnoreCase) && h.Value.Contains("json", StringComparison.OrdinalIgnoreCase)) == true;

    [GeneratedRegex(@"\{\{\s*([^{}\s][^{}]*?)\s*\}\}")]
    private static partial Regex Placeholder();
}
