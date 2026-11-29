using System.Net;
using System.Text;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using TestResult = PostFree.Core.Scripting.TestResult;

namespace PostFree.Core.Tests;

/// <summary>
/// The richer script API: Chai's keys / oneOf / within / members / instanceOf and JSON Schema, Postman's response assertions,
/// <c>pf.info</c>, <c>pf.execution.skipRequest</c>, and script errors that name their line.
/// </summary>
public sealed class ScriptApiTests
{
    sealed class Handler(HttpStatusCode code, string body) : HttpMessageHandler
    {
        public int Sent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent++;
            var r = new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            r.Headers.Add("X-Rate", "5");
            return Task.FromResult(r);
        }
    }

    const string User = """{"id":7,"name":"ann","tags":["a","b"],"address":{"city":"Tripoli"}}""";

    static async Task<(RunResult Result, Handler Handler)> Run(string? pre = null, string? post = null, HttpStatusCode code = HttpStatusCode.OK, string body = User)
    {
        var handler = new Handler(code, body);
        var col = new Folder { Name = "C" };
        var req = new RequestItem { Name = "Get user", Url = "http://api.test/u", Parent = col, Scripts = { PreRequest = pre, Test = post } };
        col.Requests.Add(req);
        var result = await new RequestRunner(new HttpEngine(new CookieContainer(), handler)).RunAsync(req, new VariableContext(), TestContext.Current.CancellationToken);
        return (result, handler);
    }

    /// <summary>Runs each line as its own pf.test and returns (passed, error) per line, in order.</summary>
    static async Task<List<TestResult>> Tests(string post, HttpStatusCode code = HttpStatusCode.OK, string body = User)
    {
        var lines = post.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var script = string.Join("\n", lines.Select((l, i) => $"pf.test('{i}', () => {{ {l} }});"));
        var (result, _) = await Run(post: script, code: code, body: body);
        Assert.Null(result.Error);
        return [.. result.Tests];
    }

    static void AssertOutcomes(List<TestResult> tests, params bool[] passed)
    {
        Assert.Equal(passed.Length, tests.Count);
        for (var i = 0; i < passed.Length; i++)
            Assert.True(tests[i].Passed == passed[i], $"line {i}: expected {(passed[i] ? "pass" : "fail")}, got {tests[i].Error ?? "pass"}");
    }

    [Fact]
    public async Task Chai_keys_oneOf_within_members_and_instanceOf()
    {
        var tests = await Tests("""
            pf.expect({ a: 1, b: 2 }).to.have.all.keys('a', 'b');
            pf.expect({ a: 1, b: 2 }).to.have.keys(['a']);
            pf.expect({ a: 1, b: 2 }).to.include.keys('a');
            pf.expect({ a: 1, b: 2 }).to.have.any.keys('z', 'b');
            pf.expect({ a: 1 }).to.not.have.any.keys('z');
            pf.expect('b').to.be.oneOf(['a', 'b']);
            pf.expect({ x: 1 }).to.be.oneOf([{ x: 1 }]);
            pf.expect({ x: 1 }).to.deep.be.oneOf([{ x: 1 }]);
            pf.expect(5).to.be.within(1, 5);
            pf.expect([1, 2, 3]).to.have.members([3, 1, 2]);
            pf.expect([1, 2, 3]).to.have.members([1, 2]);
            pf.expect([1, 2, 3]).to.include.members([2, 1]);
            pf.expect([{ id: 1 }]).to.contain.members([{ id: 1 }]);
            pf.expect(new Date()).to.be.an.instanceOf(Date);
            pf.expect([]).to.be.instanceof(Object);
            pf.expect('hello').to.include('ell');
            pf.expect([1, 2]).to.contain(2).and.have.lengthOf(2);
            """);
        AssertOutcomes(tests, true, false, true, true, true, true, false, true, true, true, false, true, true, true, true, true, true);
        Assert.Equal("expected {\"a\":1,\"b\":2} to have exactly the keys 'a'", tests[1].Error);
    }

    [Fact]
    public async Task Json_schema_checks_types_required_and_nested_values_with_paths()
    {
        const string schema = """
            { type: 'object', required: ['id', 'name', 'email'], additionalProperties: false,
              properties: { id: { type: 'integer', minimum: 1 }, name: { type: 'string', minLength: 2 }, email: { type: 'string' },
                tags: { type: 'array', items: { enum: ['a', 'b'] }, uniqueItems: true },
                address: { $ref: '#/$defs/address' } },
              $defs: { address: { type: 'object', properties: { city: { type: 'string', pattern: '^T' } } } } }
            """;
        var tests = await Tests($$"""
            pf.response.to.have.jsonSchema({ type: 'object', required: ['id'], properties: { id: { type: 'number' }, address: { type: 'object' } } });
            pf.expect(pf.response.json().tags).to.have.jsonSchema({ type: 'array', minItems: 2, items: { type: 'string' } });
            pf.response.to.have.jsonSchema({{schema.ReplaceLineEndings(" ")}});
            pf.expect(null).to.have.jsonSchema({ type: 'string', nullable: true });
            pf.expect({ kind: 'cat' }).to.have.jsonSchema({ oneOf: [{ properties: { kind: { const: 'cat' } } }, { properties: { kind: { const: 'dog' } } }] });
            pf.expect([1, 'x']).to.have.jsonSchema({ prefixItems: [{ type: 'integer' }, { type: 'integer' }] });
            pf.expect({ id: 'x' }).not.to.have.jsonSchema({ properties: { id: { type: 'integer' } } });
            """);
        AssertOutcomes(tests, true, true, false, true, true, false, true);
        Assert.Contains("$: missing required property 'email'", tests[2].Error);
        Assert.DoesNotContain("$.address", tests[2].Error); // the $ref'd definition matches
        Assert.Contains("$[1]: expected integer, got string", tests[5].Error);

        var (bad, _) = await Run(post: "pf.test('s', () => pf.response.to.have.jsonSchema({ properties: { address: { properties: { city: { maxLength: 3 } } } } }));");
        Assert.Contains("$.address.city: longer than 3 characters", bad.Tests[0].Error);
    }

    [Fact]
    public async Task Response_assertions_cover_status_classes_headers_and_bodies()
    {
        var ok = await Tests("""
            pf.response.to.be.ok;
            pf.response.to.be.success;
            pf.response.to.be.json;
            pf.response.to.be.withBody;
            pf.response.to.not.be.error;
            pf.response.to.have.header('x-rate', 5);
            pf.response.to.have.header('X-Rate', '6');
            pf.response.to.have.body(/"name":"ann"/);
            pf.response.to.have.jsonBody();
            pf.response.to.have.jsonBody('address.city', 'Tripoli');
            pf.response.to.have.jsonBody('$.tags[1]');
            pf.response.to.have.jsonBody('tags[5]');
            pf.response.to.not.have.jsonBody('password');
            pf.response.to.be.notFound;
            """);
        AssertOutcomes(ok, true, true, true, true, true, true, false, true, true, true, true, false, true, false);
        Assert.Equal("expected response to have header 'X-Rate' of '6' but got '5'", ok[6].Error);
        Assert.Equal("expected response to be not found (404) but got 200", ok[13].Error);

        var missing = await Tests("""
            pf.response.to.be.notFound;
            pf.response.to.be.clientError;
            pf.response.to.be.error;
            pf.response.to.be.ok;
            pf.response.to.have.status(404);
            pf.response.to.have.status('Not Found');
            pf.response.to.not.be.json;
            """, HttpStatusCode.NotFound, "gone");
        AssertOutcomes(missing, true, true, true, false, true, true, true);
        Assert.Equal("expected response to be 2xx but got 404", missing[3].Error);
    }

    [Fact]
    public async Task Info_names_the_request_and_the_event()
    {
        var (result, _) = await Run(pre: "console.log(pf.info.eventName, pf.info.requestName, pf.info.iteration, pf.info.iterationCount, typeof pf.info.requestId);",
            post: "console.log(pm.info.eventName);");
        Assert.Null(result.Error);
        Assert.Equal(["prerequest Get user 0 1 string", "test"], result.Console);
    }

    [Fact]
    public async Task Skip_request_sends_nothing_and_ends_the_pre_request_steps()
    {
        var handler = new Handler(HttpStatusCode.OK, User);
        var col = new Folder { Name = "C" };
        var req = new RequestItem { Name = "R", Url = "http://api.test/u", Parent = col };
        req.Scripts.PreRequestSteps = [new ScriptStep { Code = "if (!pf.environment.get('token')) pf.execution.skipRequest(); console.log('rest of the step');" }, new ScriptStep { Code = "console.log('next step');" }];
        req.Scripts.Test = "console.log('post');";
        col.Requests.Add(req);
        var result = await new RequestRunner(new HttpEngine(new CookieContainer(), handler)).RunAsync(req, new VariableContext(), TestContext.Current.CancellationToken);

        Assert.True(result.Skipped);
        Assert.Equal(RequestRunner.SkippedMessage, result.Error);
        Assert.Null(result.Response);
        Assert.Equal(0, handler.Sent);
        Assert.EndsWith("rest of the step", Assert.Single(result.Console)); // the calling step finishes; later steps and post-response don't run

        var (post, _) = await Run(post: "pf.execution.skipRequest();");
        Assert.Contains("pre-request scripts only", post.Error);
        Assert.False(post.Skipped);
    }

    [Fact]
    public void Every_snippet_runs_as_inserted_in_its_stage()
    {
        var engine = new ScriptEngine(new HttpEngine(new CookieContainer(), new Handler(HttpStatusCode.OK, User)));
        var response = new ResponseData(200, "OK", [new("Content-Type", "application/json"), new("Location", "/u/7")], Encoding.UTF8.GetBytes(User),
            TimeSpan.FromMilliseconds(40), "application/json");
        Assert.True(ScriptSnippets.All.Count >= 30);
        foreach (var snippet in ScriptSnippets.All)
            foreach (var stage in new[] { ScriptStage.PreRequest, ScriptStage.PostResponse }.Where(st => ScriptSnippets.For(st).Contains(snippet)))
            {
                var vars = new VariableContext();
                foreach (var name in new[] { "token", "username", "password", "apiSecret", "clientId", "clientSecret", "baseUrl" })
                    vars.Environment[name] = name == "baseUrl" ? "http://api.test" : "x";
                var ctx = new ScriptContext(vars, new RequestItem { Name = "R", Url = "http://api.test/u", Body = new RequestBody { Mode = BodyMode.Raw, Raw = "{}" } })
                {
                    Response = stage == ScriptStage.PostResponse ? response : null,
                };
                var (code, caret) = ScriptSnippets.Expand(snippet, "");
                Assert.InRange(caret, 0, code.Length);
                Assert.Null(ScriptEngine.SyntaxError(code));
                var error = engine.Run(code, ctx, TestContext.Current.CancellationToken);
                Assert.True(error is null, $"{snippet.Label} ({stage}): {error}");
            }
    }

    [Fact]
    public async Task Errors_name_the_line_and_the_step()
    {
        var (runtime, _) = await Run(post: "const a = 1;\n\nmissing.call();");
        Assert.Equal("Post-response script of 'Get user': Line 3: missing is not defined", runtime.Error);
        Assert.Equal(new ScriptErrorLocation(runtime.Request.Id, ScriptStage.PostResponse, 0, 3, 1), runtime.ScriptError);

        var (assertion, _) = await Run(post: "// check\npf.response.to.have.status(500);");
        Assert.Equal(2, assertion.ScriptError!.Line); // thrown inside the API: the script line that called it
        Assert.Contains("Line 2: expected response to have status 500 but got 200", assertion.Error);

        var (syntax, handler) = await Run(pre: "const x = {\n  a: 1,\n  b: \n};");
        Assert.Equal(0, handler.Sent);
        Assert.Equal(ScriptStage.PreRequest, syntax.ScriptError!.Stage);
        Assert.Equal(4, syntax.ScriptError.Line);
        Assert.StartsWith("Pre-request script of 'Get user': Line 4: Unexpected token", syntax.Error);

        Assert.Null(ScriptEngine.SyntaxError("const a = 1;\npf.test('x', () => {});"));
        Assert.Equal((2, 14), ScriptEngine.SyntaxError("const a = 1;\nconst b = a +;") is var (line, col, _) ? (line, col) : default);
    }
}
