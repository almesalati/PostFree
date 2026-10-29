using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PostFree.Core.Tools;

using Field = KeyValuePair<string, string>;

/// <summary>A raw HTTP message head: the request or status line (if any) and the header lines, in order.</summary>
public sealed record RawHttp(string? StartLine, IReadOnlyList<Field> Headers)
{
    /// <summary>Parses header lines up to the first blank line (the body is ignored). Folded continuation lines are joined;
    /// HTTP/2 pseudo-headers (<c>:method</c>) are kept; lines without a colon fail.</summary>
    public static RawHttp Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var i = 0;
        while (i < lines.Length && lines[i].Trim().Length == 0) i++;
        string? start = null;
        if (i < lines.Length && HeaderParsers.IsStartLine(lines[i])) start = lines[i++].Trim();
        var headers = new List<Field>();
        for (; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Trim().Length == 0) break;
            if (line[0] is ' ' or '\t' && headers.Count > 0)
            {
                headers[^1] = new(headers[^1].Key, headers[^1].Value + " " + line.Trim());
                continue;
            }
            var colon = line.IndexOf(':', line.StartsWith(':') ? 1 : 0);
            if (colon <= 0) throw new FormatException($"Line {i + 1} is not a header (no colon): {line.Trim()}");
            headers.Add(new(line[..colon].Trim(), line[(colon + 1)..].Trim()));
        }
        return new(start, headers);
    }
}

/// <summary>One cookie of a <c>Set-Cookie</c> header with its expiry computed and RFC 6265bis rules checked.</summary>
public sealed class SetCookie
{
    public string Name { get; init; } = "";
    public string Value { get; init; } = "";
    public string? Domain { get; private set; }
    public string? Path { get; private set; }
    public string? SameSite { get; private set; }
    public string? ExpiresRaw { get; private set; }
    public long? MaxAge { get; private set; }
    public bool Secure { get; private set; }
    public bool HttpOnly { get; private set; }
    public bool Partitioned { get; private set; }
    /// <summary>Unknown attributes, as written.</summary>
    public List<Field> Other { get; } = [];
    /// <summary>When the browser drops it: Max-Age wins over Expires; null is a session cookie.</summary>
    public DateTimeOffset? Expiry { get; private set; }
    public List<string> Warnings { get; } = [];

    static readonly string[] DateFormats =
    [
        "r", "ddd, dd-MMM-yyyy HH:mm:ss 'GMT'", "ddd, d MMM yyyy HH:mm:ss 'GMT'", "dddd, dd-MMM-yy HH:mm:ss 'GMT'",
        "ddd, dd-MMM-yy HH:mm:ss 'GMT'", "ddd MMM d HH:mm:ss yyyy", "ddd, dd MMM yyyy HH:mm:ss 'UTC'",
    ];

    /// <summary>Parses one Set-Cookie value (a leading <c>Set-Cookie:</c> is allowed) as of <paramref name="now"/>.</summary>
    public static SetCookie Parse(string header, DateTimeOffset now)
    {
        header = HeaderParsers.StripName(header, "Set-Cookie");
        var parts = header.Split(';');
        var eq = parts[0].IndexOf('=');
        // A pair without '=' is a cookie with an empty name (RFC 6265bis §5.6 step 3).
        var c = new SetCookie { Name = eq < 0 ? "" : parts[0][..eq].Trim(), Value = (eq < 0 ? parts[0] : parts[0][(eq + 1)..]).Trim() };
        if (c.Name.Length == 0 && c.Value.Length == 0) throw new FormatException("No cookie name=value");
        foreach (var part in parts.Skip(1))
        {
            var p = part.Trim();
            if (p.Length == 0) continue;
            var e = p.IndexOf('=');
            var (key, val) = e < 0 ? (p, "") : (p[..e].Trim(), p[(e + 1)..].Trim());
            switch (key.ToLowerInvariant())
            {
                case "expires": c.ExpiresRaw = val; break;
                case "max-age":
                    if (long.TryParse(val, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var ma)) c.MaxAge = ma;
                    else c.Warnings.Add($"Max-Age '{val}' is not a number; ignored");
                    break;
                case "domain": c.Domain = val; break;
                case "path": c.Path = val; break;
                case "samesite": c.SameSite = val; break;
                case "secure": c.Secure = true; break;
                case "httponly": c.HttpOnly = true; break;
                case "partitioned": c.Partitioned = true; break;
                default: c.Other.Add(new(key, val)); break;
            }
        }
        c.Check(now);
        return c;
    }

    void Check(DateTimeOffset now)
    {
        if (MaxAge is { } ma)
        {
            Expiry = ma <= 0 ? DateTimeOffset.MinValue : ma > (DateTimeOffset.MaxValue - now).TotalSeconds ? DateTimeOffset.MaxValue : now.AddSeconds(ma);
            if (ExpiresRaw is not null) Warnings.Add("Both Max-Age and Expires are set: Max-Age wins");
        }
        else if (ExpiresRaw is not null)
        {
            if (DateTimeOffset.TryParseExact(ExpiresRaw, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
                || DateTimeOffset.TryParse(ExpiresRaw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t))
                Expiry = t <= now ? DateTimeOffset.MinValue : t;
            else Warnings.Add($"Expires '{ExpiresRaw}' is not a valid date; the cookie is a session cookie");
        }
        if (Expiry is { } x && x != DateTimeOffset.MinValue && x > now.AddDays(400))
            Warnings.Add("Expires more than 400 days ahead: browsers cap it at 400 days");

        if (Name.StartsWith("__Secure-", StringComparison.OrdinalIgnoreCase) && !Secure)
            Warnings.Add("__Secure- prefix requires Secure: browsers reject this cookie");
        if (Name.StartsWith("__Host-", StringComparison.OrdinalIgnoreCase))
        {
            if (!Secure) Warnings.Add("__Host- prefix requires Secure: browsers reject this cookie");
            if (Domain is not null) Warnings.Add("__Host- prefix forbids Domain: browsers reject this cookie");
            if (Path != "/") Warnings.Add("__Host- prefix requires Path=/: browsers reject this cookie");
        }
        switch (SameSite?.ToLowerInvariant())
        {
            case null: break;
            case "none" when !Secure: Warnings.Add("SameSite=None requires Secure: browsers reject this cookie"); break;
            case "none" or "lax" or "strict": break;
            default: Warnings.Add($"SameSite '{SameSite}' is not Strict, Lax or None: treated as Lax"); break;
        }
        if (Partitioned && !Secure) Warnings.Add("Partitioned requires Secure: browsers reject this cookie");
        if (Domain is { Length: > 0 } d && d[0] == '.') Warnings.Add("The leading dot of Domain is ignored (the cookie covers subdomains either way)");
        if (Path is { Length: > 0 } p && p[0] != '/') Warnings.Add("Path doesn't start with /: the default path is used");
    }

    public IReadOnlyList<Field> Fields(DateTimeOffset now)
    {
        var f = new List<Field> { new("Name", Name), new("Value", Value) };
        f.Add(new("Expires", Expiry switch
        {
            null => "Session (until the browser closes)",
            { } t when t == DateTimeOffset.MinValue => "Already expired (deletes the cookie)",
            { } t => t.ToString("r", CultureInfo.InvariantCulture) + " (in " + HeaderParsers.Human(t - now) + ")",
        }));
        if (MaxAge is { } ma) f.Add(new("Max-Age", ma.ToString(CultureInfo.InvariantCulture) + " s"));
        if (ExpiresRaw is not null) f.Add(new("Expires (raw)", ExpiresRaw));
        f.Add(new("Domain", Domain ?? "(host only: no subdomains)"));
        f.Add(new("Path", Path ?? "(default: the request path's directory)"));
        f.Add(new("SameSite", SameSite ?? "(not set: browsers default to Lax)"));
        f.Add(new("Secure", Secure ? "yes (HTTPS only)" : "no"));
        f.Add(new("HttpOnly", HttpOnly ? "yes (hidden from JavaScript)" : "no (readable by document.cookie)"));
        f.Add(new("Partitioned", Partitioned ? "yes (CHIPS: one jar per top-level site)" : "no"));
        foreach (var o in Other) f.Add(new(o.Key, o.Value.Length > 0 ? o.Value : "(flag)"));
        foreach (var w in Warnings) f.Add(new("Warning", w));
        return f;
    }

    /// <summary>A Set-Cookie value from parts; empty parts are left out.</summary>
    public static string Build(string name, string value, string domain, string path, string maxAge, string sameSite, bool secure, bool httpOnly, bool partitioned)
    {
        if (name.Length == 0) throw new FormatException("A cookie needs a name");
        var sb = new StringBuilder(name).Append('=').Append(value);
        if (domain.Length > 0) sb.Append("; Domain=").Append(domain);
        if (path.Length > 0) sb.Append("; Path=").Append(path);
        if (maxAge.Length > 0) sb.Append("; Max-Age=").Append(maxAge);
        if (sameSite.Length > 0) sb.Append("; SameSite=").Append(sameSite);
        if (secure) sb.Append("; Secure");
        if (httpOnly) sb.Append("; HttpOnly");
        if (partitioned) sb.Append("; Partitioned");
        return sb.ToString();
    }
}

/// <summary>What a User-Agent string claims: browser or client, engine, OS, device class and whether it is a bot.</summary>
public sealed record UserAgentInfo(string Client, string Version, string Engine, string Os, string Device, bool Bot);

/// <summary>Parsers for individual header values, each giving labelled fields.</summary>
public static partial class HeaderParsers
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    [GeneratedRegex(@"^\s*([A-Z]+ \S+ HTTP/\d(\.\d)?|HTTP/\d(\.\d)? \d{3}\b.*)\s*$")]
    private static partial Regex StartLinePattern();

    [GeneratedRegex(@"^(:?[A-Za-z0-9!#$%&'*+.^_`|~-]+):[ \t]")]
    private static partial Regex HeaderLinePattern();

    internal static bool IsStartLine(string line) => StartLinePattern().IsMatch(line);

    /// <summary>Shape check for smart paste: a header line or an HTTP request/status line first.</summary>
    public static bool LooksLikeHeaders(string text)
    {
        var s = text.AsSpan().TrimStart();
        var nl = s.IndexOf('\n');
        var first = (nl < 0 ? s : s[..nl]).TrimEnd();
        return first.Length < 8192 && (HeaderLinePattern().IsMatch(first) || StartLinePattern().IsMatch(first));
    }

    /// <summary>Drops a leading <c>Name:</c> from a pasted header line.</summary>
    internal static string StripName(string text, string name)
    {
        text = text.Trim();
        return text.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase) ? text[(name.Length + 1)..].Trim() : text;
    }

    /// <summary>A rough duration: "1 year 2 days", "3 h 5 min", "42 s".</summary>
    public static string Human(TimeSpan t)
    {
        if (t < TimeSpan.Zero) return "-" + Human(-t);
        if (t.TotalDays >= 365) return $"{(int)(t.TotalDays / 365)} year(s) {(int)(t.TotalDays % 365)} day(s)";
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays} day(s) {t.Hours} h";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} h {t.Minutes} min";
        if (t.TotalMinutes >= 1) return $"{(int)t.TotalMinutes} min {t.Seconds} s";
        return $"{(int)t.TotalSeconds} s";
    }

    static string Seconds(string v) => long.TryParse(v, NumberStyles.None, Inv, out var s) ? $"{s} s ({Human(TimeSpan.FromSeconds(Math.Min(s, 100L * 365 * 86400)))})" : v;

    /// <summary>Splits on <paramref name="sep"/> outside double quotes and angle brackets.</summary>
    public static List<string> SplitList(string s, char sep)
    {
        var list = new List<string>();
        var (quoted, angle, start) = (false, false, 0);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\\' && quoted) i++;
            else if (c == '"') quoted = !quoted;
            else if (!quoted && c == '<') angle = true;
            else if (!quoted && c == '>') angle = false;
            else if (c == sep && !quoted && !angle)
            {
                if (s[start..i].Trim() is { Length: > 0 } item) list.Add(item);
                start = i + 1;
            }
        }
        if (start < s.Length && s[start..].Trim() is { Length: > 0 } last) list.Add(last);
        return list;
    }

    static (string Key, string Value) KeyValue(string item)
    {
        var eq = item.IndexOf('=');
        return eq < 0 ? (item.Trim(), "") : (item[..eq].Trim(), Unquote(item[(eq + 1)..].Trim()));
    }

    static string Unquote(string v) => v.Length >= 2 && v[0] == '"' && v[^1] == '"' ? v[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal) : v;

    // ---- Cache-Control ----

    static readonly Dictionary<string, string> CacheDirectives = new(StringComparer.OrdinalIgnoreCase)
    {
        ["max-age"] = "Fresh for this many seconds; after that a cache must revalidate",
        ["s-maxage"] = "Like max-age, for shared caches (CDNs, proxies) only; overrides max-age there",
        ["no-cache"] = "May be stored, but must be revalidated with the server before every use",
        ["no-store"] = "Must not be stored anywhere (sensitive data)",
        ["private"] = "Only the browser may store it, not shared caches",
        ["public"] = "Any cache may store it, even for authenticated requests",
        ["must-revalidate"] = "Once stale, must not be used without a successful revalidation",
        ["proxy-revalidate"] = "must-revalidate, for shared caches only",
        ["must-understand"] = "Store only if the cache understands the status code's caching rules",
        ["no-transform"] = "Intermediaries must not change the body (recompress images, minify)",
        ["immutable"] = "Won't change while fresh: browsers skip revalidation on reload",
        ["stale-while-revalidate"] = "May serve stale for this many seconds while revalidating in the background",
        ["stale-if-error"] = "May serve stale for this many seconds if the origin errors",
        ["max-stale"] = "Request: accepts a stale response (optionally up to this many seconds stale)",
        ["min-fresh"] = "Request: wants a response fresh for at least this many seconds more",
        ["only-if-cached"] = "Request: answer only from cache (504 otherwise)",
    };

    public static List<Field> CacheControl(string value)
    {
        var f = new List<Field>();
        foreach (var item in SplitList(value, ','))
        {
            var (k, v) = KeyValue(item);
            var meaning = CacheDirectives.GetValueOrDefault(k, "Unknown directive (ignored by caches)");
            f.Add(new(k + (v.Length > 0 ? "=" + v : ""), meaning + (v.Length > 0 && (k.Contains("age", StringComparison.OrdinalIgnoreCase) || k.StartsWith("stale", StringComparison.OrdinalIgnoreCase) || k is "min-fresh" or "max-stale") ? $": {Seconds(v)}" : "")));
        }
        return f;
    }

    // ---- Authorization / WWW-Authenticate ----

    public static List<Field> Authorization(string value)
    {
        var f = new List<Field>();
        var space = value.IndexOf(' ');
        var scheme = space < 0 ? value : value[..space];
        var rest = space < 0 ? "" : value[(space + 1)..].Trim();
        f.Add(new("Scheme", scheme));
        switch (scheme.ToLowerInvariant())
        {
            case "basic":
                try
                {
                    var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(rest));
                    var colon = decoded.IndexOf(':');
                    f.Add(new("Credentials", colon < 0 ? decoded + " (no colon: malformed)" : decoded[..colon] + ":***"));
                    f.Add(new("Note", "Basic is only base64, not encryption: send it over HTTPS only"));
                }
                catch (FormatException) { f.Add(new("Credentials", "Not valid base64")); }
                break;
            case "bearer" when !rest.Contains('"', StringComparison.Ordinal):
                f.Add(new("Token", JwtHeader(rest) is { } alg ? $"JWT ({alg}), {rest.Length} chars" : $"Opaque token, {rest.Length} chars"));
                break;
            default:
                if (rest.Contains('=', StringComparison.Ordinal))
                    foreach (var item in SplitList(rest, ','))
                    {
                        var (k, v) = KeyValue(item);
                        f.Add(new(k, k.Equals("response", StringComparison.OrdinalIgnoreCase) || k.Equals("signature", StringComparison.OrdinalIgnoreCase) ? "***" : v));
                    }
                else if (rest.Length > 0) f.Add(new("Credentials", $"{rest.Length} chars"));
                break;
        }
        return f;
    }

    /// <summary>"alg=HS256, typ=JWT" when the token's first part is a base64url JSON object with <c>alg</c>; null otherwise.</summary>
    static string? JwtHeader(string token)
    {
        var dot = token.IndexOf('.');
        if (dot <= 0 || token.Count(c => c == '.') != 2) return null;
        try
        {
            using var doc = JsonDocument.Parse(Base64Url.DecodeFromChars(token.AsSpan(0, dot)));
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("alg", out var alg)) return null;
            return "alg=" + alg + (doc.RootElement.TryGetProperty("typ", out var typ) ? ", typ=" + typ : "");
        }
        catch (Exception e) when (e is FormatException or JsonException) { return null; }
    }

    // ---- Content-Type / Accept / Link ----

    public static List<Field> ContentType(string value)
    {
        var parts = SplitList(value, ';');
        var f = new List<Field>();
        if (parts.Count == 0) return f;
        var media = parts[0].ToLowerInvariant();
        f.Add(new("Media type", media));
        var slash = media.IndexOf('/');
        if (slash > 0)
        {
            var sub = media[(slash + 1)..];
            var plus = sub.LastIndexOf('+');
            f.Add(new("Type", media[..slash]));
            f.Add(new("Subtype", plus > 0 ? $"{sub[..plus]} (structured syntax suffix +{sub[(plus + 1)..]})" : sub));
        }
        foreach (var p in parts.Skip(1))
        {
            var (k, v) = KeyValue(p);
            f.Add(new(k.ToLowerInvariant() switch { "charset" => "Charset", "boundary" => "Multipart boundary", var o => o }, v));
        }
        return f;
    }

    /// <summary>Accept-style lists sorted by q (stable), each with its weight.</summary>
    public static List<Field> Accept(string value)
    {
        var items = new List<(string Item, double Q)>();
        foreach (var part in SplitList(value, ','))
        {
            var bits = SplitList(part, ';');
            var q = 1.0;
            foreach (var b in bits.Skip(1))
                if (KeyValue(b) is ("q" or "Q", var v) && double.TryParse(v, NumberStyles.Float, Inv, out var parsed)) q = parsed;
            items.Add((string.Join(";", bits.Where(b => !b.StartsWith("q=", StringComparison.OrdinalIgnoreCase))), q));
        }
        return [.. items.OrderByDescending(i => i.Q).Select(i => new Field(i.Item, i.Q == 0 ? "q=0 (not acceptable)" : "q=" + i.Q.ToString(Inv)))];
    }

    public static List<Field> Link(string value)
    {
        var f = new List<Field>();
        foreach (var link in SplitList(value, ','))
        {
            var parts = SplitList(link, ';');
            var url = parts[0].Trim().TrimStart('<').TrimEnd('>');
            var attrs = parts.Skip(1).Select(KeyValue).ToList();
            var rel = attrs.FirstOrDefault(a => a.Key.Equals("rel", StringComparison.OrdinalIgnoreCase)).Value ?? "";
            var extra = string.Join(", ", attrs.Where(a => !a.Key.Equals("rel", StringComparison.OrdinalIgnoreCase)).Select(a => a.Value.Length > 0 ? a.Key + "=" + a.Value : a.Key));
            f.Add(new("rel=" + (rel.Length > 0 ? rel : "(none)"), url + (extra.Length > 0 ? " (" + extra + ")" : "")));
        }
        return f;
    }

    // ---- Security headers ----

    public static List<Field> Hsts(string value)
    {
        var f = new List<Field>();
        long maxAge = -1;
        bool sub = false, preload = false;
        foreach (var item in SplitList(value, ';'))
        {
            var (k, v) = KeyValue(item);
            switch (k.ToLowerInvariant())
            {
                case "max-age":
                    maxAge = long.TryParse(v, NumberStyles.None, Inv, out var n) ? n : -1;
                    f.Add(new("max-age", maxAge switch { < 0 => "Not a number", 0 => "0: removes the HSTS policy", _ => "Browsers use HTTPS only for " + Seconds(v) }));
                    break;
                case "includesubdomains": sub = true; f.Add(new("includeSubDomains", "Applies to every subdomain too")); break;
                case "preload": preload = true; f.Add(new("preload", "Asks to be in the browsers' built-in HSTS list (hstspreload.org)")); break;
                default: f.Add(new(k, "Unknown directive")); break;
            }
        }
        if (maxAge < 0) f.Add(new("Warning", "max-age is required"));
        if (preload && (!sub || maxAge < 31536000)) f.Add(new("Warning", "Preload needs includeSubDomains and max-age of at least 31536000 (1 year)"));
        return f;
    }

    public static List<Field> Csp(string value)
    {
        var f = new List<Field>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directive in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var space = directive.IndexOf(' ');
            var name = (space < 0 ? directive : directive[..space]).ToLowerInvariant();
            var sources = space < 0 ? "" : directive[(space + 1)..].Trim();
            names.Add(name);
            f.Add(new(name, sources.Length > 0 ? sources : "(no value)"));
            if (name is "script-src" or "default-src" or "script-src-elem")
            {
                if (sources.Contains("'unsafe-inline'", StringComparison.OrdinalIgnoreCase) && !sources.Contains("'nonce-", StringComparison.OrdinalIgnoreCase) && !sources.Contains("'sha", StringComparison.OrdinalIgnoreCase))
                    f.Add(new("Warning", name + " allows 'unsafe-inline': inline scripts run, so XSS isn't blocked"));
                if (sources.Contains("'unsafe-eval'", StringComparison.OrdinalIgnoreCase)) f.Add(new("Warning", name + " allows 'unsafe-eval' (eval, new Function)"));
                if (sources.Split(' ').Any(s => s is "*" or "data:" or "http:" or "https:")) f.Add(new("Warning", name + " allows scripts from any host or data: URLs"));
            }
        }
        if (!names.Contains("default-src")) f.Add(new("Note", "No default-src: anything without its own directive is unrestricted"));
        if (!names.Contains("object-src") && !names.Contains("default-src")) f.Add(new("Note", "Consider object-src 'none'"));
        if (!names.Contains("frame-ancestors")) f.Add(new("Note", "No frame-ancestors: framing is controlled only by X-Frame-Options, if sent"));
        return f;
    }

    /// <summary>What a response's CORS headers allow, from all its headers.</summary>
    public static List<Field> Cors(IReadOnlyList<Field> headers)
    {
        string? H(string name) => headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        var f = new List<Field>();
        var origin = H("Access-Control-Allow-Origin");
        var creds = H("Access-Control-Allow-Credentials")?.Equals("true", StringComparison.OrdinalIgnoreCase) == true;
        if (origin is not null)
            f.Add(new("Origins", origin == "*" ? "Any origin (no cookies or auth headers allowed with *)" : origin == "null" ? "Only the 'null' origin (sandboxed/file pages): risky" : "Only " + origin));
        if (H("Access-Control-Allow-Methods") is { } m) f.Add(new("Methods", m == "*" ? (creds ? "Literal method named * (wildcard isn't allowed with credentials)" : "Any method") : m));
        if (H("Access-Control-Allow-Headers") is { } ah) f.Add(new("Request headers", ah == "*" ? (creds ? "Literal header named * (wildcard isn't allowed with credentials)" : "Any header (except Authorization)") : ah));
        if (H("Access-Control-Expose-Headers") is { } eh) f.Add(new("Readable response headers", eh == "*" ? "All (without credentials)" : eh + " (plus the safelisted ones)"));
        f.Add(new("Credentials", creds ? "Cookies and auth headers allowed" : "Not allowed (fetch with credentials fails)"));
        if (H("Access-Control-Max-Age") is { } age) f.Add(new("Preflight cache", Seconds(age) + " (browsers cap it: Chrome 2 h, Firefox 24 h)"));
        if (origin == "*" && creds) f.Add(new("Warning", "Allow-Origin * with Allow-Credentials true is rejected by browsers"));
        if (origin is not null && origin != "*" && H("Vary")?.Contains("origin", StringComparison.OrdinalIgnoreCase) != true)
            f.Add(new("Warning", "A specific Allow-Origin without Vary: Origin lets caches serve it to other origins"));
        return f;
    }

    /// <summary>The value parser for a header, or null when it has none.</summary>
    public static List<Field>? Details(string name, string value, IReadOnlyList<Field> all, DateTimeOffset now) => name.ToLowerInvariant() switch
    {
        "cache-control" => CacheControl(value),
        "authorization" or "proxy-authorization" or "www-authenticate" or "proxy-authenticate" => Authorization(value),
        "content-type" => ContentType(value),
        "accept" or "accept-language" or "accept-encoding" or "accept-charset" or "te" => Accept(value),
        "link" => Link(value),
        "strict-transport-security" => Hsts(value),
        "content-security-policy" or "content-security-policy-report-only" => Csp(value),
        "access-control-allow-origin" => Cors(all),
        "set-cookie" => [.. SetCookie.Parse(value, now).Fields(now)],
        "cookie" => CookieHeader(value),
        "user-agent" => UserAgentFields(UserAgent(value)),
        _ => null,
    };

    /// <summary>Name/value pairs of a <c>Cookie</c> request header.</summary>
    public static List<Field> CookieHeader(string value) =>
        [.. StripName(value, "Cookie").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(p => { var (k, v) = KeyValue(p); return new Field(k, v); })];

    // ---- User-Agent ----

    // NOTE: heuristic: an ordered first-match table over the tokens browsers send. Brand-new clients, UA reduction (frozen
    // OS versions in Chrome) and iPadOS posing as macOS make it approximate; client hints (Sec-CH-UA*) are the exact source.
    // Order matters: bots and tools first, then browsers whose UA also names the one they are built on (Edge, Opera,
    // Samsung before Chrome; Chrome before Safari).
    // Nested so the regexes are built on the first User-Agent parse, not on any header-parser call.
    static class UaRules
    {
        public static readonly (string Name, Regex Pattern, int Kind)[] Clients =
        [
            .. new[]
            {
                ("Googlebot", @"Googlebot(?:-\w+)?/([\d.]+)"), ("Bingbot", @"bingbot/([\d.]+)"), ("DuckDuckBot", @"DuckDuckBot/([\d.]+)"),
                ("YandexBot", @"YandexBot/([\d.]+)"), ("Baiduspider", @"Baiduspider/([\d.]+)"), ("Applebot", @"Applebot/([\d.]+)"),
                ("Facebook crawler", @"facebookexternalhit/([\d.]+)"), ("Twitterbot", @"Twitterbot/([\d.]+)"), ("Slackbot", @"Slackbot[- ]?\S*/?([\d.]*)"),
                ("Discordbot", @"Discordbot/([\d.]+)"), ("LinkedInBot", @"LinkedInBot/([\d.]+)"), ("GPTBot", @"GPTBot/([\d.]+)"),
                ("AhrefsBot", @"AhrefsBot/([\d.]+)"), ("SemrushBot", @"SemrushBot/?([\d.~a-z]*)"), ("Headless Chrome", @"HeadlessChrome/([\d.]+)"),
                ("Bot", @"(?:bot|crawler|spider|crawling|slurp)\b/?([\d.]*)"),
            }.Select(r => (r.Item1, new Regex(r.Item2, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), 0)),
            .. new[]
            {
                ("curl", @"^curl/([\d.]+)"), ("Wget", @"^Wget/([\d.]+)"), ("Postman", @"PostmanRuntime/([\d.]+)"), ("Insomnia", @"^insomnia/([\d.]+)"),
                ("HTTPie", @"^HTTPie/([\d.]+)"), ("python-requests", @"python-requests/([\d.]+)"), ("Python urllib", @"Python-urllib/([\d.]+)"),
                ("aiohttp", @"aiohttp/([\d.]+)"), ("httpx", @"python-httpx/([\d.]+)"), ("OkHttp", @"okhttp/([\d.]+)"), ("Go net/http", @"Go-http-client/([\d.]+)"),
                ("axios", @"axios/([\d.]+)"), ("node-fetch", @"node-fetch/?([\d.]*)"), ("Node.js undici", @"^(?:undici|node)\b/?([\d.]*)"),
                ("Java HttpClient", @"Java-http-client/([\d.]+)"), ("Apache HttpClient", @"Apache-HttpClient/([\d.]+)"), ("Java", @"^Java/([\d._]+)"),
                ("PowerShell", @"PowerShell/([\d.]+)"), ("Dart", @"^Dart/([\d.]+)"), ("libwww-perl", @"libwww-perl/([\d.]+)"),
                (".NET HttpClient", @"^(?:Microsoft\.Net|dotnet)\S*/([\d.]+)"),
            }.Select(r => (r.Item1, new Regex(r.Item2, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), 1)),
            .. new[]
            {
                ("Edge", @"Edg(?:e|A|iOS)?/([\d.]+)"), ("Opera", @"(?:OPR|OPiOS|Opera)/([\d.]+)"), ("Samsung Internet", @"SamsungBrowser/([\d.]+)"),
                ("Yandex Browser", @"YaBrowser/([\d.]+)"), ("Vivaldi", @"Vivaldi/([\d.]+)"), ("UC Browser", @"UCBrowser/([\d.]+)"),
                ("Firefox", @"(?:Firefox|FxiOS)/([\d.]+)"), ("Chrome", @"(?:Chrome|CriOS)/([\d.]+)"),
                ("Internet Explorer", @"(?:MSIE |Trident/.*rv:)([\d.]+)"), ("Safari", @"Version/([\d.]+).*Safari/"),
            }.Select(r => (r.Item1, new Regex(r.Item2, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), 2)),
        ];
    }

    // Alternatives in priority order, each scanning the whole string (Android UAs also say Linux, iOS ones Mac OS X).
    [GeneratedRegex(@"^(?:.*?Windows Phone(?: OS)? ([\d.]+)|.*?Windows NT ([\d.]+)|.*?(?:iPhone|CPU) OS ([\d_]+)|.*?Mac OS X ([\d_.]+)|.*?Android ([\d.]+)|.*?(CrOS)|.*?(Linux)|.*?(Windows))", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex OsPattern();

    public static UserAgentInfo UserAgent(string ua)
    {
        ua = StripName(ua, "User-Agent");
        string client = "Unknown", version = "";
        var kind = -1;
        foreach (var (name, pattern, k) in UaRules.Clients)
            if (pattern.Match(ua) is { Success: true } m)
            {
                (client, version, kind) = (name, m.Groups[1].Value, k);
                break;
            }

        var ios = ua.Contains("iPhone", StringComparison.Ordinal) || ua.Contains("iPad", StringComparison.Ordinal) || ua.Contains("iPod", StringComparison.Ordinal);
        var os = "";
        if (OsPattern().Match(ua) is { Success: true } o)
        {
            if (o.Groups[1].Success) os = "Windows Phone " + o.Groups[1].Value;
            else if (o.Groups[2].Success) os = o.Groups[2].Value switch
            {
                "10.0" => "Windows 10/11", "6.3" => "Windows 8.1", "6.2" => "Windows 8", "6.1" => "Windows 7", "6.0" => "Windows Vista",
                "5.1" or "5.2" => "Windows XP", var v => "Windows NT " + v,
            };
            else if (o.Groups[3].Success) os = (ua.Contains("iPad", StringComparison.Ordinal) ? "iPadOS " : "iOS ") + o.Groups[3].Value.Replace('_', '.');
            else if (o.Groups[4].Success) os = "macOS " + o.Groups[4].Value.Replace('_', '.');
            else if (o.Groups[5].Success) os = "Android " + o.Groups[5].Value;
            else if (o.Groups[6].Success) os = "ChromeOS";
            else if (o.Groups[7].Success) os = ua.Contains("Ubuntu", StringComparison.Ordinal) ? "Ubuntu Linux" : "Linux";
            else os = "Windows";
        }

        var engine = kind != 2 ? ""
            : ios ? "WebKit"
            : client == "Firefox" ? "Gecko"
            : client == "Internet Explorer" ? "Trident"
            : client == "Edge" && ua.Contains("Edge/", StringComparison.Ordinal) ? "EdgeHTML"
            : ua.Contains("Chrome/", StringComparison.Ordinal) ? "Blink"
            : ua.Contains("AppleWebKit", StringComparison.Ordinal) ? "WebKit"
            : ua.Contains("Gecko/", StringComparison.Ordinal) ? "Gecko" : "";

        var device = kind switch
        {
            0 => "Bot",
            1 => "CLI / library",
            _ when ua.Contains("iPad", StringComparison.Ordinal) || ua.Contains("Tablet", StringComparison.OrdinalIgnoreCase)
                || (ua.Contains("Android", StringComparison.Ordinal) && !ua.Contains("Mobile", StringComparison.Ordinal)) => "Tablet",
            _ when ua.Contains("Mobi", StringComparison.Ordinal) || ua.Contains("iPhone", StringComparison.Ordinal) || ua.Contains("iPod", StringComparison.Ordinal) => "Mobile",
            _ when ua.Contains("SmartTV", StringComparison.OrdinalIgnoreCase) || ua.Contains("Tizen", StringComparison.Ordinal) || ua.Contains("Web0S", StringComparison.Ordinal) => "TV",
            -1 => "Unknown",
            _ => "Desktop",
        };
        return new(client, version, engine, os, device, kind == 0);
    }

    public static List<Field> UserAgentFields(UserAgentInfo u) =>
    [
        new(u.Bot ? "Bot" : u.Device == "CLI / library" ? "Client" : "Browser", u.Client + (u.Version.Length > 0 ? " " + u.Version : "")),
        new("Engine", u.Engine.Length > 0 ? u.Engine : "-"), new("OS", u.Os.Length > 0 ? u.Os : "-"), new("Device", u.Device), new("Is bot", u.Bot ? "yes" : "no"),
    ];
}
