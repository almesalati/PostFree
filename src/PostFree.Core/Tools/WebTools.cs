using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using PostFree.Core.Http;

namespace PostFree.Core.Tools;

using Field = KeyValuePair<string, string>;

/// <summary>Web, network, HTTP reference and generator tools of the Tools window.</summary>
public static class WebTools
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    const string Web = "Web", Network = "Network", Reference = "Reference", Generate = "Generate";

    static ToolOption Timeout() => new("timeout", "Timeout (seconds)", Default: "5", Placeholder: "5");

    static bool StartsWithAny(string text, params string[] prefixes)
    {
        var s = text.AsSpan().TrimStart();
        foreach (var p in prefixes)
            if (s.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // Declared before All, which reads it: static initializers run in order.
    /// <summary>Every generator name except those that can't generate (the send-time prompt).</summary>
    static readonly string[] FakeNames = [.. FakeData.All.Where(g => g.Category != "Input").Select(g => g.Name)];
    public static IReadOnlyList<DevTool> All { get; } =
    [
        // ---- Web ----
        DevTool.Sync("web-url", Web, "URL parser", "Split a URL into scheme, credentials, host (IDN), port, path, query and fragment; edit the query, normalize and rebuild it.",
            [
                ToolOption.Choice("host", "Host form", "As typed", "ASCII (punycode)", "Unicode"),
                new("set", "Set query params", Placeholder: "key=value&page=2"),
                new("remove", "Remove query params", Placeholder: "utm_source, utm_medium"),
                ToolOption.Flag("normalize", "Normalize (lowercase scheme and host, drop default port, remove dot segments, sort query)"),
            ], Url) with
        {
            InputHint = "Paste a URL",
            Keywords = "uri link parse query string idn punycode normalize rebuild host port path fragment",
            Detect = s => StartsWithAny(s, "http://", "https://", "ws://", "wss://"),
        },
        DevTool.Sync("web-query", Web, "Query string", "Query string to JSON and back (repeated keys as arrays, optional a[b] nesting); form-urlencoded encode and decode.",
            [
                ToolOption.Choice("mode", "Mode", "Auto", "Query → JSON", "JSON → query", "Form encode", "Form decode"),
                ToolOption.Flag("brackets", "Nested keys with brackets (a[b]=1, a[]=1)"),
            ], Query) with
        {
            InputHint = "Paste a query string, a URL or a JSON object",
            Keywords = "querystring params form urlencoded x-www-form-urlencoded qs search",
            Detect = s => s.TrimStart().StartsWith('?') && s.Contains('=', StringComparison.Ordinal),
        },
        DevTool.Sync("web-cookie", Web, "Cookie inspector", "Parse Set-Cookie (expiry, SameSite, Secure, prefix rules) and Cookie headers, or build a Set-Cookie.",
            [
                ToolOption.Choice("mode", "Mode", "Auto", "Set-Cookie", "Cookie header", "Build Set-Cookie"),
                new("name", "Build: name", Placeholder: "__Host-session"),
                new("value", "Build: value"),
                new("domain", "Build: Domain", Placeholder: "(host only)"),
                new("path", "Build: Path", Default: "/"),
                new("maxage", "Build: Max-Age (seconds)", Placeholder: "3600"),
                ToolOption.Choice("samesite", "Build: SameSite", "Lax", "Strict", "None", "(not set)"),
                ToolOption.Flag("secure", "Build: Secure", true),
                ToolOption.Flag("httponly", "Build: HttpOnly", true),
                ToolOption.Flag("partitioned", "Build: Partitioned"),
            ], (input, args) => Cookie(input, args, DateTimeOffset.UtcNow)) with
        {
            InputHint = "Paste Set-Cookie or Cookie headers",
            Keywords = "set-cookie samesite httponly secure expires max-age __host __secure chips partitioned",
            Chainable = false,
            Detect = s => StartsWithAny(s, "Set-Cookie:", "Cookie:"),
        },
        DevTool.Sync("web-user-agent", Web, "User-Agent parser", "Browser or client, version, engine, OS, device type and bot flag of a User-Agent string.", [],
            (input, _) =>
            {
                if (input.Trim().Length == 0) return ToolResult.Fail("Paste a User-Agent string");
                var u = HeaderParsers.UserAgent(input);
                var summary = u.Client + (u.Version.Length > 0 ? " " + u.Version : "") + (u.Engine.Length > 0 ? $" ({u.Engine})" : "")
                    + (u.Os.Length > 0 ? " on " + u.Os : "") + ", " + u.Device + (u.Bot ? " (bot)" : "");
                return new(summary, HeaderParsers.UserAgentFields(u));
            }) with
        {
            InputHint = "Paste a User-Agent string",
            Keywords = "ua browser detect bot crawler os device",
            Chainable = false,
            Detect = s => StartsWithAny(s, "Mozilla/", "User-Agent:"),
        },
        DevTool.Sync("web-headers", Web, "HTTP headers", "Explain raw HTTP headers (or a whole request/response head): every header, plus Cache-Control, Authorization, Content-Type, Accept, Link, HSTS, CSP and CORS in detail.",
            [], (input, _) => Headers(input, DateTimeOffset.UtcNow)) with
        {
            InputHint = "Paste raw headers, or a raw request or response",
            Keywords = "http header explain cache-control csp hsts cors authorization content-type accept link raw request response",
            Chainable = false,
            Detect = HeaderParsers.LooksLikeHeaders,
        },

        // ---- Network ----
        new DevTool("net-dns", Network, "DNS lookup", "Resolve A/AAAA records or reverse-look-up an IP with the system resolver; optionally any record type over DNS-over-HTTPS.",
            [
                ToolOption.Choice("type", "Record type (DNS-over-HTTPS)", "A", "AAAA", "CNAME", "MX", "TXT", "NS", "SOA", "CAA", "SRV", "PTR"),
                ToolOption.Flag("doh", "Use DNS-over-HTTPS (sends the name to Cloudflare, a third party)"),
                Timeout(),
            ], (input, args, ct) => NetworkProbe.Dns(input, args.Flag("doh"), args.Get("type", "A"), args.Int("timeout", 5), ct))
        {
            Live = false,
            Chainable = false,
            InputHint = "Host name or IP address",
            Keywords = "dns resolve lookup nslookup dig a aaaa mx txt cname ptr reverse doh",
        },
        new DevTool("net-port", Network, "Port check", "TCP connect check for host:port, a list or a range (80,443,8000-8010; up to 100 ports), with connect time per port.",
            [new("ports", "Ports (when the input has none)", Default: "80,443", Placeholder: "80,443,8000-8010"), Timeout()],
            (input, args, ct) => NetworkProbe.Ports(input, args.Get("ports", "80,443"), args.Int("timeout", 5), ct))
        {
            Live = false,
            Chainable = false,
            InputHint = "host:port, e.g. example.com:443",
            Keywords = "tcp port scan open connect telnet nc netcat reachability firewall",
        },
        new DevTool("net-ping", Network, "Ping", "ICMP echo with min/avg/max round-trip time and packet loss.",
            [new("count", "Count (up to 20)", Default: "4", Placeholder: "4"), Timeout()],
            (input, args, ct) => NetworkProbe.Ping(input, Math.Clamp(args.Int("count", 4), 1, NetworkProbe.MaxPings), args.Int("timeout", 5), ct))
        {
            Live = false,
            Chainable = false,
            InputHint = "Host name or IP address",
            Keywords = "ping icmp echo latency rtt packet loss reachability",
        },
        DevTool.Sync("net-cidr", Network, "CIDR calculator", "IPv4/IPv6 network, netmask, wildcard, broadcast, host range and count, address type, containment check, subnet split, and integer/hex/binary forms.",
            [
                new("contains", "Check whether this IP is inside", Placeholder: "10.1.2.3"),
                new("split", "Split into subnets of prefix", Placeholder: "24"),
            ], Cidr) with
        {
            InputHint = "CIDR (10.0.0.0/8, 2001:db8::/32) or an IP",
            Keywords = "cidr subnet netmask ip ipv4 ipv6 calculator network broadcast range private cgnat wildcard",
            Chainable = false,
            Detect = Tools.Cidr.LooksLikeCidr,
        },

        // ---- Reference ----
        DevTool.Sync("ref-http-status", Reference, "HTTP status codes", "Every registered HTTP status code plus common unofficial ones (nginx, Cloudflare, IIS): meaning, spec and when to use it.",
            [], (input, _) => Status(input)) with
        {
            InputHint = "Code (404, 4xx) or words (rate limit)",
            Keywords = "http status code response 404 500 redirect error reference",
            Chainable = false,
            Detect = s => s.Trim() is { Length: 3 } t && t[0] is >= '1' and <= '5' && char.IsAsciiDigit(t[1]) && char.IsAsciiDigit(t[2]),
        },
        DevTool.Sync("ref-http-headers", Reference, "HTTP headers reference", "Common request and response headers: what they do, direction, example, spec and security notes.",
            [], (input, _) => HeaderReference(input)) with
        {
            InputHint = "Header name or words (cache, security)",
            Keywords = "http header reference security hsts csp cors cache",
            Chainable = false,
        },
        DevTool.Sync("ref-mime", Reference, "MIME types", "File extension to MIME type and back, for about 300 common types.",
            [], (input, _) => Mime(input)) with
        {
            InputHint = "Extension (png, .pdf) or type (application/json)",
            Keywords = "mime content-type media type extension file",
            Chainable = false,
        },
        DevTool.Sync("ref-cors", Reference, "CORS explainer", "Whether a cross-origin request is simple or preflighted, and which headers the server must send; a cheat sheet when empty.",
            [
                new("origin", "Origin (the calling page)", Placeholder: "https://app.example"),
                ToolOption.Choice("method", "Method", "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"),
                new("headers", "Request headers", Placeholder: "Authorization, X-Request-ID"),
                new("contentType", "Content-Type", Placeholder: "application/json"),
                ToolOption.Flag("credentials", "With credentials (cookies, credentials: 'include')"),
            ], Cors) with
        {
            InputHint = "Target URL (optional)",
            Keywords = "cors preflight options origin access-control cross-origin",
            Chainable = false,
        },

        // ---- Generate ----
        DevTool.Sync("gen-cron", Generate, "Cron expression", "Explain a cron expression (5 or 6 fields, Quartz ? L W #, @daily) in plain English and list its next run times.",
            [
                new("count", "Next runs (up to 50)", Default: "10", Placeholder: "10"),
                ToolOption.Choice("tz", "Time zone", "Local", "UTC"),
                ToolOption.Choice("dow", "Day-of-week numbers", "Auto", "Unix (0-7, 0 = Sunday)", "Quartz (1-7, 1 = Sunday)"),
            ], (input, args) => Cron(input, args, DateTimeOffset.UtcNow, args.Get("tz") == "UTC" ? TimeZoneInfo.Utc : TimeZoneInfo.Local)) with
        {
            InputHint = "Cron expression, e.g. */15 9-17 * * MON-FRI",
            Keywords = "cron crontab schedule quartz next run explain",
            Chainable = false,
            Detect = LooksLikeCron,
        },
        DevTool.Sync("gen-lorem", Generate, "Lorem ipsum", "Placeholder text: words, sentences or paragraphs.",
            [
                ToolOption.Choice("unit", "Unit", "Paragraphs", "Sentences", "Words"),
                new("count", "Count", Default: "3", Placeholder: "3"),
                ToolOption.Flag("classic", "Start with \"Lorem ipsum dolor sit amet\"", true),
            ], (_, args) => Lorem(args)) with
        {
            NoInput = true,
            Chainable = false,
            Keywords = "lorem ipsum placeholder dummy text filler",
        },
        DevTool.Sync("gen-fake", Generate, "Fake data", "Many values of any dynamic-variable generator (names, emails, addresses, IDs...), as lines or a JSON array.",
            [
                new("generator", "Generator", ToolOptionKind.Choice, FakeNames[0], FakeNames),
                new("args", "Arguments", Placeholder: "e.g. 1 100 for $randomInt"),
                new("count", "Count (up to 1000)", Default: "10", Placeholder: "10"),
                ToolOption.Choice("format", "Format", "Lines", "JSON array"),
            ], (_, args) => Fake(args)) with
        {
            NoInput = true,
            Chainable = false,
            Keywords = "fake faker mock test data generator random name email dynamic variable",
        },
    ];

    // ---- Web ----

    internal static ToolResult Url(string input, ToolArgs args)
    {
        var u = UrlParts.Parse(input);
        foreach (var (k, v) in QueryString.Parse(args["set"])) u.SetParam(k, v ?? "");
        foreach (var k in args["remove"].Split([',', ' ', '&'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) u.RemoveParam(k);
        switch (args["host"])
        {
            case "ASCII (punycode)": u.Host = u.AsciiHost; break;
            case "Unicode": u.Host = u.UnicodeHost; break;
        }
        if (args.Flag("normalize")) u.Normalize();

        var f = new List<Field> { new("Scheme", u.Scheme) };
        if (u.HasAuthority && UrlParts.DefaultPort(u.Scheme) is not null) f.Add(new("Origin", u.Origin));
        if (u.User is not null) f.Add(new("User", UrlParts.Decode(u.User, false)));
        if (u.Password is not null) f.Add(new("Password", "***"));
        if (u.HasAuthority)
        {
            f.Add(new("Host", u.Host));
            var (ascii, unicode) = (u.AsciiHost, u.UnicodeHost);
            if (!ascii.Equals(u.Host, StringComparison.OrdinalIgnoreCase)) f.Add(new("Host (ASCII)", ascii));
            if (!unicode.Equals(u.Host, StringComparison.OrdinalIgnoreCase)) f.Add(new("Host (Unicode)", unicode));
            f.Add(new("Port", u.Port.Length > 0 ? u.Port : u.EffectivePort is { } p ? p.ToString(Inv) + " (default)" : "(none)"));
        }
        f.Add(new("Path", UrlParts.Decode(u.Path, false)));
        var segments = u.Segments;
        for (var i = 0; i < segments.Count; i++) f.Add(new($"Segment {i + 1}", segments[i]));
        if (u.Query is not null)
            foreach (var (k, v) in u.Query) f.Add(new("?" + UrlParts.Decode(k, true), v is null ? "(no value)" : UrlParts.Decode(v, true)));
        if (u.Fragment is not null) f.Add(new("Fragment", UrlParts.Decode(u.Fragment, false)));
        return new(u.ToString(), f);
    }

    internal static ToolResult Query(string input, ToolArgs args)
    {
        var brackets = args.Flag("brackets");
        return args.Get("mode", "Auto") switch
        {
            "JSON → query" => ToolResult.Text(QueryString.FromJson(input, brackets)),
            "Query → JSON" => ToolResult.Text(QueryString.ToJson(input, brackets)),
            "Form encode" => ToolResult.Text(WebUtility.UrlEncode(input)),
            "Form decode" => ToolResult.Text(WebUtility.UrlDecode(input)),
            _ => ToolResult.Text(input.TrimStart().StartsWith('{') ? QueryString.FromJson(input, brackets) : QueryString.ToJson(input, brackets)),
        };
    }

    static readonly HashSet<string> CookieAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "expires", "max-age", "domain", "path", "secure", "httponly", "samesite", "partitioned", "priority",
    };

    internal static ToolResult Cookie(string input, ToolArgs args, DateTimeOffset now)
    {
        var mode = args.Get("mode", "Auto");
        if (mode == "Build Set-Cookie")
        {
            var sameSite = args.Get("samesite", "Lax");
            var header = SetCookie.Build(args["name"].Trim(), args["value"], args["domain"].Trim(), args["path"].Trim(), args["maxage"].Trim(),
                sameSite == "(not set)" ? "" : sameSite, args.Flag("secure"), args.Flag("httponly"), args.Flag("partitioned"));
            return new("Set-Cookie: " + header, SetCookie.Parse(header, now).Fields(now));
        }
        var lines = input.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return ToolResult.Fail("Paste a Set-Cookie or Cookie header");
        var request = mode == "Cookie header" || (mode == "Auto" && IsCookieHeader(lines[0]));
        if (request)
        {
            var pairs = lines.SelectMany(HeaderParsers.CookieHeader).ToList();
            return new($"{pairs.Count} cookie(s): " + string.Join(", ", pairs.Select(p => p.Key)), pairs);
        }
        var fields = new List<Field>();
        var summary = new StringBuilder();
        foreach (var line in lines)
        {
            var c = SetCookie.Parse(line, now);
            var cf = c.Fields(now);
            fields.AddRange(lines.Length == 1 ? cf : cf.Select(x => new Field(c.Name + " › " + x.Key, x.Value)));
            summary.Append(c.Name).Append(": ").Append(cf[2].Value);
            if (c.Warnings.Count > 0) summary.Append(" · ").Append(c.Warnings.Count).Append(" warning(s)");
            summary.Append('\n');
        }
        return new(summary.ToString().TrimEnd('\n'), fields);
    }

    /// <summary>A Cookie request header: a <c>Cookie:</c> prefix, or pairs after the first that aren't Set-Cookie attributes.</summary>
    static bool IsCookieHeader(string line)
    {
        if (line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) return true;
        if (line.StartsWith("Set-Cookie:", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = line.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 1 && parts.Skip(1).Any(p => !CookieAttributes.Contains(p.Split('=')[0].Trim()));
    }

    internal static ToolResult Headers(string input, DateTimeOffset now)
    {
        if (input.Trim().Length == 0) return ToolResult.Fail("Paste raw HTTP headers");
        var raw = RawHttp.Parse(input);
        var output = new StringBuilder();
        var fields = new List<Field>();
        var response = false;
        if (raw.StartLine is { } start)
        {
            response = start.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase);
            var parts = start.Split(' ');
            if (response && parts.Length > 1 && int.TryParse(parts[1], NumberStyles.None, Inv, out var code))
            {
                var info = HttpReference.Status(code);
                fields.Add(new("Status", info is null ? code.ToString(Inv) : $"{code} {info.Name}: {info.Meaning}"));
                output.Append(start).Append('\n').Append("  ").Append(info?.Meaning ?? HttpReference.StatusClass(code)).Append("\n\n");
            }
            else
            {
                fields.Add(new("Request", start));
                output.Append(start).Append("\n\n");
            }
        }
        var corsDone = false;
        foreach (var (name, value) in raw.Headers)
        {
            output.Append(name).Append(": ").Append(value).Append('\n');
            if (HttpReference.Header(name) is { } h)
            {
                output.Append("  ").Append(h.Description).Append('\n');
                if (h.Security.Length > 0) output.Append("  Security: ").Append(h.Security).Append('\n');
            }
            else if (name.StartsWith(':')) output.Append("  HTTP/2 pseudo-header\n");
            else output.Append("  (not in the reference)\n");
            var isCors = name.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase);
            if (isCors && corsDone) continue;
            var details = isCors ? HeaderParsers.Cors(raw.Headers) : HeaderParsers.Details(name, value, raw.Headers, now);
            corsDone |= isCors;
            if (details is null) continue;
            foreach (var d in details)
            {
                output.Append("    ").Append(d.Key).Append(": ").Append(d.Value).Append('\n');
                fields.Add(new((isCors ? "CORS" : name) + " › " + d.Key, d.Value));
            }
        }
        if (response)
        {
            var names = raw.Headers.Select(h => h.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missing = new[] { "Strict-Transport-Security", "X-Content-Type-Options", "Content-Security-Policy" }.Where(n => !names.Contains(n)).ToList();
            if (missing.Count > 0)
            {
                output.Append("\nMissing security headers: ").Append(string.Join(", ", missing)).Append('\n');
                fields.Add(new("Missing security headers", string.Join(", ", missing)));
            }
        }
        return new(output.ToString().TrimEnd('\n'), fields);
    }

    // ---- Network ----

    internal static ToolResult Cidr(string input, ToolArgs args)
    {
        if (input.Trim().Length == 0) return ToolResult.Fail("Enter a CIDR such as 10.0.0.0/8 or an IP address");
        var net = Tools.Cidr.Parse(input);
        var bare = !input.Contains('/', StringComparison.Ordinal) && !input.Trim().Contains(' ', StringComparison.Ordinal);
        var f = new List<Field>();
        if (bare) f.Add(new("Address", net.Address.ToString()));
        else
        {
            f.Add(new("Network", net.ToString()));
            if (net.HostBitsSet) f.Add(new("Note", $"Host bits set: {net.Address} is inside {net}"));
            f.Add(new("Prefix", "/" + net.Prefix.ToString(Inv)));
            var mask = Tools.Cidr.FromInt(net.Mask, net.V4);
            f.Add(new("Netmask", mask.ToString()));
            if (net.V4)
            {
                f.Add(new("Wildcard", Tools.Cidr.FromInt(~net.Mask & uint.MaxValue, true).ToString()));
                f.Add(new("Broadcast", net.Prefix < 31 ? net.Last.ToString() : "(none)"));
            }
            else f.Add(new("Last address", net.Last.ToString()));
            f.Add(new("First host", net.FirstHost.ToString()));
            f.Add(new("Last host", net.LastHost.ToString()));
            f.Add(new("Usable hosts", net.UsableHosts.ToString("N0", Inv)));
            f.Add(new("Total addresses", net.TotalAddresses.ToString("N0", Inv)));
        }
        f.Add(new("Type", Tools.Cidr.Classify(bare ? net.Address : net.Network)));
        f.AddRange(Tools.Cidr.Conversions(net.Address));
        if (args["contains"].Trim() is { Length: > 0 } probe)
        {
            if (!IPAddress.TryParse(probe, out var ip)) return ToolResult.Fail($"'{probe}' is not an IP address");
            f.Add(new($"Contains {ip}", net.Contains(ip) ? "yes" : "no"));
        }
        var output = new StringBuilder(bare ? net.Address.ToString() : net.ToString());
        if (args["split"].Trim().TrimStart('/') is { Length: > 0 } split)
        {
            if (!int.TryParse(split, NumberStyles.None, Inv, out var prefix)) return ToolResult.Fail($"'{split}' is not a prefix length");
            const int Shown = 256;
            var subnets = net.Split(prefix);
            var total = System.Numerics.BigInteger.One << (prefix - net.Prefix);
            output.Append("\n\n").Append(total.ToString("N0", Inv)).Append(" subnet(s) of /").Append(prefix.ToString(Inv)).Append(":\n");
            foreach (var s in subnets.Take(Shown)) output.Append(s).Append('\n');
            if (total > Shown) output.Append("… and ").Append((total - Shown).ToString("N0", Inv)).Append(" more\n");
            f.Add(new("Subnets", $"{total.ToString("N0", Inv)} × /{prefix.ToString(Inv)}"));
        }
        return new(output.ToString().TrimEnd('\n'), f);
    }

    // ---- Reference ----

    internal static ToolResult Status(string input)
    {
        var matches = HttpReference.SearchStatus(input).ToList();
        var output = string.Join('\n', matches.Select(s => $"{s.Code}  {s.Name}{(s.Official ? "" : $"  [unofficial: {s.Spec}]")}  {s.Meaning}"));
        if (matches.Count == 0) return ToolResult.Text("No status code matches");
        if (int.TryParse(input.Trim(), NumberStyles.None, Inv, out var code) && HttpReference.Status(code) is { } x)
            return new(output,
            [
                new("Code", x.Code.ToString(Inv)), new("Name", x.Name), new("Class", HttpReference.StatusClass(x.Code)), new("Meaning", x.Meaning),
                new("When to use", x.Use), new("Spec", x.Spec), new("Official", x.Official ? "yes (IANA registry)" : "no (" + x.Spec + ")"),
            ]);
        return ToolResult.Text(output);
    }

    internal static ToolResult HeaderReference(string input)
    {
        var matches = HttpReference.SearchHeaders(input).ToList();
        if (matches.Count == 0) return ToolResult.Text("No header matches");
        var sb = new StringBuilder();
        foreach (var h in matches)
        {
            sb.Append(h.Name).Append(" (").Append(h.Direction).Append("): ").Append(h.Description).Append('\n');
            sb.Append("    ").Append(h.Example).Append("  · ").Append(h.Spec).Append('\n');
            if (h.Security.Length > 0) sb.Append("    Security: ").Append(h.Security).Append('\n');
        }
        var exact = HttpReference.Header(input.Trim().TrimEnd(':'));
        return new(sb.ToString().TrimEnd('\n'), exact is null ? null :
        [
            new("Header", exact.Name), new("Direction", exact.Direction), new("Description", exact.Description), new("Example", exact.Example),
            new("Spec", exact.Spec), new("Security", exact.Security.Length > 0 ? exact.Security : "-"),
        ]);
    }

    internal static ToolResult Mime(string input)
    {
        var matches = HttpReference.SearchMime(input).ToList();
        if (matches.Count == 0) return ToolResult.Text("No MIME type matches");
        var output = string.Join('\n', matches.Select(m => $".{m.Ext}  {m.Mime}"));
        var types = matches.Select(m => m.Mime).Distinct().ToList();
        return new(output, types.Count == 1 ? [new("MIME type", types[0]), new("Extensions", string.Join(", ", matches.Select(m => "." + m.Ext)))] : null);
    }

    internal static ToolResult Cors(string input, ToolArgs args)
    {
        var origin = args["origin"].Trim();
        var headers = args["headers"].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (input.Trim().Length == 0 && origin.Length == 0 && headers.Length == 0 && args["contentType"].Trim().Length == 0)
            return ToolResult.Text(HttpReference.CorsCheatSheet);
        var method = args.Get("method", "GET");
        var (same, preflight, reasons, preflightHeaders, response) =
            HttpReference.Cors(input.Trim(), origin, method, headers, args["contentType"], args.Flag("credentials"));
        var sb = new StringBuilder();
        if (same) return new("Same origin: CORS doesn't apply.", [new("Preflight", "no"), new("Why", reasons[0])]);
        sb.Append(preflight ? "Preflighted request: the browser first sends OPTIONS because\n" : "Simple request: no preflight.\n");
        foreach (var r in reasons) sb.Append("  - ").Append(r).Append('\n');
        if (preflight)
        {
            sb.Append("\nThe preflight (OPTIONS) response must send:\n");
            foreach (var h in preflightHeaders) sb.Append("  ").Append(h).Append('\n');
        }
        sb.Append("\nThe actual response must send:\n");
        foreach (var h in response) sb.Append("  ").Append(h).Append('\n');
        if (origin.Length == 0) sb.Append("\nSet the Origin option to the calling page's origin for exact values.\n");
        return new(sb.ToString().TrimEnd('\n'), [new("Preflight", preflight ? "yes" : "no"), new("Credentials", args.Flag("credentials") ? "yes" : "no")]);
    }

    // ---- Generate ----

    /// <summary>Cheap shape check: a cron macro, or 5 to 7 fields of digits, <c>* ? / , - L W #</c> and three-letter names.</summary>
    public static bool LooksLikeCron(string text)
    {
        var s = text.Trim();
        if (s.Length is 0 or > 200) return false;
        if (s[0] == '@') return s.ToLowerInvariant() is "@yearly" or "@annually" or "@monthly" or "@weekly" or "@daily" or "@midnight" or "@hourly" or "@reboot";
        var fields = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length is < 5 or > 7) return false;
        var hasDigitOrStar = false;
        foreach (var f in fields)
        {
            for (var i = 0; i < f.Length; i++)
            {
                var c = f[i];
                if (char.IsAsciiDigit(c) || c is '*' or '?' or '/' or ',' or '-' or 'L' or 'W' or '#') { hasDigitOrStar |= c is '*' || char.IsAsciiDigit(c); continue; }
                if (!char.IsAsciiLetter(c)) return false;
                var run = i;
                while (run < f.Length && char.IsAsciiLetter(f[run])) run++;
                if (run - i != 3) return false;
                i = run - 1;
            }
        }
        return hasDigitOrStar;
    }

    internal static ToolResult Cron(string input, ToolArgs args, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (input.Trim().Length == 0) return ToolResult.Fail("Enter a cron expression, e.g. 0 9 * * MON-FRI");
        var numbering = args.Get("dow", "Auto") switch
        {
            var d when d.StartsWith("Unix", StringComparison.Ordinal) => CronDayNumbering.Unix,
            var d when d.StartsWith("Quartz", StringComparison.Ordinal) => CronDayNumbering.Quartz,
            _ => CronDayNumbering.Auto,
        };
        var cron = CronExpression.Parse(input, numbering);
        var description = cron.Describe();
        var f = new List<Field> { new("Description", description) };
        if (!cron.AtStartup)
        {
            string[] labels = ["Second", "Minute", "Hour", "Day of month", "Month", "Day of week", "Year"];
            for (var i = 0; i < labels.Length; i++)
                if (i > 0 || cron.HasSeconds) f.Add(new(labels[i], cron.Fields[i]));
            f.Add(new("Day-of-week numbers", cron.Quartz ? "Quartz (1 = Sunday)" : "Unix (0 or 7 = Sunday)"));
        }
        var runs = cron.NextRuns(now, zone, Math.Clamp(args.Int("count", 10), 1, 50));
        var sb = new StringBuilder(description);
        if (runs.Count > 0)
        {
            f.Add(new("Next run", runs[0].ToString("yyyy-MM-dd HH:mm:ss zzz", Inv)));
            sb.Append("\n\nNext runs (").Append(zone == TimeZoneInfo.Utc ? "UTC" : zone.DisplayName).Append("):\n");
            foreach (var r in runs) sb.Append(r.ToString("ddd yyyy-MM-dd HH:mm:ss zzz", Inv)).Append('\n');
        }
        else if (!cron.AtStartup) sb.Append("\n\nNo future run times (the date never occurs).");
        return new(sb.ToString().TrimEnd('\n'), f);
    }

    const string Classic = "Lorem ipsum dolor sit amet, consectetur adipiscing elit.";

    internal static ToolResult Lorem(ToolArgs args)
    {
        var unit = args.Get("unit", "Paragraphs");
        var count = args.Int("count", 3);
        var max = unit switch { "Words" => 1000, "Sentences" => 500, _ => 100 };
        if (count < 1 || count > max) return ToolResult.Fail($"Count must be 1 to {max}");
        var classic = args.Flag("classic");
        string text;
        if (unit == "Words")
        {
            string[] lead = classic ? ["Lorem", "ipsum", "dolor", "sit", "amet"] : [];
            var take = Math.Min(count, lead.Length);
            var rest = count - take;
            text = string.Join(' ', lead.Take(take).Concat(rest > 0 ? (FakeData.Generate("$randomLoremWords " + rest.ToString(Inv)) ?? "").Split(' ') : []));
        }
        else
        {
            var one = unit == "Sentences" ? "$randomLoremSentence" : "$randomLoremParagraph";
            text = string.Join(unit == "Sentences" ? " " : "\n\n", Enumerable.Range(0, count).Select(_ => FakeData.Generate(one) ?? ""));
            if (classic && text.IndexOf('.') is >= 0 and var dot) text = Classic + text[(dot + 1)..];
        }
        return ToolResult.Text(text);
    }


    static readonly JsonWriterOptions JsonIndented = new() { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static ToolResult Fake(ToolArgs args)
    {
        var name = args.Get("generator", FakeNames[0]);
        if (FakeData.Find(name) is null) return ToolResult.Fail($"Unknown generator {name}");
        var count = args.Int("count", 10);
        if (count is < 1 or > 1000) return ToolResult.Fail("Count must be 1 to 1000");
        var expression = args["args"].Trim() is { Length: > 0 } a ? name + " " + a : name;
        if (FakeData.Generate(expression) is not { } first) return ToolResult.Fail($"These arguments don't apply to {name}");
        var values = new List<string>(count) { first };
        for (var i = 1; i < count; i++) values.Add(FakeData.Generate(expression) ?? "");
        if (args["format"] != "JSON array") return ToolResult.Text(string.Join('\n', values));
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, JsonIndented))
        {
            w.WriteStartArray();
            foreach (var v in values) w.WriteStringValue(v);
            w.WriteEndArray();
        }
        return ToolResult.Text(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
    }
}
