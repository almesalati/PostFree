using System.Net;
using System.Text;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

public sealed class ScriptingTests
{
    sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage>? respond = null) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add(request);
            return Task.FromResult(respond?.Invoke(request) ?? Json("""{"name":"ann","tags":["a","b"],"age":30}"""));
        }
    }

    static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    static HttpEngine Http(FakeHandler? handler = null) => new(new CookieContainer(), handler ?? new FakeHandler());

    static Folder Collection(string? pre = null, string? test = null) => new() { Name = "C", Scripts = { PreRequest = pre, Test = test } };

    static Folder Sub(Folder parent, string name)
    {
        var f = new Folder { Name = name, Parent = parent, Seq = parent.Folders.Count };
        parent.Folders.Add(f);
        return f;
    }

    static RequestItem Req(Folder parent, string name, string url = "http://api.test/x", string? pre = null, string? test = null)
    {
        var r = new RequestItem { Name = name, Url = url, Parent = parent, Seq = parent.Requests.Count, Scripts = { PreRequest = pre, Test = test } };
        parent.Requests.Add(r);
        return r;
    }

    static ScriptContext Ctx() => new(new VariableContext(), new RequestItem { Url = "http://api.test/x" });

    [Fact]
    public async Task PreRequest_sets_env_var_used_in_url_and_mutates_only_the_clone()
    {
        var handler = new FakeHandler();
        var col = Collection(pre: "pf.environment.set('id', 42);");
        var req = Req(col, "R", "http://api.test/users/{{id}}",
            pre: "pf.request.headers.add({ key: 'X-Id', value: pf.environment.get('id') }); pf.request.method = 'post';");
        var vars = new VariableContext();

        var result = await new RequestRunner(Http(handler)).RunAsync(req, vars, TestContext.Current.CancellationToken);

        Assert.Null(result.Error);
        var sent = Assert.Single(handler.Seen);
        Assert.Equal("http://api.test/users/42", sent.RequestUri!.ToString());
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("42", sent.Headers.GetValues("X-Id").Single());
        Assert.Equal("42", vars.Environment["id"]);
        Assert.Empty(req.Headers);
        Assert.Equal("GET", req.Method);
    }

    [Fact]
    public async Task Tests_pass_and_fail_with_response_helpers()
    {
        var req = Req(Collection(), "R", test: """
            pf.test('status', () => pf.response.to.have.status(200));
            pf.test('json', () => pf.expect(pf.response.json().tags).to.have.lengthOf(2));
            pf.test('header', () => pf.expect(pf.response.headers.get('content-type')).to.include('application/json'));
            pf.test('timing', () => pf.expect(pf.response.responseTime).to.be.a('number'));
            pf.test('wrong status', () => pf.response.to.have.status(404));
            pf.test('wrong name', () => pf.expect(pf.response.json().name).to.equal('bob'));
            """);

        var result = await new RequestRunner(Http()).RunAsync(req, new VariableContext(), TestContext.Current.CancellationToken);

        Assert.Null(result.Error);
        Assert.Equal(200, result.Response!.StatusCode);
        Assert.Equal(["status", "json", "header", "timing"], result.Tests.Where(t => t.Passed).Select(t => t.Name));
        Assert.Equal(["wrong status", "wrong name"], result.Tests.Where(t => !t.Passed).Select(t => t.Name));
        Assert.Contains("404", result.Tests.Single(t => t.Name == "wrong status").Error);
        Assert.Equal("expected 'ann' to equal 'bob'", result.Tests.Single(t => t.Name == "wrong name").Error);
    }

    [Theory]
    [InlineData("pf.expect(1).to.equal(1)", true)]
    [InlineData("pf.expect(1).to.equal('1')", false)]
    [InlineData("pf.expect({a:[1,{b:2}]}).to.eql({a:[1,{b:2}]})", true)]
    [InlineData("pf.expect({a:1}).to.eql({a:2})", false)]
    [InlineData("pf.expect({a:[1,{b:2}]}).to.deep.equal({a:[1,{b:2}]})", true)]
    [InlineData("pf.expect({a:1}).to.deep.equal({a:2})", false)]
    [InlineData("pf.expect({a:1}).to.not.deep.equal({a:2})", true)]
    [InlineData("pf.expect({a:1}).to.equal({a:1})", false)]
    [InlineData("pf.expect(true).to.be.true", true)]
    [InlineData("pf.expect(1).to.be.true", false)]
    [InlineData("pf.expect(false).to.be.false", true)]
    [InlineData("pf.expect(null).to.be.null", true)]
    [InlineData("pf.expect(undefined).to.be.undefined", true)]
    [InlineData("pf.expect('x').to.be.ok", true)]
    [InlineData("pf.expect(0).to.be.ok", false)]
    [InlineData("pf.expect(5).to.be.above(3).and.below(10)", true)]
    [InlineData("pf.expect(5).to.be.above(5)", false)]
    [InlineData("pf.expect('hello').to.include('ell')", true)]
    [InlineData("pf.expect([1,2,3]).to.include(2)", true)]
    [InlineData("pf.expect({a:1,b:2}).to.include({a:1})", true)]
    [InlineData("pf.expect({a:{b:1}}).to.have.property('a').that.has.property('b', 1)", true)]
    [InlineData("pf.expect({a:1}).to.have.property('b')", false)]
    [InlineData("pf.expect([1,2]).to.have.lengthOf(2)", true)]
    [InlineData("pf.expect('abc').to.have.lengthOf(2)", false)]
    [InlineData("pf.expect('abc123').to.match(/\\d+$/)", true)]
    [InlineData("pf.expect(1).to.not.equal(2)", true)]
    [InlineData("pf.expect(1).not.to.equal(1)", false)]
    [InlineData("pf.expect({}).to.not.have.property('x')", true)]
    [InlineData("pf.expect([]).to.be.an('array')", true)]
    [InlineData("pf.expect([]).to.be.an('object')", false)]
    [InlineData("pf.expect('s').to.be.a('string')", true)]
    [InlineData("pf.expect(null).to.be.a('null')", true)]
    public void Expect_variants(string assertion, bool passes)
    {
        var ctx = Ctx();

        var error = new ScriptEngine(Http()).Run($"pf.test('t', () => {{ {assertion}; }});", ctx, TestContext.Current.CancellationToken);

        Assert.Null(error);
        Assert.Equal(passes, Assert.Single(ctx.Tests).Passed);
    }

    [Fact]
    public void Variables_read_through_scopes_and_write_local()
    {
        var ctx = Ctx();
        ctx.Vars.Globals["g"] = "global";
        ctx.Vars.Collection["c"] = "col";
        ctx.Vars.Environment["c"] = "env";

        var error = new ScriptEngine(Http()).Run("""
            pf.variables.set('v', pf.variables.get('g') + '-' + pf.variables.get('c'));
            pf.globals.unset('g');
            pf.collectionVariables.set('n', 1 + 1);
            console.log(pf.variables.has('g'), pf.variables.get('missing'), pf.variables.replaceIn('{{v}}!'));
            console.warn('obj', { a: 1 });
            console.log(btoa('user:pw'), atob('aGk='));
            """, ctx, TestContext.Current.CancellationToken);

        Assert.Null(error);
        Assert.Equal("global-env", ctx.Vars.Local["v"]);
        Assert.False(ctx.Vars.Globals.ContainsKey("g"));
        Assert.Equal("2", ctx.Vars.Collection["n"]);
        Assert.Equal(["false undefined global-env!", """[warn] obj {"a":1}""", "dXNlcjpwdw== hi"], ctx.Console);
    }

    [Fact]
    public async Task Script_errors_are_surfaced_and_keep_prior_output()
    {
        var handler = new FakeHandler();
        var runner = new RequestRunner(Http(handler));
        var col = Collection();
        var badPre = Req(col, "Pre", pre: "console.log('before'); throw new Error('boom');");
        var badTest = Req(col, "Test", test: "pf.test('ok', () => {}); undefinedFn();");

        var pre = await runner.RunAsync(badPre, new VariableContext(), TestContext.Current.CancellationToken);
        var test = await runner.RunAsync(badTest, new VariableContext(), TestContext.Current.CancellationToken);

        Assert.Contains("boom", pre.Error);
        Assert.StartsWith("Pre-request script of 'Pre'", pre.Error);
        Assert.Null(pre.Response);
        Assert.Equal(["before"], pre.Console);
        Assert.Single(handler.Seen);
        Assert.Contains("undefinedFn", test.Error);
        Assert.NotNull(test.Response);
        Assert.True(Assert.Single(test.Tests).Passed);
    }

    [Theory]
    [InlineData("System.IO.File.Exists('x')")]
    [InlineData("importNamespace('System.IO')")]
    [InlineData("__pf_log.GetType().Assembly")]
    public void Clr_is_not_accessible(string script)
    {
        Assert.NotNull(new ScriptEngine(Http()).Run(script, Ctx(), TestContext.Current.CancellationToken));
    }

    sealed class Hang : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    [Fact]
    public async Task Cancelling_a_send_reads_as_cancelled_not_as_a_failure()
    {
        var hang = new Hang();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var run = new RequestRunner(new HttpEngine(new CookieContainer(), hang)).RunAsync(new RequestItem { Url = "http://api.test/slow" }, new VariableContext(), cts.Token);
        await hang.Started.Task;
        await cts.CancelAsync();
        var result = await run;
        Assert.Equal(RequestRunner.CancelledMessage, result.Error);
        Assert.Null(result.Response);
    }

    [Fact]
    public void Infinite_loop_times_out()
    {
        var error = new ScriptEngine(Http(), TimeSpan.FromMilliseconds(200)).Run("while (true) {}", Ctx(), TestContext.Current.CancellationToken);

        Assert.Contains("timed out", error);
    }

    [Fact]
    public async Task SendRequest_runs_synchronously_and_feeds_the_main_request()
    {
        var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath == "/token" ? Json("""{"token":"t1"}""") : null!);
        var req = Req(Collection(), "R", "http://api.test/data", pre: """
            pf.sendRequest({ url: 'http://api.test/token', method: 'POST', header: { 'X-A': '1' }, body: { mode: 'raw', raw: '{}' } },
              (err, res) => pf.variables.set('tok', res.json().token));
            pf.request.headers.upsert({ key: 'Authorization', value: 'Bearer ' + pf.variables.get('tok') });
            """);

        var result = await new RequestRunner(Http(handler)).RunAsync(req, new VariableContext(), TestContext.Current.CancellationToken);

        Assert.Null(result.Error);
        Assert.Equal(["http://api.test/token", "http://api.test/data"], handler.Seen.Select(s => s.RequestUri!.ToString()));
        Assert.Equal(HttpMethod.Post, handler.Seen[0].Method);
        Assert.Equal("Bearer t1", handler.Seen[1].Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task SendRequest_exchanges_are_recorded_in_order_with_console_positions()
    {
        var handler = new FakeHandler(r => r.RequestUri!.AbsolutePath == "/fail" ? throw new HttpRequestException("refused") : null!);
        var vars = new VariableContext { Environment = { ["host"] = "http://api.test" } };
        var req = Req(Collection(), "R", "http://api.test/main", pre: """
            console.log('before');
            pf.sendRequest('{{host}}/one', () => console.log('one done'));
            pf.sendRequest({ url: 'http://api.test/fail', method: 'PUT' }, err => console.log(err.message));
            """, test: "pf.sendRequest('http://api.test/two', () => {});");

        var result = await new RequestRunner(Http(handler)).RunAsync(req, vars, TestContext.Current.CancellationToken);

        Assert.Null(result.Error);
        Assert.Equal(["before", "one done", "refused"], result.Console);
        Assert.Equal(3, result.PreRequestConsoleCount);
        Assert.Collection(result.Exchanges,
            x => { Assert.Equal((1, "GET", "http://api.test/one", 200, null), (x.ConsoleIndex, x.Method, x.Url, x.Response!.StatusCode, x.Error)); },
            x => { Assert.Equal((2, "PUT", "http://api.test/fail", null, "refused"), (x.ConsoleIndex, x.Method, x.Url, x.Response, x.Error)); },
            x => { Assert.Equal((3, "http://api.test/two"), (x.ConsoleIndex, x.Url)); });
    }

    [Fact]
    public async Task Collection_runner_orders_depth_first_and_honors_setNextRequest()
    {
        var col = Collection();
        var f = Sub(col, "F");
        var g = Sub(col, "G");
        Req(g, "D", test: "pf.test('d', () => {});");
        Req(f, "C", test: "postman.setNextRequest(null);");
        Req(col, "A", test: "pm.execution.setNextRequest('C');"); // pm: the legacy name of pf
        Req(col, "B");
        var runner = new CollectionRunner(new RequestRunner(Http()));
        List<string> progress = [];

        var summary = await runner.RunAsync(col, new VariableContext(), new(Iterations: 2),
            new SyncProgress(r => progress.Add(r.Request.Name)), TestContext.Current.CancellationToken);

        Assert.Equal(["A", "B", "C", "D"], CollectionRunner.Order(col).Select(r => r.Name));
        Assert.Equal(["A", "C", "A", "C"], summary.Results.Select(r => r.Request.Name));
        Assert.Equal([0, 0, 1, 1], summary.Results.Select(r => r.Iteration));
        Assert.Equal(progress, summary.Results.Select(r => r.Request.Name));
    }

    [Fact]
    public async Task Csv_data_drives_iterations_and_variables_persist_across_requests()
    {
        var rows = CollectionRunner.ParseCsv("id,name\r\n1,\"Smith, J\"\n2,\"say \"\"hi\"\"\nthere\"\n\n");
        var handler = new FakeHandler();
        var col = Collection();
        Req(col, "Get", "http://api.test/users/{{id}}", test: """
            pf.collectionVariables.set('n', Number(pf.collectionVariables.get('n') || 0) + 1);
            pf.test('has name', () => pf.expect(pf.iterationData.get('name')).to.be.a('string').and.not.equal(''));
            pf.test('fails', () => pf.expect(pf.iterationData.get('id')).to.equal('1'));
            """);
        var vars = new VariableContext();

        var summary = await new CollectionRunner(new RequestRunner(Http(handler))).RunAsync(col, vars, new(Data: rows),
            ct: TestContext.Current.CancellationToken);

        Assert.Equal("Smith, J", rows[0]["name"]);
        Assert.Equal("say \"hi\"\nthere", rows[1]["name"]);
        Assert.Equal(2, rows.Count);
        Assert.Equal(["http://api.test/users/1", "http://api.test/users/2"], handler.Seen.Select(s => s.RequestUri!.ToString()));
        Assert.Equal("2", vars.Collection["n"]);
        Assert.Equal((4, 3, 1), (summary.TotalTests, summary.PassedTests, summary.FailedTests));
        Assert.Equal("1", CollectionRunner.ParseJsonData("""[{"id":1,"s":"x"}]""")[0]["id"]);
    }

    [Fact]
    public async Task Monitor_runs_its_collection_with_environment_values()
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-" + Guid.NewGuid().ToString("N"));
        try
        {
            var ws = WorkspaceStore.Create(root, "W");
            var store = new WorkspaceStore(root);
            var col = store.CreateCollection(ws, "C");
            var req = store.CreateRequest(col, "R");
            req.Url = "{{base}}/ping";
            var env = store.CreateEnvironment(ws, "E");
            var monitor = store.CreateMonitor(ws, "M", col.Id);
            monitor.EnvironmentId = env.Id;
            var handler = new FakeHandler();

            var summary = await MonitorRunner.RunAsync(ws, monitor,
                id => id == env.Id ? new Dictionary<string, string> { ["base"] = "http://api.test" } : null,
                Http(handler), TestContext.Current.CancellationToken);

            Assert.Null(Assert.Single(summary.Results).Error);
            Assert.Equal("http://api.test/ping", Assert.Single(handler.Seen).RequestUri!.ToString());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Non_http_kinds_point_to_the_session()
    {
        var req = new RequestItem { Kind = RequestKind.WebSocket, Url = "ws://x" };

        var result = await new RequestRunner(Http()).RunAsync(req, new VariableContext(), TestContext.Current.CancellationToken);

        Assert.Contains("WebSocket/gRPC session", result.Error);
    }

    sealed class SyncProgress(Action<RunResult> report) : IProgress<RunResult>
    {
        public void Report(RunResult value) => report(value);
    }
}
