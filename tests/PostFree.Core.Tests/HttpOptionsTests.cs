using System.Net;
using System.Net.Sockets;
using System.Text;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;

namespace PostFree.Core.Tests;

/// <summary>Preferences → HttpEngine/ScriptEngine: a real SocketsHttpHandler against a local HttpListener and a tiny TCP proxy.</summary>
public sealed class HttpOptionsTests : IDisposable
{
    readonly HttpListener _server;
    readonly TcpListener _proxy = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource _stop = new();
    readonly List<string> _proxied = [];
    readonly int _port;
    readonly HttpEngine _engine = new(new CookieContainer());
    readonly VariableContext _vars = new();

    public HttpOptionsTests()
    {
        _port = FreePort();
        _server = new HttpListener { Prefixes = { $"http://localhost:{_port}/" } };
        _server.Start();
        _ = Task.Run(ServeAsync);
        _proxy.Start();
        _ = Task.Run(ProxyAsync);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _server.Close();
        _proxy.Stop();
        _stop.Dispose();
    }

    static int FreePort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    /// <summary>/slow waits; /r/N redirects to /r/N-1 until /r/0; anything else answers "direct".</summary>
    async Task ServeAsync()
    {
        while (_server.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _server.GetContextAsync(); }
            catch (Exception) { return; }
            _ = Task.Run(async () =>
            {
                try
                {
                    var path = ctx.Request.Url!.AbsolutePath;
                    if (path == "/slow") await Task.Delay(5000, _stop.Token);
                    if (path.StartsWith("/r/", StringComparison.Ordinal) && int.Parse(path[3..]) is > 0 and var n)
                    {
                        ctx.Response.StatusCode = 302;
                        ctx.Response.RedirectLocation = $"/r/{n - 1}";
                        ctx.Response.Close();
                        return;
                    }
                    var body = Encoding.UTF8.GetBytes("direct");
                    await ctx.Response.OutputStream.WriteAsync(body, _stop.Token);
                    ctx.Response.Close();
                }
                catch (Exception) { /* client gone or test over */ }
            });
        }
    }

    /// <summary>Records each request line and answers "proxy" itself.</summary>
    async Task ProxyAsync()
    {
        while (true)
        {
            TcpClient client;
            try { client = await _proxy.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception) { return; }
            using (client)
            {
                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII);
                var line = await reader.ReadLineAsync(_stop.Token);
                lock (_proxied) _proxied.Add(line ?? "");
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(_stop.Token))) { }
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nproxy"u8.ToArray(), _stop.Token);
            }
        }
    }

    Task<ResponseData> Get(string url, CancellationToken? ct = null) =>
        _engine.SendAsync(new RequestItem { Method = "GET", Url = url }, _vars, ct ?? TestContext.Current.CancellationToken);

    string Local(string path) => $"http://localhost:{_port}{path}";

    [Fact]
    public async Task Timeout_is_a_request_error_and_cancel_stays_a_cancel()
    {
        _engine.Options = new HttpOptions { TimeoutMs = 200 };
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Get(Local("/slow")));
        Assert.Contains("timed out", ex.Message);
        Assert.IsType<TimeoutException>(ex.InnerException);

        _engine.Options = new HttpOptions { TimeoutMs = 0 };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Get(Local("/slow"), cts.Token));
    }

    [Fact]
    public async Task No_timeout_by_default_and_a_hanging_OAuth2_token_endpoint_times_out()
    {
        Assert.Equal(0, HttpOptions.Default.TimeoutMs);

        _engine.Options = new HttpOptions { TimeoutMs = 200 };
        var auth = new AuthConfig { Type = AuthType.OAuth2, Values = { [AuthKeys.TokenUrl] = Local("/slow"), [AuthKeys.ClientId] = "id" } };
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            _engine.SendAsync(new RequestItem { Url = Local("/plain"), Auth = auth }, _vars, TestContext.Current.CancellationToken));
        Assert.Contains("timed out", ex.Message);
    }

    [Theory]
    [InlineData("http://example.com/", true)]
    [InlineData("http://api.example.com/", true)]      // bare domain covers subdomains (curl)
    [InlineData("http://notexample.com/", false)]
    [InlineData("http://host.test:8080/", true)]       // port given: must match
    [InlineData("http://host.test:9090/", false)]
    [InlineData("http://[::1]:5000/", true)]           // default list
    [InlineData("http://other.test/", false)]
    public void NoProxy_matches_curl_style(string url, bool bypassed)
    {
        var o = new HttpOptions { Proxy = new() { Mode = "Manual", Http = "127.0.0.1:1", NoProxy = new ProxyOptions().NoProxy + ", example.com, host.test:8080" } };
        using var h = o.CreateHandler();
        Assert.Equal(bypassed, h.Proxy!.IsBypassed(new Uri(url)));
    }

    [Fact]
    public async Task Invalid_proxy_address_is_a_clear_request_error()
    {
        _engine.Options = new HttpOptions { Proxy = new() { Mode = "Manual", Http = "http://bad host:x" } };
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Get("http://api.example.test/"));
        Assert.Contains("Invalid proxy address", ex.Message);
    }

    [Fact]
    public async Task Redirects_follow_up_to_the_limit_or_not_at_all()
    {
        Assert.Equal(200, (await Get(Local("/r/3"))).StatusCode);

        _engine.Options = new HttpOptions { MaxRedirects = 2 }; // rebuilds the handler on the next send
        Assert.Equal(302, (await Get(Local("/r/3"))).StatusCode);

        _engine.Options = new HttpOptions { FollowRedirects = false };
        var res = await Get(Local("/r/1"));
        Assert.Equal(302, res.StatusCode);
        Assert.Contains(res.Headers, h => h.Key == "Location" && h.Value == "/r/0");
    }

    [Fact]
    public async Task Request_settings_override_the_app_defaults()
    {
        var ct = TestContext.Current.CancellationToken;
        var noFollow = new RequestItem { Method = "GET", Url = Local("/r/1"), Settings = new() { FollowRedirects = false } };
        Assert.Equal(302, (await _engine.SendAsync(noFollow, _vars, ct)).StatusCode);
        Assert.Equal(200, (await Get(Local("/r/1"))).StatusCode); // the app-wide client still follows

        var slow = new RequestItem { Method = "GET", Url = Local("/slow"), Settings = new() { TimeoutMs = 200 } };
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _engine.SendAsync(slow, _vars, ct));
        Assert.Contains("Settings tab", ex.Message);

        Assert.Same(HttpOptions.Default, HttpOptions.Default.With(new RequestSettings()));
        Assert.Equal(new HttpOptions { HttpVersion = "2", MaxRedirects = 3 },
            HttpOptions.Default.With(new RequestSettings { HttpVersion = "2", MaxRedirects = 3 }));
    }

    [Fact]
    public async Task Manual_proxy_routes_http_and_NoProxy_bypasses_it()
    {
        var port = ((IPEndPoint)_proxy.LocalEndpoint).Port;
        _engine.Options = new HttpOptions { Proxy = new() { Mode = "Manual", Http = $"127.0.0.1:{port}", NoProxy = "*.internal, localhost" } };

        Assert.Equal("proxy", (await Get("http://api.example.test/things")).BodyText);
        Assert.Equal("GET http://api.example.test/things HTTP/1.1", Assert.Single(_proxied));

        Assert.Equal("direct", (await Get(Local("/plain"))).BodyText);
        Assert.Single(_proxied);

        _engine.Options = _engine.Options with { Proxy = _engine.Options.Proxy with { Mode = "None" } };
        Assert.Equal("direct", (await Get(Local("/plain"))).BodyText);
        Assert.Single(_proxied);
    }

    static ScriptContext Ctx() => new(new VariableContext(), new RequestItem { Url = "http://api.test/x" });

    [Fact]
    public void Script_timeout_comes_from_ScriptOptions()
    {
        _engine.ScriptOptions = new ScriptOptions { TimeoutMs = 150 };
        var error = new ScriptEngine(_engine).Run("while (true) {}", Ctx(), TestContext.Current.CancellationToken);
        Assert.Contains("timed out after 0.15s", error);
    }

    [Fact]
    public void SendRequest_can_be_disabled()
    {
        _engine.ScriptOptions = new ScriptOptions { AllowSendRequest = false };
        var error = new ScriptEngine(_engine).Run($"pm.sendRequest('{Local("/plain")}', () => {{}});", Ctx(), TestContext.Current.CancellationToken);
        Assert.Contains("disabled in Preferences", error);
    }

    [Fact]
    public void Strict_mode_rejects_implicit_globals()
    {
        const string script = "undeclaredGlobal = 1;";
        Assert.Null(new ScriptEngine(_engine).Run(script, Ctx(), TestContext.Current.CancellationToken));

        _engine.ScriptOptions = new ScriptOptions { StrictMode = true }; // same source, separate cache entry
        Assert.NotNull(new ScriptEngine(_engine).Run(script, Ctx(), TestContext.Current.CancellationToken));
    }
}
