using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using PostFree.Core.Tools;

namespace PostFree.Core.Tests;

public class WebToolsTests
{
    static readonly DateTimeOffset Now = new(2026, 1, 1, 10, 7, 30, TimeSpan.Zero); // a Thursday

    static ToolArgs Args(params (string Key, string Value)[] values) => new(values.ToDictionary(v => v.Key, v => v.Value));
    static string F(ToolResult r, string key) => r.Fields!.First(f => f.Key == key).Value;
    static DevTool Tool(string id) => WebTools.All.Single(t => t.Id == id);
    static void JsonEqual(string expected, string actual) => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)), actual);

    // ---- Registry ----

    [Fact]
    public void Registry_ids_categories_and_flags()
    {
        var prefixes = new Dictionary<string, string> { ["Web"] = "web-", ["Network"] = "net-", ["Reference"] = "ref-", ["Generate"] = "gen-" };
        Assert.Equal(WebTools.All.Count, WebTools.All.Select(t => t.Id).Distinct().Count());
        foreach (var t in WebTools.All)
        {
            Assert.StartsWith(prefixes[t.Category], t.Id);
            Assert.False(string.IsNullOrWhiteSpace(t.Description));
        }
        Assert.All(WebTools.All.Where(t => t.Id is "net-dns" or "net-port" or "net-ping"), t => Assert.False(t.Live));
        Assert.True(Tool("net-cidr").Live);
        Assert.True(Tool("gen-lorem").NoInput && Tool("gen-fake").NoInput);
    }

    [Fact]
    public async Task Offline_tools_never_throw_on_bad_input()
    {
        foreach (var t in WebTools.All.Where(t => t.Live))
            foreach (var input in new[] { "", "   ", "%%%", "{", "http://", "a=1; b", "::/200", "* * *", "\n\n" })
            {
                var r = await t.Run(input, ToolArgs.Empty, TestContext.Current.CancellationToken);
                Assert.NotNull(r);
            }
    }

    [Fact]
    public void Detect_shapes()
    {
        Assert.True(Tool("web-url").Detect!("https://example.com/a?b=1"));
        Assert.True(Tool("web-url").Detect!("wss://example.com/socket"));
        Assert.False(Tool("web-url").Detect!("example.com"));
        Assert.True(Tool("web-headers").Detect!("Content-Type: text/html\nX-A: b"));
        Assert.True(Tool("web-headers").Detect!("GET /a HTTP/1.1\nHost: x"));
        Assert.True(Tool("web-headers").Detect!("HTTP/2 200\ncontent-type: text/html"));
        Assert.False(Tool("web-headers").Detect!("hello world"));
        Assert.True(Tool("net-cidr").Detect!("10.0.0.0/8"));
        Assert.True(Tool("net-cidr").Detect!("2001:db8::/32"));
        Assert.False(Tool("net-cidr").Detect!("hello/8"));
        Assert.True(Tool("gen-cron").Detect!("*/5 * * * *"));
        Assert.True(Tool("gen-cron").Detect!("0 9 * * MON-FRI"));
        Assert.True(Tool("gen-cron").Detect!("0 15 10 ? * 6L"));
        Assert.True(Tool("gen-cron").Detect!("@daily"));
        Assert.False(Tool("gen-cron").Detect!("hello world foo bar baz"));
        Assert.True(Tool("ref-http-status").Detect!("404"));
        Assert.True(Tool("web-cookie").Detect!("Set-Cookie: a=b"));
    }

    // ---- URL ----

    [Fact]
    public void Url_parses_parts_and_round_trips()
    {
        const string url = "https://user:pa%40ss@Bücher.example:8443/a/b%20c/?q=1&q=2&x&name=J%C3%BCrgen+M#frag";
        var r = WebTools.Url(url, ToolArgs.Empty);
        Assert.Equal(url, r.Output);
        Assert.Equal("user", F(r, "User"));
        Assert.Equal("***", F(r, "Password"));
        Assert.Equal("xn--bcher-kva.example", F(r, "Host (ASCII)"));
        Assert.Equal("8443", F(r, "Port"));
        Assert.Equal("b c", F(r, "Segment 2"));
        Assert.Equal(["1", "2"], r.Fields!.Where(f => f.Key == "?q").Select(f => f.Value));
        Assert.Equal("(no value)", F(r, "?x"));
        Assert.Equal("Jürgen M", F(r, "?name"));
        Assert.Equal("frag", F(r, "Fragment"));
        Assert.DoesNotContain(r.Fields!, f => f.Value.Contains("pa@ss", StringComparison.Ordinal));
    }

    [Fact]
    public void Url_default_port_ipv6_and_host_forms()
    {
        Assert.Equal("443 (default)", F(WebTools.Url("https://example.com", ToolArgs.Empty), "Port"));
        Assert.Equal("80 (default)", F(WebTools.Url("ws://example.com/socket", ToolArgs.Empty), "Port"));
        var v6 = WebTools.Url("http://[::1]:8080/x", ToolArgs.Empty);
        Assert.Equal("[::1]", F(v6, "Host"));
        Assert.Equal("8080", F(v6, "Port"));
        Assert.Equal("https://bücher.example/", WebTools.Url("https://xn--bcher-kva.example/", Args(("host", "Unicode"))).Output);
        Assert.Equal("https://xn--bcher-kva.example/", WebTools.Url("https://bücher.example/", Args(("host", "ASCII (punycode)"))).Output);
        Assert.Throws<FormatException>(() => UrlParts.Parse("example.com/path"));
    }

    [Fact]
    public void Url_edit_and_normalize()
    {
        var r = WebTools.Url("HTTP://Example.COM:80/a/./b/../c?b=2&a=1&a=3&utm_source=x#top",
            Args(("set", "a=9&new=hello world"), ("remove", "utm_source"), ("normalize", "true")));
        Assert.Equal("http://example.com/a/c?a=9&b=2&new=hello%20world#top", r.Output);
        Assert.Equal("/a/g", UrlParts.RemoveDotSegments("/a/b/c/./../../g"));
        Assert.Equal("mid/6", UrlParts.RemoveDotSegments("mid/content=5/../6"));
        Assert.Equal("/a/", UrlParts.RemoveDotSegments("/a/b/.."));
        Assert.Equal("https://example.com/", WebTools.Url("https://example.com", Args(("normalize", "true"))).Output);
    }

    // ---- Query ----

    [Fact]
    public async Task Query_to_json_and_back()
    {
        JsonEqual("""{"a":["1","2"],"b":"hello world","c":null}""", WebTools.Query("?a=1&a=2&b=hello+world&c", ToolArgs.Empty).Output);
        JsonEqual("""{"q":"x"}""", WebTools.Query("https://example.com/s?q=x#frag", ToolArgs.Empty).Output);
        JsonEqual("""{"user":{"name":"Ann","tags":["x","y"]},"page":"2"}""",
            WebTools.Query("user[name]=Ann&user[tags][]=x&user[tags][]=y&page=2", Args(("brackets", "true"))).Output);
        JsonEqual("""{"user[name]":"Ann"}""", WebTools.Query("user[name]=Ann", ToolArgs.Empty).Output);

        Assert.Equal("a=1&a=2&b=x%20y&n&o=%7B%22k%22%3A%22v%22%7D",
            WebTools.Query("""{"a":[1,2],"b":"x y","n":null,"o":{"k":"v"}}""", ToolArgs.Empty).Output);
        Assert.Equal("o[k]=v&l[]=a&l[]=b", WebTools.Query("""{"o":{"k":"v"},"l":["a","b"]}""", Args(("brackets", "true"))).Output);
        JsonEqual("""{"o":{"k":"v"},"l":["a","b"]}""", WebTools.Query("o[k]=v&l[]=a&l[]=b", Args(("brackets", "true"))).Output);

        Assert.Equal("a+b%26c%3D%C3%BC", WebTools.Query("a b&c=ü", Args(("mode", "Form encode"))).Output);
        Assert.Equal("a b&c=ü", WebTools.Query("a+b%26c%3D%C3%BC", Args(("mode", "Form decode"))).Output);
        Assert.NotNull((await Tool("web-query").Run("""{"a":1""", ToolArgs.Empty, TestContext.Current.CancellationToken)).Error);
    }

    // ---- Cookies ----

    [Fact]
    public void SetCookie_expiry_max_age_wins_over_expires()
    {
        var c = SetCookie.Parse("Set-Cookie: id=abc; Max-Age=3600; Expires=Wed, 21 Oct 2015 07:28:00 GMT; Secure; HttpOnly; SameSite=Strict; Partitioned", Now);
        Assert.Equal(("id", "abc"), (c.Name, c.Value));
        Assert.Equal(Now.AddHours(1), c.Expiry);
        Assert.Contains(c.Warnings, w => w.Contains("Max-Age wins", StringComparison.Ordinal));
        Assert.True(c.Secure && c.HttpOnly && c.Partitioned);

        Assert.Equal(new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), SetCookie.Parse("a=1; Expires=Fri, 02 Jan 2026 00:00:00 GMT", Now).Expiry);
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), SetCookie.Parse("a=1; expires=Fri, 02-Jan-2026 00:00:00 GMT", Now).Expiry);
        Assert.Null(SetCookie.Parse("a=1; Path=/", Now).Expiry);
        Assert.Equal(DateTimeOffset.MinValue, SetCookie.Parse("a=1; Max-Age=0", Now).Expiry);
        Assert.Equal(DateTimeOffset.MinValue, SetCookie.Parse("a=1; Expires=Thu, 01 Jan 1970 00:00:00 GMT", Now).Expiry);
        Assert.Contains(SetCookie.Parse("a=1; Max-Age=63072000", Now).Warnings, w => w.Contains("400 days", StringComparison.Ordinal));
        Assert.StartsWith("Session", F(WebTools.Cookie("a=1; Path=/", ToolArgs.Empty, Now), "Expires"));
    }

    [Fact]
    public void SetCookie_prefix_and_samesite_rules()
    {
        Assert.Empty(SetCookie.Parse("__Host-s=1; Secure; Path=/", Now).Warnings);
        Assert.Contains(SetCookie.Parse("__Host-s=1; Secure; Path=/; Domain=example.com", Now).Warnings, w => w.Contains("forbids Domain", StringComparison.Ordinal));
        Assert.Contains(SetCookie.Parse("__Host-s=1; Secure", Now).Warnings, w => w.Contains("Path=/", StringComparison.Ordinal));
        Assert.Contains(SetCookie.Parse("__Secure-s=1", Now).Warnings, w => w.Contains("requires Secure", StringComparison.Ordinal));
        Assert.Empty(SetCookie.Parse("__Secure-s=1; Secure", Now).Warnings);
        Assert.Contains(SetCookie.Parse("s=1; SameSite=None", Now).Warnings, w => w.Contains("SameSite=None requires Secure", StringComparison.Ordinal));
        Assert.Contains(SetCookie.Parse("s=1; SameSite=Bogus", Now).Warnings, w => w.Contains("treated as Lax", StringComparison.Ordinal));
    }

    [Fact]
    public void Cookie_tool_request_header_and_build()
    {
        var req = WebTools.Cookie("Cookie: a=1; b=two", ToolArgs.Empty, Now);
        Assert.Equal("1", F(req, "a"));
        Assert.Equal("two", F(req, "b"));
        Assert.Equal("1", F(WebTools.Cookie("a=1; theme=dark", ToolArgs.Empty, Now), "a")); // auto: theme isn't an attribute
        Assert.Equal("Strict", F(WebTools.Cookie("a=1; SameSite=Strict", ToolArgs.Empty, Now), "SameSite"));

        var multi = WebTools.Cookie("Set-Cookie: a=1; Secure\nSet-Cookie: b=2", ToolArgs.Empty, Now);
        Assert.Equal("1", F(multi, "a › Value"));
        Assert.Equal("2", F(multi, "b › Value"));

        var built = WebTools.Cookie("", Args(("mode", "Build Set-Cookie"), ("name", "__Host-id"), ("value", "x"), ("path", "/"), ("maxage", "3600"),
            ("samesite", "Lax"), ("secure", "true"), ("httponly", "true")), Now);
        Assert.Equal("Set-Cookie: __Host-id=x; Path=/; Max-Age=3600; SameSite=Lax; Secure; HttpOnly", built.Output);
        Assert.DoesNotContain(built.Fields!, f => f.Key == "Warning");
    }

    // ---- User-Agent ----

    [Theory]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36",
        "Chrome", "124.0.0.0", "Blink", "Windows 10/11", "Desktop", false)]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36 Edg/124.0.2478.80",
        "Edge", "124.0.2478.80", "Blink", "Windows 10/11", "Desktop", false)]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X 14.4; rv:125.0) Gecko/20100101 Firefox/125.0",
        "Firefox", "125.0", "Gecko", "macOS 14.4", "Desktop", false)]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 17_4 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.4 Mobile/15E148 Safari/604.1",
        "Safari", "17.4", "WebKit", "iOS 17.4", "Mobile", false)]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 17_4 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) CriOS/124.0.6367.88 Mobile/15E148 Safari/604.1",
        "Chrome", "124.0.6367.88", "WebKit", "iOS 17.4", "Mobile", false)]
    [InlineData("Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Mobile Safari/537.36",
        "Chrome", "124.0.0.0", "Blink", "Android 14", "Mobile", false)]
    [InlineData("curl/8.7.1", "curl", "8.7.1", "", "", "CLI / library", false)]
    [InlineData("Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)", "Googlebot", "2.1", "", "", "Bot", true)]
    public void UserAgent_samples(string ua, string client, string version, string engine, string os, string device, bool bot) =>
        Assert.Equal(new UserAgentInfo(client, version, engine, os, device, bot), HeaderParsers.UserAgent(ua));

    // ---- Headers ----

    [Fact]
    public void Header_value_parsers()
    {
        var cc = HeaderParsers.CacheControl("public, max-age=3600, stale-while-revalidate=60");
        Assert.Contains("3600 s (1 h 0 min)", cc.Single(f => f.Key == "max-age=3600").Value, StringComparison.Ordinal);
        Assert.Contains("Any cache", cc.Single(f => f.Key == "public").Value, StringComparison.Ordinal);

        var basic = HeaderParsers.Authorization("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:secret")));
        Assert.Equal("alice:***", basic.Single(f => f.Key == "Credentials").Value);
        Assert.StartsWith("JWT (alg=HS256, typ=JWT)", HeaderParsers.Authorization("Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.e30.c2ln").Single(f => f.Key == "Token").Value);
        Assert.StartsWith("Opaque", HeaderParsers.Authorization("Bearer abc123").Single(f => f.Key == "Token").Value);
        var digest = HeaderParsers.Authorization("Digest username=\"Mufasa\", realm=\"test\", nonce=\"n\", response=\"6629fae4\"");
        Assert.Equal("Mufasa", digest.Single(f => f.Key == "username").Value);
        Assert.Equal("***", digest.Single(f => f.Key == "response").Value);

        Assert.Equal("----abc", HeaderParsers.ContentType("multipart/form-data; boundary=----abc").Single(f => f.Key == "Multipart boundary").Value);
        var problem = HeaderParsers.ContentType("application/problem+json; charset=utf-8");
        Assert.Contains("+json", problem.Single(f => f.Key == "Subtype").Value, StringComparison.Ordinal);
        Assert.Equal("utf-8", problem.Single(f => f.Key == "Charset").Value);

        Assert.Equal(["application/json", "text/html", "*/*"], HeaderParsers.Accept("text/html;q=0.8, application/json, */*;q=0.1").Select(f => f.Key));
        var links = HeaderParsers.Link("<https://a.test/?page=2>; rel=\"next\", <https://a.test/?page=9>; rel=\"last\"");
        Assert.Equal("https://a.test/?page=2", links.Single(f => f.Key == "rel=next").Value);
        Assert.Equal("https://a.test/?page=9", links.Single(f => f.Key == "rel=last").Value);

        Assert.Contains(HeaderParsers.Hsts("max-age=300; preload"), f => f.Key == "Warning");
        Assert.DoesNotContain(HeaderParsers.Hsts("max-age=63072000; includeSubDomains; preload"), f => f.Key == "Warning");
        var csp = HeaderParsers.Csp("default-src 'self'; script-src 'self' 'unsafe-inline'; frame-ancestors 'none'");
        Assert.Equal("'self' 'unsafe-inline'", csp.Single(f => f.Key == "script-src").Value);
        Assert.Contains(csp, f => f.Key == "Warning" && f.Value.Contains("unsafe-inline", StringComparison.Ordinal));
        Assert.Contains(HeaderParsers.Cors([new("Access-Control-Allow-Origin", "*"), new("Access-Control-Allow-Credentials", "true")]),
            f => f.Key == "Warning" && f.Value.Contains("rejected", StringComparison.Ordinal));
    }

    [Fact]
    public void Headers_tool_explains_a_raw_response()
    {
        var r = WebTools.Headers("HTTP/1.1 404 Not Found\r\nContent-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nX-Custom: 1\r\n"
            + "Access-Control-Allow-Origin: https://a.test\r\nAccess-Control-Allow-Methods: GET\r\n\r\n<html>body</html>", Now);
        Assert.StartsWith("404 Not Found", F(r, "Status"));
        Assert.Equal("utf-8", F(r, "Content-Type › Charset"));
        Assert.Equal("Only https://a.test", F(r, "CORS › Origins"));
        Assert.Contains("Strict-Transport-Security", F(r, "Missing security headers"), StringComparison.Ordinal);
        Assert.Contains("(not in the reference)", r.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("<html>", r.Output, StringComparison.Ordinal);

        var req = WebTools.Headers("GET /a HTTP/1.1\nHost: x.test\nUser-Agent: curl/8.0\nAuthorization: Basic YTpi", Now);
        Assert.Equal("GET /a HTTP/1.1", F(req, "Request"));
        Assert.Equal("a:***", F(req, "Authorization › Credentials"));
        Assert.Equal("curl 8.0", F(req, "User-Agent › Client"));
    }

    // ---- CIDR ----

    [Fact]
    public void Cidr_ipv4()
    {
        var r = WebTools.Cidr("192.168.1.77/24", Args(("contains", "192.168.1.200")));
        Assert.Equal("192.168.1.0/24", r.Output);
        Assert.Equal("255.255.255.0", F(r, "Netmask"));
        Assert.Equal("0.0.0.255", F(r, "Wildcard"));
        Assert.Equal("192.168.1.255", F(r, "Broadcast"));
        Assert.Equal("192.168.1.1", F(r, "First host"));
        Assert.Equal("192.168.1.254", F(r, "Last host"));
        Assert.Equal("254", F(r, "Usable hosts"));
        Assert.Equal("Private (RFC 1918)", F(r, "Type"));
        Assert.Equal("yes", F(r, "Contains 192.168.1.200"));
        Assert.Contains(r.Fields!, f => f.Key == "Note");
        Assert.Equal("no", F(WebTools.Cidr("192.168.1.0/24", Args(("contains", "192.168.2.1"))), "Contains 192.168.2.1"));

        Assert.Equal(2, (int)Cidr.Parse("10.0.0.0/31").UsableHosts);
        Assert.Equal(1, (int)Cidr.Parse("10.0.0.1/32").UsableHosts);
        Assert.Equal(16, Cidr.Parse("10.0.0.0 255.255.0.0").Prefix);
        Assert.Equal(16, Cidr.Parse("10.0.0.0/255.255.0.0").Prefix);
        Assert.Throws<FormatException>(() => Cidr.Parse("10.0.0.0 255.0.255.0"));
        Assert.Throws<FormatException>(() => Cidr.Parse("10.0.0.0/33"));
        Assert.Equal(BigInteger.Pow(2, 32), Cidr.Parse("0.0.0.0/0").TotalAddresses);

        var split = WebTools.Cidr("10.0.0.0/24", Args(("split", "/26")));
        Assert.Equal(["10.0.0.0/26", "10.0.0.64/26", "10.0.0.128/26", "10.0.0.192/26"], split.Output.Split('\n').Skip(3));

        var ip = WebTools.Cidr("192.168.1.1", ToolArgs.Empty);
        Assert.Equal("3232235777", F(ip, "Integer"));
        Assert.Equal("0xc0a80101", F(ip, "Hex"));
        Assert.Equal("11000000.10101000.00000001.00000001", F(ip, "Binary"));
    }

    [Fact]
    public void Cidr_ipv6()
    {
        var net = Cidr.Parse("2001:db8::/32");
        Assert.Equal(BigInteger.Pow(2, 96), net.TotalAddresses);
        Assert.Equal(IPAddress.Parse("2001:db8:ffff:ffff:ffff:ffff:ffff:ffff"), net.Last);
        Assert.True(net.Contains(IPAddress.Parse("2001:db8:1::5")));
        Assert.False(net.Contains(IPAddress.Parse("2001:db9::1")));
        Assert.False(net.Contains(IPAddress.Parse("10.0.0.1")));
        Assert.Equal(BigInteger.Pow(2, 128), Cidr.Parse("::/0").TotalAddresses);
        Assert.Equal(["2001:db8::/34", "2001:db8:4000::/34", "2001:db8:8000::/34", "2001:db8:c000::/34"], net.Split(34).Select(s => s.ToString()));
        var r = WebTools.Cidr("2001:db8::1/64", ToolArgs.Empty);
        Assert.Equal("2001:db8::/64", r.Output);
        Assert.Equal("Documentation", F(r, "Type"));
        Assert.Equal("2001:0db8:0000:0000:0000:0000:0000:0001", F(r, "Expanded"));
    }

    [Theory]
    [InlineData("100.64.1.1", "Shared / CGNAT (RFC 6598)")]
    [InlineData("127.0.0.1", "Loopback")]
    [InlineData("169.254.10.1", "Link-local (APIPA)")]
    [InlineData("172.20.0.1", "Private (RFC 1918)")]
    [InlineData("224.0.0.251", "Multicast")]
    [InlineData("255.255.255.255", "Limited broadcast")]
    [InlineData("8.8.8.8", "Public")]
    [InlineData("::1", "Loopback")]
    [InlineData("fe80::1", "Link-local")]
    [InlineData("fd12:3456::1", "Unique local (private, RFC 4193)")]
    [InlineData("ff02::1", "Multicast")]
    [InlineData("2606:4700::1111", "Global unicast (public)")]
    public void Cidr_classification(string ip, string expected) => Assert.Equal(expected, Cidr.Classify(IPAddress.Parse(ip)));

    // ---- Cron ----

    static List<DateTimeOffset> Runs(string cron, int count, DateTimeOffset? from = null, TimeZoneInfo? zone = null) =>
        CronExpression.Parse(cron).NextRuns(from ?? Now, zone ?? TimeZoneInfo.Utc, count);

    static DateTimeOffset Utc(int y, int m, int d, int h = 0, int min = 0, int s = 0) => new(y, m, d, h, min, s, TimeSpan.Zero);

    [Fact]
    public void Cron_next_runs()
    {
        Assert.Equal([Utc(2026, 1, 1, 10, 15), Utc(2026, 1, 1, 10, 30), Utc(2026, 1, 1, 10, 45)], Runs("*/15 * * * *", 3));
        Assert.Equal([Utc(2026, 1, 2, 9), Utc(2026, 1, 5, 9)], Runs("0 9 * * MON-FRI", 2));
        Assert.Equal([Utc(2026, 1, 31), Utc(2026, 2, 28), Utc(2026, 3, 31)], Runs("0 0 L * ?", 3));
        Assert.Equal([Utc(2026, 1, 30, 10, 15)], Runs("0 15 10 ? * 6L", 1)); // Quartz: 6 = Friday
        Assert.Equal([Utc(2026, 1, 9, 12), Utc(2026, 2, 13, 12)], Runs("0 12 * * FRI#2", 2));
        Assert.Equal([Utc(2026, 1, 15), Utc(2026, 2, 16), Utc(2026, 3, 16)], Runs("0 0 15W * *", 3)); // Feb/Mar 15 are Sundays
        Assert.Equal([Utc(2026, 1, 30), Utc(2026, 2, 27)], Runs("0 0 LW * *", 2));
        Assert.Equal([Utc(2026, 1, 2), Utc(2026, 1, 9), Utc(2026, 1, 13), Utc(2026, 1, 16)], Runs("0 0 13 * 5", 4)); // 13th OR Friday
        Assert.Equal([Utc(2026, 1, 1, 22), Utc(2026, 1, 1, 23), Utc(2026, 1, 2, 0), Utc(2026, 1, 2, 1), Utc(2026, 1, 2, 2), Utc(2026, 1, 2, 22)], Runs("0 22-2 * * *", 6));
        Assert.Equal([Utc(2026, 1, 1, 10, 7, 40), Utc(2026, 1, 1, 10, 7, 50)], Runs("*/10 * * * * *", 2));
        Assert.Equal([Utc(2026, 1, 2)], Runs("@daily", 1));
        Assert.Equal([Utc(2027, 1, 1)], Runs("0 0 0 1 1 ? 2027", 1));
        Assert.Empty(Runs("0 0 30 2 *", 1));
        Assert.Empty(Runs("@reboot", 1));
        Assert.Equal([Utc(2026, 1, 4)], Runs("0 0 * * 7", 1)); // Unix: 7 is Sunday too
    }

    [Fact]
    public void Cron_time_zones_and_dst()
    {
        var ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var run = Runs("0 9 * * *", 1, Utc(2026, 1, 1), ny).Single();
        Assert.Equal(Utc(2026, 1, 1, 14), run.ToUniversalTime());
        Assert.Equal(TimeSpan.FromHours(-5), run.Offset);
        // 2026-03-08 02:30 doesn't exist in New York (clocks jump 02:00 → 03:00).
        Assert.Equal([new DateTimeOffset(2026, 3, 9, 2, 30, 0, TimeSpan.FromHours(-4))], Runs("30 2 * * *", 1, Utc(2026, 3, 7, 12), ny));
    }

    [Theory]
    [InlineData("0 9 * * 1-5", "At 09:00, Monday through Friday")]
    [InlineData("*/5 9-17 * * 1-5", "Every 5 minutes, hours 9 through 17, Monday through Friday")]
    [InlineData("* * * * *", "Every minute")]
    [InlineData("0 * * * *", "At minute 0, every hour")]
    [InlineData("0 0,12 1 */3 *", "At 00:00 and 12:00, on day 1 of the month, every 3 months")]
    [InlineData("0 15 10 ? * 6L", "At 10:15, on the last Friday of the month")]
    [InlineData("0 12 * * FRI#2", "At 12:00, on the second Friday of the month")]
    [InlineData("0 0 L * ?", "At 00:00, on the last day of the month")]
    [InlineData("0 0 15W * *", "At 00:00, on the weekday nearest day 15 of the month")]
    [InlineData("*/10 * * * * *", "Every 10 seconds")]
    [InlineData("30 0 8 * * *", "At 08:00:30")]
    [InlineData("0 0 13 * 5", "At 00:00, on day 13 of the month or on Friday")]
    [InlineData("0 9 * JAN,JUL MON,WED,FRI", "At 09:00, on Monday, Wednesday and Friday, in January and July")]
    [InlineData("@weekly", "At 00:00, on Sunday")]
    public void Cron_describe(string cron, string expected) => Assert.Equal(expected, CronExpression.Parse(cron).Describe());

    [Fact]
    public async Task Cron_tool_output_and_errors()
    {
        var r = WebTools.Cron("0 9 * * MON-FRI", Args(("count", "3")), Now, TimeZoneInfo.Utc);
        Assert.Equal("At 09:00, Monday through Friday", F(r, "Description"));
        Assert.Equal("2026-01-02 09:00:00 +00:00", F(r, "Next run"));
        Assert.Contains("Mon 2026-01-05 09:00:00 +00:00", r.Output, StringComparison.Ordinal);
        Assert.Equal(3, r.Output.Split('\n').Count(l => l.StartsWith("Fri", StringComparison.Ordinal) || l.StartsWith("Mon", StringComparison.Ordinal) || l.StartsWith("Tue", StringComparison.Ordinal)));
        Assert.NotNull((await Tool("gen-cron").Run("61 * * * *", ToolArgs.Empty, TestContext.Current.CancellationToken)).Error);
        Assert.NotNull((await Tool("gen-cron").Run("* * *", ToolArgs.Empty, TestContext.Current.CancellationToken)).Error);
        Assert.NotNull((await Tool("gen-cron").Run("@sometimes", ToolArgs.Empty, TestContext.Current.CancellationToken)).Error);
        Assert.Equal([Utc(2026, 1, 5, 9)], CronExpression.Parse("0 9 * * 2", CronDayNumbering.Quartz).NextRuns(Now, TimeZoneInfo.Utc, 1)); // Quartz 2 = Monday
    }

    // ---- Generators ----

    [Fact]
    public void Lorem_counts()
    {
        var words = WebTools.Lorem(Args(("unit", "Words"), ("count", "12"), ("classic", "true"))).Output;
        Assert.StartsWith("Lorem ipsum dolor sit amet ", words);
        Assert.Equal(12, words.Split(' ').Length);
        Assert.Equal(3, WebTools.Lorem(Args(("unit", "Words"), ("count", "3"), ("classic", "true"))).Output.Split(' ').Length);
        var paragraphs = WebTools.Lorem(Args(("unit", "Paragraphs"), ("count", "3"), ("classic", "true"))).Output;
        Assert.StartsWith("Lorem ipsum dolor sit amet, consectetur adipiscing elit.", paragraphs);
        Assert.Equal(3, paragraphs.Split("\n\n").Length);
        var sentences = WebTools.Lorem(Args(("unit", "Sentences"), ("count", "4"))).Output;
        Assert.Equal(4, sentences.Count(c => c == '.'));
        Assert.NotNull(WebTools.Lorem(Args(("unit", "Words"), ("count", "0"))).Error);
    }

    [Fact]
    public void Fake_generates_many_values()
    {
        var choices = Tool("gen-fake").Options.Single(o => o.Key == "generator").Choices!;
        Assert.Contains("$randomEmail", choices);
        Assert.DoesNotContain("$prompt", choices);

        var dice = WebTools.Fake(Args(("generator", "$randomInt"), ("args", "1 6"), ("count", "50"))).Output.Split('\n');
        Assert.Equal(50, dice.Length);
        Assert.All(dice, d => Assert.InRange(int.Parse(d, System.Globalization.CultureInfo.InvariantCulture), 1, 6));

        var json = JsonNode.Parse(WebTools.Fake(Args(("generator", "$guid"), ("count", "5"), ("format", "JSON array"))).Output)!.AsArray();
        Assert.Equal(5, json.Count);
        Assert.All(json, g => Assert.True(Guid.TryParse(g!.GetValue<string>(), out _)));
        Assert.NotNull(WebTools.Fake(Args(("generator", "$uuid"), ("args", "v9"))).Error);
        Assert.NotNull(WebTools.Fake(Args(("generator", "$guid"), ("count", "1001"))).Error);
    }

    // ---- Reference ----

    [Fact]
    public void Reference_lookups()
    {
        Assert.Equal("Not Found", F(WebTools.Status("404"), "Name"));
        Assert.Contains("503  Service Unavailable", WebTools.Status("5xx").Output, StringComparison.Ordinal);
        Assert.DoesNotContain("404", WebTools.Status("5xx").Output, StringComparison.Ordinal);
        Assert.Equal("no (nginx)", F(WebTools.Status("499"), "Official"));
        Assert.Contains("429", WebTools.Status("rate limit").Output, StringComparison.Ordinal);
        Assert.Contains(HttpReference.Statuses, s => s.Code == 527 && !s.Official);

        Assert.True(HttpReference.Headers.Count >= 120);
        Assert.Equal("RFC 6797", F(WebTools.HeaderReference("strict-transport-security"), "Spec"));
        Assert.Contains("X-Frame-Options", WebTools.HeaderReference("clickjacking").Output, StringComparison.Ordinal);

        Assert.True(HttpReference.Mimes.Count >= 300);
        Assert.Equal(HttpReference.Mimes.Count, HttpReference.Mimes.Select(m => m.Ext).Distinct().Count());
        Assert.Equal("image/png", F(WebTools.Mime("png"), "MIME type"));
        Assert.Equal("application/pdf", F(WebTools.Mime("report.PDF"), "MIME type"));
        Assert.Contains(".json", F(WebTools.Mime("application/json"), "Extensions"), StringComparison.Ordinal);
    }

    [Fact]
    public void Cors_explainer()
    {
        Assert.Contains("Simple request", WebTools.Cors("", ToolArgs.Empty).Output, StringComparison.Ordinal); // cheat sheet
        var pre = WebTools.Cors("https://api.example/x", Args(("origin", "https://app.example"), ("method", "PUT"), ("headers", "Authorization"), ("credentials", "true")));
        Assert.Equal("yes", F(pre, "Preflight"));
        Assert.Contains("Access-Control-Allow-Methods: PUT", pre.Output, StringComparison.Ordinal);
        Assert.Contains("Access-Control-Allow-Headers: authorization", pre.Output, StringComparison.Ordinal);
        Assert.Contains("Access-Control-Allow-Credentials: true", pre.Output, StringComparison.Ordinal);
        Assert.Contains("Access-Control-Allow-Origin: https://app.example\n", pre.Output, StringComparison.Ordinal);

        var simple = WebTools.Cors("https://api.example/x", Args(("origin", "https://app.example"), ("method", "POST"), ("contentType", "text/plain")));
        Assert.Equal("no", F(simple, "Preflight"));
        Assert.Equal("yes", F(WebTools.Cors("", Args(("origin", "https://app.example"), ("contentType", "application/json"))), "Preflight"));
        Assert.StartsWith("Same origin", WebTools.Cors("https://app.example:443/x", Args(("origin", "https://app.example"))).Output);
    }

    // ---- Network ----

    static void Target(string host, int[] ports, (string Host, List<int> Ports) actual)
    {
        Assert.Equal(host, actual.Host);
        Assert.Equal(ports, actual.Ports);
    }

    [Fact]
    public void Port_targets()
    {
        Target("example.com", [80, 443, 8000, 8001, 8002], NetworkProbe.ParseTarget("example.com:80,443,8000-8002", ""));
        Target("::1", [22], NetworkProbe.ParseTarget("[::1]:22", ""));
        Target("x.test", [443], NetworkProbe.ParseTarget("https://x.test/a", ""));
        Target("x.test", [80, 443], NetworkProbe.ParseTarget("x.test", "80,443"));
        Target("x.test", [25], NetworkProbe.ParseTarget("x.test 25", ""));
        Assert.Throws<FormatException>(() => NetworkProbe.ParsePorts("1-200"));
        Assert.Throws<FormatException>(() => NetworkProbe.ParsePorts("70000"));
        Assert.Equal("4.3.2.1.in-addr.arpa", NetworkProbe.ReverseName(IPAddress.Parse("1.2.3.4")));
        Assert.StartsWith("1.0.0.0.", NetworkProbe.ReverseName(IPAddress.Parse("2001:db8::1")));
        Assert.EndsWith(".8.b.d.0.1.0.0.2.ip6.arpa", NetworkProbe.ReverseName(IPAddress.Parse("2001:db8::1")));
    }

    [Fact]
    public async Task Port_check_against_local_listener()
    {
        using var open = new TcpListener(IPAddress.Loopback, 0);
        open.Start();
        var openPort = ((IPEndPoint)open.LocalEndpoint).Port;
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var closedPort = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();

        var r = await Tool("net-port").Run($"127.0.0.1:{openPort},{closedPort}", ToolArgs.Empty, TestContext.Current.CancellationToken);
        Assert.Null(r.Error);
        Assert.StartsWith("open", F(r, openPort.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.StartsWith("closed", F(r, closedPort.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal("1 of 2", F(r, "Open"));
    }

    [Fact]
    public void Doh_json_is_formatted()
    {
        var r = NetworkProbe.ParseDohJson("example.com", "MX",
            """{"Status":0,"Answer":[{"name":"example.com","type":15,"TTL":300,"data":"10 mail.example.com."}]}""", TimeSpan.FromMilliseconds(12));
        Assert.Equal("example.com  300  MX  10 mail.example.com.", r.Output);
        Assert.Equal("NOERROR", F(r, "Status"));
        Assert.Equal("NXDOMAIN (no such name)", F(NetworkProbe.ParseDohJson("nope.test", "A", """{"Status":3}""", TimeSpan.Zero), "Status"));
    }

    [Fact(Explicit = true)]
    public async Task Dns_resolves_with_the_system_resolver()
    {
        var r = await Tool("net-dns").Run("example.com", ToolArgs.Empty, TestContext.Current.CancellationToken);
        Assert.Null(r.Error);
        Assert.Contains(r.Fields!, f => f.Key is "A" or "AAAA");
    }

    [Fact(Explicit = true)]
    public async Task Dns_over_https_returns_mx()
    {
        var r = await Tool("net-dns").Run("gmail.com", Args(("doh", "true"), ("type", "MX")), TestContext.Current.CancellationToken);
        Assert.Null(r.Error);
        Assert.Contains(r.Fields!, f => f.Key == "MX");
    }

    [Fact(Explicit = true)]
    public async Task Ping_loopback()
    {
        var r = await Tool("net-ping").Run("127.0.0.1", Args(("count", "2")), TestContext.Current.CancellationToken);
        Assert.Null(r.Error);
        Assert.Equal("2", F(r, "Received"));
    }
}
