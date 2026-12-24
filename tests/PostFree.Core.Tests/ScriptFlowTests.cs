using System.Net;
using System.Text;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;

namespace PostFree.Core.Tests;

/// <summary>
/// Scripts that wait and reuse: top-level await, timers, async tests, cookies, <c>pf.execution.runRequest</c>, and dynamic
/// variables kept under a name (<c>{{$guid as orderId}}</c>).
/// </summary>
public sealed class ScriptFlowTests
{
    sealed class Handler(Func<HttpRequestMessage, string> respond) : HttpMessageHandler
    {
        public List<(string Url, string? Auth, string Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(respond(request), Encoding.UTF8, "application/json"), RequestMessage = request };
        }
    }

    readonly Handler _handler = new(r => r.RequestUri!.AbsolutePath == "/login" ? """{"token":"t1"}""" : "{}");
    readonly VariableContext _vars = new();
    readonly Folder _collection = new() { Name = "C" };

    RequestItem Add(string name, string url, string? pre = null, string? post = null)
    {
        var r = new RequestItem { Name = name, Url = url, Parent = _collection, Scripts = { PreRequest = pre, Test = post } };
        _collection.Requests.Add(r);
        return r;
    }

    Task<RunResult> Send(RequestItem r, ScriptOptions? options = null) =>
        new RequestRunner(new HttpEngine(new CookieContainer(), _handler) { ScriptOptions = options ?? ScriptOptions.Default }).RunAsync(r, _vars, TestContext.Current.CancellationToken);

    Task<RunResult> Pre(string script, ScriptOptions? options = null) => Send(Add("Main", "http://api.test/main", script), options);

    [Fact]
    public async Task Top_level_await_works_and_errors_keep_their_line()
    {
        var ok = await Pre("""
            const res = await pf.sendRequest("http://api.test/login");
            pf.environment.set("token", res.json().token);
            """);
        Assert.Null(ok.Error);
        Assert.Equal("t1", _vars.Environment["token"]);

        Assert.Contains("Line 2: boom", (await Pre("await pf.sendRequest('http://api.test/x');\nthrow new Error('boom');")).Error);
        var first = await Pre("await missing();");
        Assert.Contains("Line 1: missing is not defined", first.Error);
        Assert.Equal(7, first.ScriptError!.Column);
        Assert.Contains("never finishes", (await Pre("await new Promise(() => {});")).Error);
        Assert.Contains("timed out", (await Pre("await 1; while (true) {}", ScriptOptions.Default with { TimeoutMs = 300 })).Error);

        Assert.Null(ScriptEngine.SyntaxError("const r = await f();"));
        Assert.Equal((2, 14), ScriptEngine.SyntaxError("await f();\nconst b = a +;") is var (line, col, _) ? (line, col) : default);
    }

    [Fact]
    public async Task Timers_run_in_due_order_within_the_script_timeout()
    {
        var r = await Pre("""
            setTimeout(() => console.log("late"), 500);
            setTimeout(x => console.log(x), 300, "early");
            clearTimeout(setTimeout(() => console.log("never"), 1));
            let n = 0;
            const id = setInterval(() => { if (++n === 2) clearInterval(id); console.log("tick " + n); }, 1);
            await new Promise(done => setTimeout(done, 600));
            console.log("end");
            """);
        Assert.Null(r.Error);
        Assert.Equal(["tick 1", "tick 2", "early", "late", "end"], r.Console);

        var limit = ScriptOptions.Default with { TimeoutMs = 300 };
        Assert.Contains("timed out", (await Pre("pf.sleep(60000);", limit)).Error);
        Assert.Contains("timed out", (await Pre("setInterval(() => {}, 5);", limit)).Error);
        Assert.Contains("Line 1: late", (await Pre("setTimeout(() => { throw new Error('late'); }, 5);")).Error);
    }

    [Fact]
    public async Task Async_tests_are_recorded_when_they_finish()
    {
        var r = await Pre("""
            pf.test("rejects", async () => { await 1; pf.expect(1).to.equal(2); });
            pf.test("passes", async () => { await new Promise(done => setTimeout(done, 5)); });
            pf.test("done", done => setTimeout(() => done(), 1));
            pf.test("done fails", done => done(new Error("no")));
            pf.test("hangs", () => new Promise(() => {}));
            pf.test.skip("skipped", () => { throw 1; });
            """);
        Assert.Null(r.Error);
        Assert.Equal(["done", "passes"], r.Tests.Where(t => t.Passed).Select(t => t.Name).Order());
        Assert.Equal(["done fails", "hangs", "rejects"], r.Tests.Where(t => !t.Passed).Select(t => t.Name).Order());
        Assert.Equal(["[info] Skipped test: skipped"], r.Console);
    }

    [Fact]
    public async Task Cookies_of_the_request_url_are_read_and_changed()
    {
        var jar = new CookieContainer();
        jar.Add(new Uri("http://api.test/"), new Cookie("sid", "1"));
        jar.Add(new Uri("http://other.test/"), new Cookie("secret", "x"));
        var r = await new RequestRunner(new HttpEngine(jar, _handler)).RunAsync(Add("Main", "http://api.test/main", """
            console.log(JSON.stringify(pf.cookies.toObject()), pf.cookies.get("secret") === undefined);
            pf.cookies.set("theme", "dark");
            pf.cookies.unset("sid");
            """, """console.log(pf.cookies.has("sid"), pf.cookies.get("theme"));"""), _vars, TestContext.Current.CancellationToken);
        Assert.Null(r.Error);
        Assert.Equal(["""{"sid":"1"} true""", "false dark"], r.Console);
    }

    [Fact]
    public async Task RunRequest_runs_a_saved_request_with_its_auth_and_scripts()
    {
        var login = Add("Log in", "http://api.test/login", "console.log('signing in');", "pf.environment.set('token', pf.response.json().token); pf.test('t', () => {});");
        login.Auth = new() { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = "client" } };
        var main = Add("Main", "http://api.test/main?t={{token}}", """
            const res = await pf.execution.runRequest("Log in");
            console.log(res.code);
            """);
        var r = await Send(main);
        Assert.Null(r.Error);
        Assert.Equal([("http://api.test/login", "Bearer client"), ("http://api.test/main?t=t1", null)], _handler.Seen.Select(s => (s.Url, s.Auth)));
        Assert.Equal(["[Log in] signing in", "200"], r.Console);
        Assert.Empty(r.Tests); // the other request's tests aren't this one's
        Assert.EndsWith("/login", Assert.Single(r.Exchanges).Url);

        Assert.Contains("no request \"Nope\"", (await Pre("await pf.execution.runRequest('Nope');")).Error);
        var self = Add("Self", "http://api.test/self", "await pf.execution.runRequest('Self');");
        Assert.Contains("requests deep", (await Send(self)).Error);
        Assert.Contains("disabled", (await Pre("await pf.execution.runRequest('Log in');", ScriptOptions.Default with { AllowSendRequest = false })).Error);
    }

    [Fact]
    public async Task A_named_dynamic_value_is_the_same_all_over_one_send()
    {
        var r = Add("Order", "http://api.test/{{$guid as orderId}}", post: "pf.globals.set('seen', pf.variables.get('orderId'));");
        r.Method = "POST";
        r.Body = new() { Mode = BodyMode.Raw, Raw = "{{$guid as orderId}} {{orderId}} {{$guid}}" };
        await Send(r);
        await Send(r);
        string[] ids = [.. _handler.Seen.Select(s => s.Url[^36..])];
        Assert.NotEqual(ids[0], ids[1]); // a new one per send
        Assert.StartsWith($"{ids[0]} {ids[0]} ", _handler.Seen[0].Body);
        Assert.NotEqual(ids[0], _handler.Seen[0].Body[^36..]);
        Assert.Equal(ids[1], _vars.Globals["seen"]);
    }

    [Fact]
    public void Text_functions_transform_variables()
    {
        _vars.Local["user"] = "ann";
        _vars.Local["quote"] = "say \"hi\"\nbye";
        Assert.Equal("YW5uOnB3", _vars.Resolve("{{$base64 {{user}}:pw}}"));
        Assert.Equal("a%20b%26c", _vars.Resolve("{{$urlEncode a b&c}}"));
        Assert.Equal("""{"t":"say \"hi\"\nbye"}""", _vars.Resolve("""{"t":"{{$jsonEscape {{quote}}}}"}"""));
        // RFC 4231's "Jefe" case; sha256 is the default, a quoted key may hold spaces.
        const string Expected = "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843";
        Assert.Equal(Expected, _vars.Resolve("{{$hmac Jefe what do ya want for nothing?}}"));
        Assert.Equal(Expected, _vars.Resolve("{{$hmac sha256 \"Jefe\" \"what do ya want for nothing?\"}}"));
        Assert.Equal("{{$hmac onlykey}}", _vars.Resolve("{{$hmac onlykey}}"));
        Assert.Null(FakeData.NameOf("$hash sha256 same as before")); // part of the text, as it always was
        Assert.Equal("id", FakeData.NameOf("{{$randomInt 1 5 as id}}"));
    }

    [Fact]
    public async Task More_chai_and_the_environment_name()
    {
        _vars.AddEnvironment(new EnvironmentModel { Name = "Dev" }, null);
        var r = await Pre("""
            pf.expect(pf.environment.name).to.equal("Dev");
            pf.expect(0.1 + 0.2).to.be.closeTo(0.3, 1e-9);
            pf.expect(4).to.satisfy(n => n % 2 === 0);
            pf.expect("abc").to.startWith("a").and.endWith("c");
            pf.expect(() => { throw new TypeError("bad input"); }).to.throw(TypeError);
            pf.expect(() => { throw new Error("bad input"); }).to.throw("input");
            pf.expect(() => {}).to.not.throw();
            pf.expect({ a: { "b": [{ c: 1 }] } }).to.have.nested.property("a.b[0].c", 1);
            pf.expect([1, 2]).to.have.length(2);
            pf.test("fails", () => pf.expect(() => {}).to.throw());
            """);
        Assert.Null(r.Error);
        Assert.False(Assert.Single(r.Tests).Passed);
    }
}
