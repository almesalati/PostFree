using System.Net;

namespace PostFree.Core.Http;

/// <summary>App-wide request defaults (Preferences → General/Proxy). A value set on the request itself wins.</summary>
// Settable, not init: source-generated JSON builds init-only records with an object initializer that sets every property, so a
// field missing from settings.json (an older file) would come back as default(T) instead of the initializer's value. Change
// values with `with`; an instance in use is never mutated.
public sealed record HttpOptions
{
    public static readonly HttpOptions Default = new();

    /// <summary>0 = no timeout.</summary>
    public int TimeoutMs { get; set; } = 30_000;
    public bool FollowRedirects { get; set; } = true;
    public int MaxRedirects { get; set; } = 10;
    public bool ValidateCertificates { get; set; } = true;
    /// <summary>"Default", "1.1", "2" or "3".</summary>
    public string HttpVersion { get; set; } = "Default";
    public ProxyOptions Proxy { get; set; } = new();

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
    /// <summary>Comma-separated hosts that bypass the proxy, e.g. "localhost,127.0.0.1,*.internal".</summary>
    public string NoProxy { get; set; } = "localhost,127.0.0.1";

    internal bool IsNone => string.Equals(Mode, "None", StringComparison.OrdinalIgnoreCase);

    /// <summary>The manual proxy, or null for System/None (callers keep the default system proxy or switch proxying off).</summary>
    internal IWebProxy? WebProxy() => string.Equals(Mode, "Manual", StringComparison.OrdinalIgnoreCase) ? new ManualProxy(this) : null;

    /// <summary>Http for http/ws URLs, Https for https/wss; an empty address or a NoProxy match goes direct.</summary>
    sealed class ManualProxy(ProxyOptions o) : IWebProxy
    {
        readonly Uri? _http = Parse(o.Http), _https = Parse(o.Https);
        readonly string[] _bypass = o.NoProxy.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        public ICredentials? Credentials { get; set; }

        public Uri? GetProxy(Uri destination) => destination.Scheme is "https" or "wss" ? _https : _http;

        public bool IsBypassed(Uri host) => GetProxy(host) is null || _bypass.Any(e => Matches(host.IdnHost, e));

        static bool Matches(string host, string entry)
        {
            if (entry == "*") return true;
            var suffix = entry.TrimStart('*'); // "*.internal" and ".internal" match the domain and its subdomains
            return suffix.StartsWith('.')
                ? host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || host.Equals(suffix[1..], StringComparison.OrdinalIgnoreCase)
                : host.Equals(entry, StringComparison.OrdinalIgnoreCase);
        }

        static Uri? Parse(string address) => string.IsNullOrWhiteSpace(address) ? null
            : new Uri(address.Contains("://", StringComparison.Ordinal) ? address.Trim() : "http://" + address.Trim());
    }
}
