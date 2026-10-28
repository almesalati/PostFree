using System.Net;
using System.Net.Sockets;
using PostFree.Core.Mocks;
using PostFree.Core.Model;

namespace PostFree.Core.Tests;

public sealed class MockTests
{
    static RequestItem Req(string method, string url, params (string Name, int Status, string Body)[] examples) => new()
    {
        Name = url,
        Method = method,
        Url = url,
        Examples = [.. examples.Select(e => new ResponseExample
        {
            Name = e.Name, Status = e.Status, Body = e.Body,
            Headers = [new KeyValue { Key = "Content-Type", Value = "application/json" }],
        })],
    };

    static MockMatcher Matcher()
    {
        var col = new Folder { Name = "C" };
        col.Requests.Add(Req("GET", "{{baseUrl}}/users/:id", ("any user", 200, "any")));
        col.Requests.Add(Req("GET", "https://api.test/v1/users/me?x=1", ("me", 200, "me")));
        col.Requests.Add(Req("POST", "{{baseUrl}}/users/{{id}}", ("post", 201, "post")));
        col.Requests.Add(Req("PUT", "{{baseUrl}}/echo/:id", ("echo", 200, "{{request.path.id}} {{request.query.x}} {{request.body.n}}")));
        var folder = new Folder { Name = "F", Parent = col };
        folder.Requests.Add(Req("GET", "{{host}}:{{port}}/orders", ("error", 500, "boom"), ("ok", 200, "orders"), ("not found", 404, "none")));
        folder.Requests.Add(Req("GET", "{{baseUrl}}/no-examples"));
        col.Folders.Add(folder);
        return new MockMatcher(col);
    }

    static Func<string, string?> Headers(params (string Key, string Value)[] h) =>
        name => h.FirstOrDefault(x => x.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    [Fact]
    public void Resolved_header_values_have_no_line_breaks()
    {
        var col = new Folder { Name = "C" };
        var req = Req("GET", "/x", ("ok", 200, "x"));
        req.Examples[0].Headers.Add(new KeyValue { Key = "X-Lines", Value = "{{$randomLoremLines 3}}" });
        col.Requests.Add(req);
        var value = new MockMatcher(col).Match("GET", "/x", Headers()).Headers.Single(h => h.Key == "X-Lines").Value;
        Assert.DoesNotContain('\n', value);
        Assert.DoesNotContain('\r', value);
    }

    [Theory]
    [InlineData("GET", "/users/42", "any")]           // :param
    [InlineData("GET", "/users/me", "any")]           // 2 segments: v1/users/me has 3
    [InlineData("GET", "/v1/users/me?q=1", "me")]     // host stripped, query ignored
    [InlineData("POST", "/users/7", "post")]          // {{var}} segment, exact method beats GET
    [InlineData("PUT", "/users/7", "any")]            // no exact method: still matches
    [InlineData("GET", "/orders", "orders")]          // first 2xx preferred over earlier 500
    public void Match_picks_most_specific_example(string method, string path, string body) =>
        Assert.Equal(body, Matcher().Match(method, path, Headers()).Body);

    [Fact]
    public void Match_prefers_literal_segments_over_params()
    {
        var col = new Folder();
        col.Requests.Add(Req("GET", "/a/:x/c", ("param", 200, "param")));
        col.Requests.Add(Req("GET", "/a/b/c", ("literal", 200, "literal")));
        Assert.Equal("literal", new MockMatcher(col).Match("GET", "/a/b/c", Headers()).Body);
        Assert.Equal("param", new MockMatcher(col).Match("GET", "/a/z/c", Headers()).Body);
    }

    [Fact]
    public void Name_and_code_headers_select_examples_and_misses_are_404_json()
    {
        var m = Matcher();
        Assert.Equal((404, "none"), Pick(m.Match("GET", "/orders", Headers((MockMatcher.NameHeader, "Not Found")))));
        Assert.Equal((500, "boom"), Pick(m.Match("GET", "/orders", Headers((MockMatcher.CodeHeader, "500")))));

        var miss = m.Match("GET", "/no-examples", Headers());
        Assert.Equal(404, miss.Status);
        Assert.Contains("\"error\"", miss.Body);
        Assert.Equal(404, m.Match("GET", "/orders", Headers((MockMatcher.CodeHeader, "418"))).Status);

        static (int, string) Pick(MockResponse r) => (r.Status, r.Body);
    }

    [Fact]
    public void Request_placeholders_echo_the_request_json_escaped_and_never_resolve_variables()
    {
        var col = new Folder { Name = "C", Variables = [new KeyValue { Key = "secret", Value = "s3cr3t" }] };
        col.Requests.Add(Req("POST", "{{baseUrl}}/users/:id/orders/{{orderId}}", ("echo", 201, """
            {"id": "{{request.path.id}}", "order": "{{request.path.orderId}}", "q": "{{request.query.q}}", "who": "{{request.header.X-User}}",
             "name": "{{request.body.user.name}}", "tags": {{request.body.user.tags}}, "first": "{{request.body.user.tags[0]}}",
             "count": {{request.body.count}}, "missing": "{{request.body.nope}}", "method": "{{ request.method }}", "path": "{{request.path}}"}
            """)));
        var body = """{"user": {"name": "Ann \"A\" {{secret}}", "tags": ["x", "y"]}, "count": 3}""";

        var mock = new MockMatcher(col).Match("POST", "/users/42/orders/7?q=a%20b&z=1", Headers(("X-User", "{{secret}}")), body);

        var echoed = System.Text.Json.JsonDocument.Parse(mock.Body).RootElement; // still valid JSON: quotes in the name are escaped
        Assert.Equal("42", echoed.GetProperty("id").GetString());
        Assert.Equal("7", echoed.GetProperty("order").GetString());
        Assert.Equal("a b", echoed.GetProperty("q").GetString());
        Assert.Equal("{{secret}}", echoed.GetProperty("who").GetString()); // request values are never resolved
        Assert.Equal("Ann \"A\" {{secret}}", echoed.GetProperty("name").GetString());
        Assert.Equal("""["x", "y"]""", echoed.GetProperty("tags").GetRawText());
        Assert.Equal("x", echoed.GetProperty("first").GetString());
        Assert.Equal(3, echoed.GetProperty("count").GetInt32());
        Assert.Equal("", echoed.GetProperty("missing").GetString());
        Assert.Equal(("POST", "/users/42/orders/7"), (echoed.GetProperty("method").GetString(), echoed.GetProperty("path").GetString()));
        Assert.DoesNotContain("s3cr3t", mock.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Local_server_serves_matches_over_http()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        using var server = new LocalMockServer(Matcher(), port);
        server.Start();
        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
        var ct = TestContext.Current.CancellationToken;

        var ok = await http.GetAsync("users/5", ct);
        var coded = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "orders") { Headers = { { MockMatcher.CodeHeader, "404" } } }, ct);
        var miss = await http.DeleteAsync("nothing/here", ct);
        var echo = await http.PutAsync("echo/9?x=1", new StringContent("""{"n": 5}"""), ct);

        Assert.Equal((HttpStatusCode.OK, "any", "application/json"),
            (ok.StatusCode, await ok.Content.ReadAsStringAsync(ct), ok.Content.Headers.ContentType?.MediaType));
        Assert.Equal((HttpStatusCode.NotFound, "none"), (coded.StatusCode, await coded.Content.ReadAsStringAsync(ct)));
        Assert.Equal(HttpStatusCode.NotFound, miss.StatusCode);
        Assert.Equal("9 1 5", await echo.Content.ReadAsStringAsync(ct)); // path, query and body reach the matcher

        server.Stop();
        Assert.False(server.IsRunning);
    }
}
