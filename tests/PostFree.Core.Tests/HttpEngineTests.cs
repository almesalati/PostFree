using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Tests;

public sealed class HttpEngineTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-" + Guid.NewGuid().ToString("N"));
    readonly Capture _server = new();
    readonly HttpEngine _engine;
    readonly VariableContext _vars = new() { Environment = { ["host"] = "http://api.test", ["tok"] = "secret-token" } };

    public HttpEngineTests()
    {
        Directory.CreateDirectory(_root);
        _engine = new HttpEngine(new CookieContainer(), _server);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    sealed record Seen(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers, string? ContentType, string Body);

    /// <summary>Fake server: records each request; /token answers like an OAuth2 token endpoint.</summary>
    sealed class Capture : HttpMessageHandler
    {
        public List<Seen> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var headers = r.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            Requests.Add(new Seen(r.Method, r.RequestUri!, headers, r.Content?.Headers.ContentType?.ToString(),
                r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct)));
            var json = r.RequestUri!.AbsolutePath == "/token" ? """{"access_token":"tok-1","expires_in":3600}""" : "{}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    async Task<Seen> Send(RequestItem req)
    {
        var res = await _engine.SendAsync(req, _vars, TestContext.Current.CancellationToken);
        Assert.Equal(200, res.StatusCode);
        Assert.InRange(res.TimeToFirstByte!.Value, TimeSpan.Zero, res.Elapsed);
        return _server.Requests[^1];
    }

    static RequestItem Req(BodyMode mode = BodyMode.None, string method = "POST") =>
        new() { Method = method, Url = "{{host}}/things?x=1", Body = new RequestBody { Mode = mode } };

    // Server monitors: a request's file paths name files on the server's disk, so they're refused, not uploaded.
    [Fact]
    public async Task Engine_without_local_files_refuses_file_bodies()
    {
        var file = Path.Combine(_root, "a.txt");
        await File.WriteAllTextAsync(file, "server file", TestContext.Current.CancellationToken);
        var engine = new HttpEngine(new CookieContainer(), _server) { ReadsLocalFiles = false };
        var binary = new RequestItem { Method = "POST", Url = "{{host}}/up", Body = new() { Mode = BodyMode.Binary, FilePath = file } };
        var form = new RequestItem { Method = "POST", Url = "{{host}}/up", Body = new() { Mode = BodyMode.FormData, Form = [new() { Key = "f", Value = file, IsFile = true }] } };
        var text = new RequestItem { Method = "POST", Url = "{{host}}/up", Body = new() { Mode = BodyMode.FormData, Form = [new() { Key = "t", Value = "x" }] } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.SendAsync(binary, _vars, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.SendAsync(form, _vars, TestContext.Current.CancellationToken));
        await engine.SendAsync(text, _vars, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(_server.Requests, r => r.Body.Contains("server file", StringComparison.Ordinal));
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task Raw_and_json_bodies_resolve_variables_and_honor_content_type()
    {
        var raw = Req(BodyMode.Raw);
        raw.Body.Raw = "<t>{{tok}}</t>";
        raw.Body.ContentType = "application/xml";
        var seen = await Send(raw);
        Assert.Equal("<t>secret-token</t>", seen.Body);
        Assert.Equal("application/xml", seen.ContentType);
        Assert.Equal("http://api.test/things?x=1", seen.Uri.ToString());

        var json = Req(BodyMode.Json);
        json.Body.Raw = """{"a":1}""";
        json.Headers.Add(new KeyValue { Key = "Content-Type", Value = "application/vnd.x+json" });
        Assert.Equal("application/vnd.x+json", (await Send(json)).ContentType);

        Assert.Equal("", (await Send(Req(method: "GET"))).Body);
    }

    [Fact]
    public async Task Form_bodies_have_the_right_wire_format()
    {
        var file = Path.Combine(_root, "a.txt");
        await File.WriteAllTextAsync(file, "file-content", TestContext.Current.CancellationToken);

        var urlencoded = Req(BodyMode.FormUrlEncoded);
        urlencoded.Body.Form = [new() { Key = "a", Value = "x y" }, new() { Key = "b", Value = "{{tok}}" }, new() { Key = "off", Value = "1", Enabled = false }];
        var seen = await Send(urlencoded);
        Assert.Equal("a=x+y&b=secret-token", seen.Body);
        Assert.Equal("application/x-www-form-urlencoded", seen.ContentType);

        var multipart = Req(BodyMode.FormData);
        multipart.Body.Form = [new() { Key = "field", Value = "v" }, new() { Key = "upload", Value = file, IsFile = true }];
        seen = await Send(multipart);
        var boundary = Assert.Single(System.Net.Http.Headers.MediaTypeHeaderValue.Parse(seen.ContentType!).Parameters, p => p.Name == "boundary").Value!.Trim('"');
        Assert.StartsWith("multipart/form-data", seen.ContentType);
        Assert.Contains("--" + boundary, seen.Body);
        Assert.Contains("name=upload; filename=a.txt", seen.Body);
        Assert.Contains("file-content", seen.Body);
        Assert.Contains("name=field", seen.Body);

        var binary = Req(BodyMode.Binary);
        binary.Body.FilePath = file;
        seen = await Send(binary);
        Assert.Equal(("file-content", "application/octet-stream"), (seen.Body, seen.ContentType));
    }

    [Fact]
    public async Task GraphQL_posts_query_and_parsed_variables()
    {
        var req = Req(BodyMode.GraphQL, method: "GET");
        req.Body.Raw = "query($id: ID!) { user(id: $id) { name } }";
        req.Body.GraphQLVariables = """{"id": "{{tok}}"}""";
        var seen = await Send(req);
        Assert.Equal(HttpMethod.Post, seen.Method);
        using var doc = JsonDocument.Parse(seen.Body);
        Assert.Equal(req.Body.Raw, doc.RootElement.GetProperty("query").GetString());
        Assert.Equal("secret-token", doc.RootElement.GetProperty("variables").GetProperty("id").GetString());

        req.Body.GraphQLVariables = null;
        using var noVars = JsonDocument.Parse((await Send(req)).Body);
        Assert.Equal(JsonValueKind.Null, noVars.RootElement.GetProperty("variables").ValueKind);
    }

    [Fact]
    public async Task Auth_headers_api_key_inheritance_and_user_agent()
    {
        var req = Req(method: "GET");
        req.Auth = new AuthConfig { Type = AuthType.Basic, Values = { [AuthKeys.Username] = "u", [AuthKeys.Password] = "p" } };
        var seen = await Send(req);
        Assert.Equal("Basic dTpw", seen.Headers["Authorization"]);
        Assert.Equal(HttpEngine.DefaultUserAgent, seen.Headers["User-Agent"]);

        req.Auth = new AuthConfig { Type = AuthType.ApiKey, Values = { [AuthKeys.Key] = "X-Key", [AuthKeys.Value] = "{{tok}}" } };
        req.Headers.Add(new KeyValue { Key = "User-Agent", Value = "mine" });
        seen = await Send(req);
        Assert.Equal(("secret-token", "mine"), (seen.Headers["X-Key"], seen.Headers["User-Agent"]));

        req.Auth.Values[AuthKeys.In] = "query";
        Assert.Equal("?x=1&X-Key=secret-token", (await Send(req)).Uri.Query);

        var folder = new Folder { Auth = new AuthConfig { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = "{{tok}}" } } };
        var child = Req(method: "GET");
        child.Parent = folder;
        Assert.Equal("Bearer secret-token", (await Send(child)).Headers["Authorization"]);
    }

    [Fact]
    public async Task OAuth2_client_credentials_fetches_and_caches_token()
    {
        var req = Req(method: "GET");
        req.Auth = new AuthConfig
        {
            Type = AuthType.OAuth2,
            Values = { [AuthKeys.GrantType] = "client_credentials", [AuthKeys.TokenUrl] = "{{host}}/token", [AuthKeys.ClientId] = "cid", [AuthKeys.ClientSecret] = "cs", [AuthKeys.Scope] = "read" },
        };
        Assert.Equal("Bearer tok-1", (await Send(req)).Headers["Authorization"]);
        Assert.Equal("Bearer tok-1", (await Send(req)).Headers["Authorization"]);

        var tokenCall = Assert.Single(_server.Requests, r => r.Uri.AbsolutePath == "/token");
        Assert.Equal("grant_type=client_credentials&client_id=cid&client_secret=cs&scope=read", tokenCall.Body);
    }

    [Fact]
    public void Cookies_round_trip_and_delete()
    {
        var jar = new CookieContainer();
        jar.Add(new Cookie("sid", "abc", "/", "api.test") { HttpOnly = true, Expires = DateTime.Now.AddDays(1) });
        jar.Add(new Cookie("theme", "dark", "/", "api.test"));
        CookieJar.Save(jar, _root);

        var loaded = CookieJar.Load(_root);
        var sid = Assert.Single(CookieJar.List(loaded), c => c.Name == "sid");
        Assert.True(sid.HttpOnly);
        Assert.Equal("abc", sid.Value);
        Assert.Equal(2, CookieJar.List(loaded).Count);

        CookieJar.Delete(loaded, sid);
        Assert.Equal(["theme"], CookieJar.List(loaded).Select(c => c.Name));
        CookieJar.Clear(loaded);
        Assert.Empty(CookieJar.List(loaded));
    }

    [Fact]
    public void LocalState_round_trips_secrets_encrypted_on_disk()
    {
        var env = Guid.NewGuid();
        var state = LocalState.Load(_root);
        state.ActiveEnvironmentId = env;
        state.Set(env, "host", "http://local");
        state.Set(env, "apiKey", "s3cr3t-value", secret: true);
        state.Save();

        var file = File.ReadAllText(Path.Combine(_root, ".postfree", "state.json"));
        Assert.Contains("http://local", file);
        if (OperatingSystem.IsWindows()) Assert.DoesNotContain("s3cr3t-value", file);

        var loaded = LocalState.Load(_root);
        Assert.Equal(env, loaded.ActiveEnvironmentId);
        Assert.Equal("s3cr3t-value", loaded.CurrentValues(env)["apiKey"]);
        loaded.Remove(env, "apiKey");
        Assert.Equal(["host"], loaded.CurrentValues(env).Keys);
    }

    [Fact]
    public async Task WebSocket_echo_logs_sent_and_received()
    {
        var ct = TestContext.Current.CancellationToken;
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        using var listener = new HttpListener { Prefixes = { $"http://localhost:{port}/" } };
        listener.Start();
        var server = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            Assert.Equal("Bearer secret-token", ctx.Request.Headers["Authorization"]);
            var ws = (await ctx.AcceptWebSocketAsync("chat")).WebSocket;
            var buf = new byte[1024];
            var r = await ws.ReceiveAsync(buf, ct);
            await ws.SendAsync(buf.AsMemory(0, r.Count), WebSocketMessageType.Text, true, ct);
            await ws.ReceiveAsync(buf, ct); // close
            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", ct);
        }, ct);

        var log = new List<WsMessage>();
        await using var session = new WebSocketSession();
        session.Message += m => { lock (log) log.Add(m); };
        var req = new RequestItem
        {
            Kind = RequestKind.WebSocket, Url = $"ws://localhost:{port}/", WebSocket = new() { Subprotocols = ["chat"] },
            Auth = new AuthConfig { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = "{{tok}}" } },
        };
        await session.ConnectAsync(req, _vars, ct);
        await session.SendAsync("hi", ct);
        while (session.State == WebSocketState.Open && log.Count < 2) await Task.Delay(10, ct);
        await session.CloseAsync(ct);
        await server;

        Assert.Equal([(WsDirection.Sent, "hi"), (WsDirection.Received, "hi"), (WsDirection.Closed, "1000 bye")], log.Select(m => (m.Direction, m.Text)));
    }

    [Theory]
    [InlineData(2, "sent a,sent b,received a,received b")] // enough came: it doesn't wait for the time to be up
    [InlineData(9, "sent a,sent b,received a,received b,closed 1000 bye")] // the server closed first
    public async Task WebSocket_exchange_ends_at_enough_messages_or_the_servers_close(int most, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        using var listener = new HttpListener { Prefixes = { $"http://localhost:{port}/" } };
        listener.Start();
        _ = Task.Run(async () =>
        {
            var ws = (await (await listener.GetContextAsync()).AcceptWebSocketAsync(null)).WebSocket;
            var buf = new byte[1024];
            List<string> got = [];
            while (got.Count < 2) got.Add(System.Text.Encoding.UTF8.GetString(buf, 0, (await ws.ReceiveAsync(buf, ct)).Count));
            foreach (var text in got) await ws.SendAsync(System.Text.Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);
            if (most > 2) await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", ct);
            await ws.ReceiveAsync(buf, ct);
        }, ct);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var log = await WebSocketSession.ExchangeAsync(new() { Kind = RequestKind.WebSocket, Url = $"ws://localhost:{port}/" }, _vars, null, ["a", "b"], TimeSpan.FromSeconds(30), most, ct);

        Assert.Equal(expected, string.Join(",", log.OrderBy(m => m.Direction).Select(m => $"{m.Direction.ToString().ToLowerInvariant()} {m.Text}")));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20));
    }
}
