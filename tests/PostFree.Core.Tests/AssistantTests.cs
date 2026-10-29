using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PostFree.Core.Assistant;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Tests;

public sealed class AssistantTests
{
    sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Request;
        public string? Body;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return respond(request);
        }
    }

    static (AssistantClient, FakeHandler) Client(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new FakeHandler(respond);
        return (new AssistantClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }), handler);
    }

    static HttpResponseMessage Reply(HttpStatusCode status, string body, string type) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, type) };

    static readonly AssistantMessage[] Hi = [new(AssistantRole.User, "Hi")];
    static readonly AssistantSettings OpenAI = new() { Model = "test-model" };
    static readonly AssistantSettings Anthropic = new() { Provider = AssistantProvider.Anthropic };
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OpenAI_compatible_stream_joins_deltas_and_stops_at_done()
    {
        const string sse =
            "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"Hel\"}}]}\n\n" +
            ": keep-alive\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"lo\"}}]}\r\n\r\n" +
            "data: [DONE]\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"ignored\"}}]}\n\n";
        var (client, handler) = Client(_ => Reply(HttpStatusCode.OK, sse, "text/event-stream"));

        Assert.Equal("Hello", await client.CompleteAsync(OpenAI, "sk-test", Hi, "Be brief.", Ct));

        Assert.Equal("https://api.openai.com/v1/chat/completions", handler.Request!.RequestUri!.ToString());
        Assert.Equal("Bearer sk-test", handler.Request.Headers.Authorization!.ToString());
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal("test-model", body.RootElement.GetProperty("model").GetString());
        var messages = body.RootElement.GetProperty("messages");
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
    }

    [Fact]
    public async Task Empty_key_sends_no_auth_header()
    {
        var (client, handler) = Client(_ => Reply(HttpStatusCode.OK, "data: [DONE]\n\n", "text/event-stream"));
        var ollama = AssistantSettings.From(AssistantSettings.Presets.Single(p => p.BaseUrl == AssistantSettings.OllamaBaseUrl));

        Assert.Equal("", await client.CompleteAsync(ollama, "", Hi, null, Ct));

        Assert.Equal("http://localhost:11434/v1/chat/completions", handler.Request!.RequestUri!.ToString());
        Assert.Null(handler.Request.Headers.Authorization);
    }

    [Fact]
    public async Task Anthropic_stream_joins_text_deltas()
    {
        const string sse =
            "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{}}\n\n" +
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0}\n\n" +
            "event: ping\ndata: {\"type\":\"ping\"}\n\n" +
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Hi \"}}\n\n" +
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"there\"}}\n\n" +
            "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";
        var (client, handler) = Client(_ => Reply(HttpStatusCode.OK, sse, "text/event-stream"));

        List<string> deltas = [];
        await foreach (var d in client.StreamAsync(Anthropic, "ak-test", Hi, "Be brief.", Ct)) deltas.Add(d);

        Assert.Equal(["Hi ", "there"], deltas);
        Assert.Equal("https://api.anthropic.com/v1/messages", handler.Request!.RequestUri!.ToString());
        Assert.Equal("ak-test", handler.Request.Headers.GetValues("x-api-key").Single());
        Assert.Equal(AssistantClient.AnthropicVersion, handler.Request.Headers.GetValues("anthropic-version").Single());
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("Be brief.", body.RootElement.GetProperty("system").GetString());
        Assert.Equal(AssistantSettings.AnthropicModel, body.RootElement.GetProperty("model").GetString());
        Assert.Equal(4096, body.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task Anthropic_error_event_throws()
    {
        const string sse =
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Hi\"}}\n\n" +
            "event: error\ndata: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}\n\n";
        var (client, _) = Client(_ => Reply(HttpStatusCode.OK, sse, "text/event-stream"));

        var e = await Assert.ThrowsAsync<AssistantException>(() => client.CompleteAsync(Anthropic, "k", Hi, null, Ct));
        Assert.Contains("Overloaded", e.Message);
    }

    [Theory]
    [InlineData(401, "Incorrect API key provided", "Check the API key")]
    [InlineData(404, "The model `nope` does not exist", "Check the model and the base URL")]
    [InlineData(429, "Rate limit reached", "Rate limited")]
    public async Task Http_errors_map_to_readable_messages(int status, string providerMessage, string hint)
    {
        var (client, _) = Client(_ => Reply((HttpStatusCode)status, $$$"""{"error":{"message":"{{{providerMessage}}}","type":"x"}}""", "application/json"));

        var e = await Assert.ThrowsAsync<AssistantException>(() => client.CompleteAsync(OpenAI, "k", Hi, null, Ct));

        Assert.Equal((HttpStatusCode)status, e.Status);
        Assert.StartsWith(status.ToString(System.Globalization.CultureInfo.InvariantCulture), e.Message);
        Assert.Contains(providerMessage, e.Message);
        Assert.Contains(hint, e.Message);
    }

    [Fact]
    public async Task Refused_local_connection_asks_whether_ollama_runs()
    {
        var (client, _) = Client(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused (localhost:11434)"));
        var settings = new AssistantSettings { BaseUrl = AssistantSettings.OllamaBaseUrl, Model = "llama3.2" };

        var e = await Assert.ThrowsAsync<AssistantException>(() => client.CompleteAsync(settings, "", Hi, null, Ct));
        Assert.Contains("Is Ollama", e.Message);
    }

    [Fact]
    public async Task OpenAI_compatible_needs_a_model()
    {
        var (client, handler) = Client(_ => Reply(HttpStatusCode.OK, "", "text/event-stream"));

        var e = await Assert.ThrowsAsync<AssistantException>(() => client.CompleteAsync(new AssistantSettings(), "k", Hi, null, Ct));
        Assert.Contains("model", e.Message);
        Assert.Null(handler.Request); // nothing sent
    }

    [Fact]
    public async Task Models_are_listed_from_data_ids()
    {
        var (client, handler) = Client(_ => Reply(HttpStatusCode.OK, """{"data":[{"id":"zeta"},{"id":"alpha"},{"object":"model"}]}""", "application/json"));

        Assert.Equal(["alpha", "zeta"], await client.ListModelsAsync(Anthropic, "k", Ct));
        Assert.Equal("https://api.anthropic.com/v1/models?limit=1000", handler.Request!.RequestUri!.ToString());
    }

    static (RequestItem, ResponseData) SecretRequest()
    {
        var request = new RequestItem
        {
            Name = "Login",
            Method = "POST",
            Url = "https://user:SECRET-USERINFO@api.example.com/login?api_key=SECRET-QUERY&page=2&token={{token}}",
            Headers =
            [
                new() { Key = "Authorization", Value = "Bearer SECRET-HEADER-AUTH" },
                new() { Key = "X-Api-Key", Value = "SECRET-HEADER-KEY" },
                new() { Key = "Cookie", Value = "sid=SECRET-COOKIE" },
                new() { Key = "Proxy-Authorization", Value = "Basic {{proxy}}" },
                new() { Key = "Accept", Value = "application/json" },
            ],
            Auth = new AuthConfig
            {
                Type = AuthType.OAuth2,
                Values = { [AuthKeys.ClientId] = "my-client", [AuthKeys.ClientSecret] = "SECRET-CLIENT", [AuthKeys.AccessToken] = "SECRET-ACCESS" },
            },
            Body = new RequestBody { Mode = BodyMode.Json, Raw = """{"user":"ann","password":"SECRET-BODY","id":{{id}}}""" },
        };
        var response = new ResponseData(200, "OK",
            [new("Set-Cookie", "sid=SECRET-SET-COOKIE; HttpOnly"), new("Content-Type", "application/json")],
            Encoding.UTF8.GetBytes("""{"access_token":"SECRET-RESPONSE","expires_in":3600,"note":"Bearer SECRET-BEARER-TEXT"}"""),
            TimeSpan.FromMilliseconds(42), "application/json");
        return (request, response);
    }

    [Fact]
    public void Every_prompt_redacts_secrets_and_keeps_names()
    {
        var (request, response) = SecretRequest();
        AssistantPrompt[] prompts =
        [
            AssistantPrompts.GenerateTests(request, response),
            AssistantPrompts.WritePreRequestScript(request, "sign it with secret=SECRET-INSTRUCTION"),
            AssistantPrompts.ExplainError(request, response, "401 for ...?access_token=SECRET-ERROR", ["token: SECRET-CONSOLE", "plain line"]),
            AssistantPrompts.ExplainError(request, null, "connection refused", null),
            AssistantPrompts.ExplainResponse(request, response),
            AssistantPrompts.GenerateRequest("POST /login with header X-Api-Key: SECRET-DESCRIPTION"),
            AssistantPrompts.Chat([new(AssistantRole.User, "my password=SECRET-CHAT, why 401?")], request, response),
        ];
        foreach (var prompt in prompts)
        {
            var text = prompt.System + string.Concat(prompt.Messages.Select(m => m.Content));
            Assert.DoesNotContain("SECRET", text);
        }

        var explained = string.Concat(prompts[2].Messages.Select(m => m.Content));
        foreach (var kept in (string[])["Authorization: <redacted>", "X-Api-Key: <redacted>", "Cookie: <redacted>", "Set-Cookie: <redacted>",
                     "api_key=<redacted>&page=2&token={{token}}", "Proxy-Authorization: Basic {{proxy}}", "Accept: application/json",
                     "clientId: my-client", "clientSecret: <redacted>", "\"password\":\"<redacted>\"", "\"id\":{{id}}", "plain line"])
            Assert.Contains(kept, explained);
    }

    [Fact]
    public void Long_bodies_are_truncated_with_a_note()
    {
        var request = new RequestItem { Url = "https://example.com", Body = new RequestBody { Mode = BodyMode.Raw, Raw = new string('a', 100_000) } };
        var response = new ResponseData(200, "OK", [], Encoding.UTF8.GetBytes(new string('b', 200_000)), TimeSpan.Zero, "text/plain");

        var text = AssistantPrompts.ExplainResponse(request, response).Messages[0].Content;

        Assert.Contains("[truncated: the first 16 KB of 97 KB are shown]", text);
        Assert.Contains("[truncated: the first 16 KB of 195 KB are shown]", text);
        Assert.True(text.Length < 2 * AssistantPrompts.MaxBodyChars + 2000, text.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("Here:\n```javascript\npm.test(\"ok\", () => {});\n```\nDone.", "pm.test(\"ok\", () => {});")]
    [InlineData("```bash\ncurl https://a\n```\n```js\nsecond\n```", "curl https://a")]
    [InlineData("  pm.test(\"x\", () => {});  ", "pm.test(\"x\", () => {});")]
    [InlineData("```js\ncut off at the end", "cut off at the end")]
    [InlineData("   ", null)]
    public void ExtractCode_takes_the_first_fenced_block(string reply, string? expected) =>
        Assert.Equal(expected, AssistantPrompts.ExtractCode(reply));
}
