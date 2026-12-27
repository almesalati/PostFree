using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PostFree.Core.Mcp;

namespace PostFree.Core.Tests;

public sealed class McpServerTests : IDisposable
{
    const string Token = "secret-token";
    readonly McpServer _server;
    readonly HttpClient _http = new();

    public McpServerTests()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        _server = new McpServer(port, Token,
        [
            new("echo", "Echoes text", new JsonObject { ["type"] = "object" },
                (a, _) => Task.FromResult("echo: " + a.GetProperty("text").GetString())) { ReadOnly = true },
            new("fail", "Always fails", new JsonObject { ["type"] = "object" }, (_, _) => throw new McpToolException("nothing open")),
            new("ask", "Asks the user", new JsonObject { ["type"] = "object" }, async (_, call) =>
            {
                if (call.Ask is null) return "can't ask";
                var answer = await call.Ask("Send?", ["Yes", "No"], call.Token);
                return $"{answer.Kind} {answer.Choice}".Trim();
            }),
        ], instructions: "Echo first.");
    }

    public void Dispose()
    {
        _server.Dispose();
        _http.Dispose();
    }

    async Task<HttpResponseMessage> PostAsync(string json, string? token = Token, string? origin = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _server.Url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (origin is not null) request.Headers.Add("Origin", origin);
        return await _http.SendAsync(request, TestContext.Current.CancellationToken);
    }

    async Task<JsonNode> CallAsync(string method, string @params = "{}")
    {
        using var response = await PostAsync($$"""{"jsonrpc":"2.0","id":7,"method":"{{method}}","params":{{@params}}}""");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var reply = JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        Assert.Equal(7, (int)reply["id"]!);
        return reply;
    }

    [Fact]
    public async Task Initialize_echoes_a_supported_protocol_version_and_offers_tools()
    {
        var result = (await CallAsync("initialize", """{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"1"}}"""))["result"]!;
        Assert.Equal("2025-06-18", (string?)result["protocolVersion"]);
        Assert.NotNull(result["capabilities"]!["tools"]);
        Assert.Equal("PostFree", (string?)result["serverInfo"]!["name"]);
        Assert.Equal("Echo first.", (string?)result["instructions"]);

        var unknown = (await CallAsync("initialize", """{"protocolVersion":"1999-01-01"}"""))["result"]!;
        Assert.Equal("2025-11-25", (string?)unknown["protocolVersion"]);
    }

    [Fact]
    public async Task Lists_and_calls_tools_with_errors_as_results()
    {
        var tools = (await CallAsync("tools/list"))["result"]!["tools"]!.AsArray();
        Assert.Equal(["echo", "fail", "ask"], tools.Select(t => (string?)t!["name"]));
        Assert.Equal([true, false, false], tools.Select(t => (bool)t!["annotations"]!["readOnlyHint"]!));

        var echo = (await CallAsync("tools/call", """{"name":"echo","arguments":{"text":"hi"}}"""))["result"]!;
        Assert.Equal("echo: hi", (string?)echo["content"]![0]!["text"]);
        Assert.False((bool)echo["isError"]!);

        var fail = (await CallAsync("tools/call", """{"name":"fail","arguments":{}}"""))["result"]!;
        Assert.Equal("nothing open", (string?)fail["content"]![0]!["text"]);
        Assert.True((bool)fail["isError"]!);

        Assert.Equal(-32602, (int)(await CallAsync("tools/call", """{"name":"nope"}"""))["error"]!["code"]!);
        Assert.Equal(-32601, (int)(await CallAsync("resources/list"))["error"]!["code"]!);
    }

    [Fact]
    public async Task Notifications_are_accepted_without_a_body()
    {
        using var response = await PostAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task Refuses_a_missing_or_wrong_token_a_foreign_origin_and_GET()
    {
        const string ping = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";
        using (var none = await PostAsync(ping, token: null)) Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        using (var wrong = await PostAsync(ping, token: "guess")) Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        using (var site = await PostAsync(ping, origin: "https://evil.example")) Assert.Equal(HttpStatusCode.Forbidden, site.StatusCode);
        using (var local = await PostAsync(ping, origin: "http://localhost:3000")) Assert.Equal(HttpStatusCode.OK, local.StatusCode);

        using var get = new HttpRequestMessage(HttpMethod.Get, _server.Url);
        get.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var response = await _http.SendAsync(get, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    async Task<HttpResponseMessage> SessionAsync(string session, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _server.Url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        request.Headers.Add("Accept", "application/json, text/event-stream");
        if (session.Length > 0) request.Headers.Add("Mcp-Session-Id", session);
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
    }

    async Task<string> OpenSessionAsync(string capabilities)
    {
        using var response = await SessionAsync("", $$"""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{{capabilities}} } }""");
        return response.Headers.GetValues("Mcp-Session-Id").Single();
    }

    static async Task<JsonNode> NextAsync(StreamReader events)
    {
        while (await events.ReadLineAsync(TestContext.Current.CancellationToken) is { } line)
            if (line.StartsWith("data: ", StringComparison.Ordinal)) return JsonNode.Parse(line[6..])!;
        throw new EndOfStreamException();
    }

    [Theory]
    [InlineData("""{"result":{"action":"accept","content":{"answer":"Yes"}}""", "Chosen Yes")]
    [InlineData("""{"result":{"action":"accept","content":{"answer":"Maybe"}}""", "Declined")]
    [InlineData("""{"result":{"action":"decline"}""", "Declined")]
    [InlineData("""{"result":{"action":"cancel"}""", "Declined")]
    [InlineData("""{"error":{"code":-32601,"message":"no"}""", "Unsupported")]
    [InlineData(null, "NoAnswer")] // the client cancels the call instead
    public async Task A_tool_asks_the_user_in_the_client(string? answer, string expected)
    {
        var session = await OpenSessionAsync("""{"elicitation":{}}""");
        using var response = await SessionAsync(session, """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"ask"}}""");
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        using var events = new StreamReader(await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));
        var question = await NextAsync(events);
        Assert.Equal(("elicitation/create", "Send?"), ((string?)question["method"], (string?)question["params"]!["message"]));
        Assert.Equal(["Yes", "No"], question["params"]!["requestedSchema"]!["properties"]!["answer"]!["enum"]!.AsArray().Select(c => (string?)c));

        var reply = answer is null ? """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":5}}"""
            : $$"""{"jsonrpc":"2.0","id":"{{(string?)question["id"]}}",{{answer[1..]}}}""";
        using (var stranger = await SessionAsync("other-ask", reply)) Assert.Equal(HttpStatusCode.Accepted, stranger.StatusCode); // ignored
        using (var accepted = await SessionAsync(session, reply)) Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var result = await NextAsync(events);
        if (answer is null)
        {
            Assert.Equal(("notifications/cancelled", (string?)question["id"]), ((string?)result["method"], (string?)result["params"]!["requestId"])); // the client closes its question
            result = await NextAsync(events);
        }
        Assert.Equal((5, expected), ((int)result["id"]!, (string?)result["result"]!["content"]![0]!["text"]));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"elicitation":{"url":{}}}""")]
    public async Task A_client_that_cannot_ask_gets_a_plain_answer(string capabilities)
    {
        using var response = await SessionAsync(await OpenSessionAsync(capabilities), """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"ask"}}""");
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("can't ask", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Malformed_json_is_a_parse_error()
    {
        using var response = await PostAsync("{not json");
        var reply = JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        Assert.Equal(-32700, (int)reply["error"]!["code"]!);
        Assert.Equal(JsonValueKind.Null, reply["id"]?.GetValueKind() ?? JsonValueKind.Null);
    }
}
