using System.Globalization;
using System.Net;

namespace PostFree.Core.Http;

/// <summary>App-wide request defaults (Preferences → Requests/Proxy). A value set on the request itself wins.</summary>
// Settable, not init: source-generated JSON builds init-only records with an object initializer that sets every property, so a
// field missing from settings.json (an older file) would come back as default(T) instead of the initializer's value. Change
// values with `with`; an instance in use is never mutated.
public sealed record HttpOptions
{
    public static readonly HttpOptions Default = new();

    /// <summary>Covers the whole exchange, body download included. 0 = no timeout (Postman's default).</summary>
    public int TimeoutMs { get; set; }
    public bool FollowRedirects { get; set; } = true;
    public int MaxRedirects { get; set; } = 10;
    public bool ValidateCertificates { get; set; } = true;
    /// <summary>"Default", "1.1", "2" or "3".</summary>
    public string HttpVersion { get; set; } = "Default";
    public ProxyOptions Proxy { get; set; } = new();
    /// <summary>The User-Agent of requests that don't set one; empty = <see cref="HttpEngine.DefaultUserAgent"/>. Characters a header
    /// can't carry are dropped.</summary>
    public string UserAgent { get => _userAgent; set => _userAgent = string.Concat((value ?? "").Where(c => c is >= ' ' and <= '~')).Trim(); }
    string _userAgent = "";
    internal string UserAgentOrDefault => UserAgent.Length > 0 ? UserAgent : HttpEngine.DefaultUserAgent;
    /// <summary>Adds <c>Cache-Control: no-cache</c> to HTTP requests that don't set that header.</summary>
    public bool SendNoCache { get; set; }

    /// <summary>These defaults with the request's own settings applied; this instance when it sets none.</summary>
    public HttpOptions With(Model.RequestSettings? s) => s is null || s.IsEmpty ? this : this with
    {
        TimeoutMs = s.TimeoutMs ?? TimeoutMs,
        FollowRedirects = s.FollowRedirects ?? FollowRedirects,
        MaxRedirects = s.MaxRedirects ?? MaxRedirects,
        ValidateCertificates = s.ValidateCertificates ?? ValidateCertificates,
        HttpVersion = s.HttpVersion ?? HttpVersion,
    };

    /// <summary>A new handler with these redirect, certificate and proxy settings. The caller owns it.</summary>
    internal SocketsHttpHandler CreateHandler()
    {
        var h = new SocketsHttpHandler
        {
            AllowAutoRedirect = FollowRedirects && MaxRedirects > 0,
            MaxAutomaticRedirections = Math.Max(1, MaxRedirects),
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5), // long-lived client: pick up DNS changes
            EnableMultipleHttp2Connections = true,
        };
        if (!ValidateCertificates) h.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        if (Proxy.WebProxy() is { } proxy) h.Proxy = proxy;
        else if (Proxy.IsNone) h.UseProxy = false;
        return h;
    }

    /// <summary>Request version and policy from <see cref="HttpVersion"/>; "Default" leaves the message as is.</summary>
    internal void ApplyVersion(HttpRequestMessage msg)
    {
        Version? v = HttpVersion switch { "1.1" => System.Net.HttpVersion.Version11, "2" => System.Net.HttpVersion.Version20, "3" => System.Net.HttpVersion.Version30, _ => null };
        if (v is null) return;
        msg.Version = v;
        // 1.1 is exact; 2 and 3 are preferred but fall back (h2 needs TLS/ALPN, h3 needs QUIC).
        msg.VersionPolicy = v == System.Net.HttpVersion.Version11 ? HttpVersionPolicy.RequestVersionExact : HttpVersionPolicy.RequestVersionOrLower;
    }
}

/// <summary>Mode: "System" (OS proxy settings), "None", or "Manual" (<see cref="Http"/>/<see cref="Https"/>, bypassing <see cref="NoProxy"/>).</summary>
public sealed record ProxyOptions
{
    public string Mode { get; set; } = "System";
    /// <summary>host:port or URL.</summary>
    public string Http { get; set; } = "";
    public string Https { get; set; } = "";
    /// <summary>Comma-separated hosts that bypass the proxy, curl style: "example.com" (and its subdomains), "*.internal",
    /// "host:8080" (that port only), "*" (everything).</summary>
    public string NoProxy { get; set; } = "localhost,127.0.0.1,::1";

    internal bool IsNone => string.Equals(Mode, "None", StringComparison.OrdinalIgnoreCase);

    /// <summary>The manual proxy, or null for System/None (callers keep the default system proxy or switch proxying off).</summary>
    internal IWebProxy? WebProxy() => string.Equals(Mode, "Manual", StringComparison.OrdinalIgnoreCase) ? new ManualProxy(this) : null;

    /// <summary>Http for http/ws URLs, Https for https/wss; an empty address or a NoProxy match goes direct.</summary>
    sealed class ManualProxy(ProxyOptions o) : IWebProxy
    {
        readonly Uri? _http = Parse(o.Http), _https = Parse(o.Https);
        readonly (string Domain, int Port)[] _bypass = [.. o.NoProxy.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(Entry)];

        public ICredentials? Credentials { get; set; }

        public Uri? GetProxy(Uri destination) => destination.Scheme is "https" or "wss" ? _https : _http;

        public bool IsBypassed(Uri host) => GetProxy(host) is null || _bypass.Any(e => Matches(host, e));

        /// <summary>"*.example.com:8080" → ("example.com", 8080); port -1 = any. "::1" has no port, "[::1]:80" does.</summary>
        static (string, int) Entry(string entry)
        {
            var port = -1;
            var colon = entry.LastIndexOf(':');
            if (colon > entry.LastIndexOf(']') && (entry.StartsWith('[') || entry.IndexOf(':') == colon)
                && int.TryParse(entry.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var p))
                (entry, port) = (entry[..colon], p);
            return (entry.Trim('[', ']').TrimStart('*').TrimStart('.'), port);
        }

        /// <summary>The domain itself or any subdomain; an empty domain ("*") matches everything.</summary>
        static bool Matches(Uri uri, (string Domain, int Port) e)
        {
            if (e.Port >= 0 && e.Port != uri.Port) return false;
            var host = uri.IdnHost.Trim('[', ']');
            return e.Domain.Length == 0 || host.Equals(e.Domain, StringComparison.OrdinalIgnoreCase)
                || (host.Length > e.Domain.Length && host.EndsWith(e.Domain, StringComparison.OrdinalIgnoreCase) && host[^(e.Domain.Length + 1)] == '.');
        }

        static Uri? Parse(string address)
        {
            if (string.IsNullOrWhiteSpace(address)) return null;
            var a = address.Trim();
            return Uri.TryCreate(a.Contains("://", StringComparison.Ordinal) ? a : "http://" + a, UriKind.Absolute, out var uri)
                ? uri : throw new HttpRequestException($"Invalid proxy address \"{a}\" (Preferences → Proxy).");
        }
    }
}
