using System.Net;
using System.Text;
using System.Text.Json;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>pf.request transforms, pf.sendRequest options, response transforms, pf.visualizer and the request as sent.</summary>
public sealed class ScriptTransformTests
{
    /// <summary>Records each request with its body text; answers with <paramref name="respond"/> or a small JSON body.</summary>
    sealed class Recorder(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? respond = null) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Message, string? Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request, request.Content is null ? null : await request.Content.ReadAsStringAsync(ct).ConfigureAwait(false)));
            return respond is null ? Json("""{"id":7}""") : await respond(request, ct).ConfigureAwait(false);
        }
    }

    static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static ScriptContext Ctx(RequestItem request, ResponseData? response = null) => new(new VariableContext(), request) { Response = response };

    static string Run(string script, ScriptContext ctx, Recorder? handler = null)
    {
        Assert.Null(new ScriptEngine(new HttpEngine(new CookieContainer(), handler ?? new Recorder())).Run(script, ctx, Ct));
        return string.Join("\n", ctx.Console);
    }

    static string Saved(RequestItem r) => JsonSerializer.Serialize(r, WorkspaceStore.Json);

    [Fact]
    public void Reading_every_part_of_an_untouched_request_changes_nothing()
    {
        var folder = new Folder { Name = "F", Auth = { Type = AuthType.Bearer, Values = { ["token"] = "{{tok}}" } } };
        var req = new RequestItem
        {
            Parent = folder,
            Method = "patch",
            Url = "{{base}}/x?a=1&b&c={{v}}#frag",
            DisabledParams = [new() { Key = "off", Value = "1", Enabled = false, Index = 1 }],
            Headers = [new() { Key = "X-A", Value = "1", Description = "doc" }, new() { Key = "X-B", Value = "2", Enabled = false }],
            Body = new()
            {
                Mode = BodyMode.FormData, Raw = "leftover", GraphQLVariables = """{ "id": 1 }""", ContentType = "text/plain", FilePath = "x.bin",
                Form =
                [
                    new() { Key = "a", Value = "1", Description = "d" },
                    new() { Key = "f", Value = "/tmp/f.png", IsFile = true, ContentType = "image/png" },
                    new() { Key = "off", Value = "2", Enabled = false },
                ],
            },
        };
        var before = Saved(req);

        var log = Run("""
            const r = pf.request;
            console.log(String(r.url), r.url.query.get('a'), r.url.getQueryString(), r.method, r.headers.get('x-a'));
            console.log(r.body.mode, r.body.formdata.count(), r.body.urlencoded.get('a'), r.body.raw, r.body.graphql.variables);
            console.log(r.auth.type, r.auth.bearer.get('token'), JSON.stringify(r.auth));
            """, Ctx(req));

        Assert.Equal(before, Saved(req));
        Assert.Equal(AuthType.Inherit, req.Auth.Type); // read through the folder, not copied onto the request
        Assert.Equal("""
            {{base}}/x?a=1&b&c={{v}}#frag 1 a=1&b&c={{v}} patch 1
            formdata 2 1 leftover { "id": 1 }
            bearer {{tok}} {"type":"bearer","bearer":[{"key":"token","value":"{{tok}}","enabled":true,"isFile":false}]}
            """.ReplaceLineEndings("\n"), log);

        var none = new RequestItem { Body = { Mode = BodyMode.None, Raw = "kept" } };
        Run("pf.request.body.raw;", Ctx(none));
        Assert.Equal(BodyMode.None, none.Body.Mode); // a leftover raw text no longer flips the mode
    }

    [Fact]
    public void Query_edits_rewrite_the_url_and_keep_variables()
    {
        var req = new RequestItem { Url = "{{base}}/items?page=1&sort=asc#top" };

        var log = Run("""
            const q = pf.request.url.query;
            q.upsert({ key: 'page', value: 2 });
            q.remove('sort');
            q.add({ key: 'filter', value: '{{f}} a&b' });
            q.add('flag');
            q.add({ key: 'skip', value: '1', disabled: true });
            console.log(q.has('page'), q.has('sort'), JSON.stringify(q.toObject()), pf.request.url.includes('page=2'));
            """, Ctx(req));

        Assert.Equal("{{base}}/items?page=2&filter={{f}}%20a%26b&flag#top", req.Url);
        Assert.Equal("""true false {"page":"2","filter":"{{f}} a&b","flag":null} true""", log);

        req.Url = "http://old/x";
        Run("""
            pf.request.url = 'http://a/b?x=1';
            pf.request.url.query.add({ key: 'y', value: '2' });
            pf.request.url.update(pf.request.url.toString() + '&z=3');
            """, Ctx(req));
        Assert.Equal("http://a/b?x=1&y=2&z=3", req.Url);
    }

    [Fact]
    public void Body_modes_map_onto_the_model_and_keep_file_parts()
    {
        var req = new RequestItem
        {
            Body = { Mode = BodyMode.FormData, Form = [new() { Key = "a", Value = "1" }, new() { Key = "f", Value = "/tmp/f.png", IsFile = true }] },
        };
        Run("""
            const fd = pf.request.body.formdata;
            fd.upsert({ key: 'a', value: 'z' });
            fd.add({ key: 'n', value: 1 });
            """, Ctx(req));
        Assert.Equal([("a", "z", false), ("f", "/tmp/f.png", true), ("n", "1", false)], req.Body.Form.Select(f => (f.Key, f.Value, f.IsFile)));

        Run("pf.request.body.update({ mode: 'urlencoded', urlencoded: [{ key: 'u', value: 'v' }, 'k: w'] });", Ctx(req));
        Assert.Equal(BodyMode.FormUrlEncoded, req.Body.Mode);
        Assert.Equal([("u", "v"), ("k", "w")], req.Body.Form.Select(f => (f.Key, f.Value)));

        Run("pf.request.body.graphql = { query: '{ me }', variables: { id: 1 } };", Ctx(req));
        Assert.Equal((BodyMode.GraphQL, "{ me }", """{"id":1}"""), (req.Body.Mode, req.Body.Raw, req.Body.GraphQLVariables));

        var json = new RequestItem { Body = { Mode = BodyMode.Json, Raw = "{}" } };
        Run("pf.request.body.update(JSON.stringify({ a: 1 }));", Ctx(json));
        Assert.Equal((BodyMode.Json, """{"a":1}"""), (json.Body.Mode, json.Body.Raw)); // a string update keeps JSON as JSON

        var empty = new RequestItem();
        Run("pf.request.body.raw = { a: 2 };", Ctx(empty));
        Assert.Equal((BodyMode.Raw, """{"a":2}"""), (empty.Body.Mode, empty.Body.Raw));
    }

    [Fact]
    public async Task Auth_is_read_and_set_in_postman_shape()
    {
        var req = new RequestItem();
        Run("pf.request.auth.update([{ key: 'token', value: 'abc' }], 'bearer');", Ctx(req));
        Assert.Equal((AuthType.Bearer, "abc"), (req.Auth.Type, req.Auth.Get(AuthKeys.Token)));

        Run("pf.request.auth.use('basic', { username: 'u', password: 'p' });", Ctx(req));
        Assert.Equal((AuthType.Basic, "u", "p"), (req.Auth.Type, req.Auth.Get(AuthKeys.Username), req.Auth.Get(AuthKeys.Password)));

        Run("pf.request.auth.use('apikey', [{ key: 'key', value: 'X-Key' }, { key: 'value', value: 'k1' }, { key: 'in', value: 'query' }]);", Ctx(req));
        Assert.Equal((AuthType.ApiKey, "X-Key", "k1", "query"), (req.Auth.Type, req.Auth.Get(AuthKeys.Key), req.Auth.Get(AuthKeys.Value), req.Auth.Get(AuthKeys.In)));

        Run("pf.request.auth.type = 'noauth';", Ctx(req));
        Assert.Equal(AuthType.None, req.Auth.Type);
        Assert.Empty(req.Auth.Values);

        var handler = new Recorder();
        var sent = new RequestItem { Url = "http://api.test/x", Scripts = { PreRequest = "pf.request.auth.use('bearer', { token: '{{tok}}' });" } };
        var vars = new VariableContext { Environment = { ["tok"] = "t1" } };
        Assert.Null((await new RequestRunner(new HttpEngine(new CookieContainer(), handler)).RunAsync(sent, vars, Ct)).Error);
        Assert.Equal("Bearer t1", Assert.Single(handler.Seen).Message.Headers.Authorization!.ToString());
    }

    [Fact]
    public void SendRequest_takes_postman_bodies_auth_and_a_timeout_and_returns_a_promise()
    {
        var handler = new Recorder(async (r, ct) =>
        {
            if (r.RequestUri!.AbsolutePath == "/slow") await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            return Json("""{"ok":true}""");
        });
        var ctx = Ctx(new RequestItem());

        var log = Run("""
            pf.sendRequest({ url: 'http://api.test/form', method: 'POST', auth: { type: 'bearer', bearer: [{ key: 'token', value: 't' }] },
              body: { mode: 'urlencoded', urlencoded: [{ key: 'a', value: '1' }, { key: 'b', value: 'x y' }, { key: 'c', value: '3', disabled: true }] } });
            pf.sendRequest({ url: 'http://api.test/gql', auth: { type: 'basic', basic: { username: 'u', password: 'p' } },
              body: { mode: 'graphql', graphql: { query: '{ me }', variables: { id: 1 } } } });
            pf.sendRequest({ url: 'http://api.test/raw', method: 'PUT', body: { mode: 'raw', raw: { a: 1 }, options: { raw: { language: 'json' } } } });
            pf.sendRequest({ url: 'http://api.test/mp', method: 'POST', body: { mode: 'formdata', formdata: [{ key: 'k', value: 'v' }] } });
            pf.sendRequest({ url: 'http://api.test/slow', timeout: 50 }, err => console.log(err.message));
            pf.sendRequest('http://api.test/p').then(res => console.log('then', res.code, res.json().ok));
            pf.sendRequest({ url: 'http://api.test/slow', timeout: 50 }).catch(e => console.log('catch', e.message));
            try { pf.sendRequest({ url: 'http://api.test/f', body: { mode: 'formdata', formdata: [{ key: 'f', type: 'file', src: '/etc/passwd' }] } }); }
            catch (e) { console.log(e.message); }
            console.log('sync end');
            """, ctx, handler);

        (HttpRequestMessage Message, string? Body) Seen(string path) => handler.Seen.First(s => s.Message.RequestUri!.AbsolutePath == path);
        var form = Seen("/form");
        Assert.Equal("a=1&b=x+y", form.Body);
        Assert.Equal("application/x-www-form-urlencoded", form.Message.Content!.Headers.ContentType!.MediaType);
        Assert.Equal("Bearer t", form.Message.Headers.Authorization!.ToString());
        Assert.Equal("""{"query":"{ me }","variables":{"id":1}}""", Seen("/gql").Body);
        Assert.Equal("Basic " + Convert.ToBase64String("u:p"u8.ToArray()), Seen("/gql").Message.Headers.Authorization!.ToString());
        Assert.Equal(("""{"a":1}""", "application/json"), (Seen("/raw").Body, Seen("/raw").Message.Content!.Headers.ContentType!.MediaType));
        Assert.Contains("name=k", Seen("/mp").Body);
        Assert.DoesNotContain(handler.Seen, s => s.Message.RequestUri!.AbsolutePath == "/f");
        // Promise callbacks run after the script body, before the run ends.
        Assert.Equal("""
            pf.sendRequest timed out after 50 ms.
            pf.sendRequest: file '/etc/passwd' can't be read here: scripts upload files only from a workspace open in the app
            sync end
            then 200 true
            catch pf.sendRequest timed out after 50 ms.
            """.ReplaceLineEndings("\n"), log);
    }

    [Fact]
    public async Task Post_response_scripts_transform_the_response_and_keep_the_original()
    {
        var handler = new Recorder((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"id":7}""", Encoding.UTF8, "application/json") { Headers = { ContentLength = 8 } },
            Headers = { { "X-Old", "1" } },
        }));
        var col = new Folder
        {
            Name = "C",
            Scripts =
            {
                Test = """
                    pf.response.setBody({ wrapped: pf.response.json() });
                    pf.response.headers.upsert({ key: 'Content-Type', value: 'application/vnd.x+json' });
                    pf.response.headers.add({ key: 'X-New', value: '1' });
                    pf.response.headers.remove('x-old');
                    pf.response.setStatus(201);
                    console.log(pf.response.code, pf.response.status, pf.response.text(), pf.response.headers.has('X-Old'));
                    """,
            },
        };
        var req = new RequestItem
        {
            Name = "R", Parent = col, Url = "http://api.test/x",
            Scripts =
            {
                Test = """
                    pf.test('sees the change', () => pf.expect(pf.response.json().wrapped.id).to.equal(7));
                    pf.test('status', () => pf.response.to.have.status(201));
                    pf.visualizer.set('<p>{{code}}</p>', { code: pf.response.code });
                    """,
            },
        };

        var result = await new RequestRunner(new HttpEngine(new CookieContainer(), handler)).RunAsync(req, new VariableContext(), Ct);

        Assert.Null(result.Error);
        Assert.All(result.Tests, t => Assert.True(t.Passed, t.Error));
        Assert.Equal("""201 Created {"wrapped":{"id":7}} false""", Assert.Single(result.Console));
        var res = result.Response!;
        Assert.Equal((201, "Created", """{"wrapped":{"id":7}}""", "application/vnd.x+json"), (res.StatusCode, res.ReasonPhrase, res.BodyText, res.ContentType));
        Assert.Contains(res.Headers, h => h.Key == "X-New");
        Assert.DoesNotContain(res.Headers, h => h.Key == "X-Old");
        Assert.Equal(res.Body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), res.Headers.Single(h => h.Key == "Content-Length").Value);
        var original = result.OriginalResponse!;
        Assert.Equal((200, """{"id":7}"""), (original.StatusCode, original.BodyText));
        Assert.Equal((original.Elapsed, original.RequestUrl, original.SentMethod), (res.Elapsed, res.RequestUrl, res.SentMethod));
        Assert.Equal("<p>201</p>", result.Visualizer);

        // Headers or status only: the received bytes stay as they are.
        byte[] binary = [0xFF, 0x00, 0xFE];
        var ctx = Ctx(new RequestItem(), new ResponseData(200, "OK", [], binary, TimeSpan.Zero, "application/octet-stream"));
        Run("pf.response.headers.add({ key: 'X', value: '1' }); pf.response.setStatus(404);", ctx);
        Assert.Same(binary, ctx.Response!.Body);
        Assert.Equal((404, "Not Found", (string?)null), (ctx.Response.StatusCode, ctx.Response.ReasonPhrase, ctx.Response.ContentType));
        Assert.Same(binary, ctx.OriginalResponse!.Body);

        var untouched = Ctx(new RequestItem(), new ResponseData(200, "OK", [], binary, TimeSpan.Zero, null));
        var response = untouched.Response;
        Run("pf.test('t', () => pf.expect(pf.response.code).to.equal(200)); pf.response.headers.get('x');", untouched);
        Assert.Same(response, untouched.Response);
        Assert.Null(untouched.OriginalResponse);
    }

    [Fact]
    public void Visualizer_renders_the_template_subset_with_escaping()
    {
        var ctx = Ctx(new RequestItem());
        Run("""
            pf.visualizer.set(`<h1>{{title}}</h1>{{{raw}}}{{&raw}}<ul>{{#each items}}<li>{{@index}}:{{this.name}}{{#if done}}!{{else}}?{{/if}}{{#each tags}}[{{@key}}={{this}}]{{/each}}({{../title}})</li>{{else}}none{{/each}}</ul>{{#unless hidden}}shown{{/unless}}{{! a comment }}{{#with user}}{{name}}{{/with}}{{missing.deep}}`,
              { title: '<A&B>', raw: '<b>x</b>', items: [{ name: '"n1"', done: true, tags: { k: 'v' } }, { name: 'n2', done: 0, tags: ['t'] }], hidden: false, user: { name: 'ann' } });
            """, ctx);
        Assert.Equal("<h1>&lt;A&amp;B&gt;</h1><b>x</b><b>x</b><ul><li>0:&quot;n1&quot;![k=v](&lt;A&amp;B&gt;)</li><li>1:n2?[0=t](&lt;A&amp;B&gt;)</li></ul>shownann",
            ctx.Visualizer);

        Run("pf.visualizer.set('{{#each items}}x{{else}}none{{/each}}', { items: [] }); pf.visualizer.set('{{v}}', { v: 'last' });", ctx);
        Assert.Equal("last", ctx.Visualizer); // the last call wins

        Run("pf.visualizer.clear();", ctx);
        Assert.Null(ctx.Visualizer);

        var error = new ScriptEngine(new HttpEngine(new CookieContainer(), new Recorder())).Run("pf.visualizer.set('{{#each a}}x');", ctx, Ct);
        Assert.Contains("unclosed {{#each}}", error);
    }

    [Fact]
    public async Task The_request_as_sent_is_recorded_and_a_scriptless_send_is_unchanged()
    {
        var handler = new Recorder();
        var engine = new HttpEngine(new CookieContainer(), handler);
        var req = new RequestItem
        {
            Url = "http://api.test/x", Method = "POST",
            Headers = [new() { Key = "X-A", Value = "{{a}}" }, new() { Key = "X-Off", Value = "1", Enabled = false }],
            Auth = { Type = AuthType.Bearer, Values = { ["token"] = "t" } },
            Body = { Mode = BodyMode.Json, Raw = """{"a":"{{a}}"}""" },
        };
        var vars = new VariableContext { Environment = { ["a"] = "1" } };
        var before = Saved(req);

        var result = await new RequestRunner(engine).RunAsync(req, vars, Ct);

        Assert.Null(result.Error);
        Assert.Equal(before, Saved(req));
        Assert.Null(result.OriginalResponse);
        Assert.Null(result.Visualizer);
        var res = result.Response!;
        Assert.Equal(("POST", """{"a":"1"}"""), (res.SentMethod, res.SentBody));
        Assert.Equal([("X-A", "1"), ("Authorization", "Bearer t"), ("User-Agent", HttpEngine.DefaultUserAgent), ("Content-Type", "application/json; charset=utf-8")],
            res.SentHeaders!.Where(h => h.Key != "Content-Length").Select(h => (h.Key, h.Value)));

        async Task<string?> SentBody(RequestBody body) => (await engine.SendAsync(new RequestItem { Url = "http://api.test/x", Method = "POST", Body = body }, vars, Ct)).SentBody;
        Assert.Equal("a=1&b=x+y", await SentBody(new() { Mode = BodyMode.FormUrlEncoded, Form = [new() { Key = "a", Value = "{{a}}" }, new() { Key = "b", Value = "x y" }] }));
        Assert.Equal("multipart/form-data, 2 parts", await SentBody(new() { Mode = BodyMode.FormData, Form = [new() { Key = "a", Value = "1" }, new() { Key = "b", Value = "2" }] }));
        Assert.Null(await SentBody(new() { Mode = BodyMode.Raw, Raw = new string('x', HttpEngine.MaxSentBody + 1) }));
        Assert.Null(await SentBody(new()));
        Assert.Equal("GET", (await engine.SendAsync(new RequestItem { Url = "http://api.test/x" }, vars, Ct)).SentMethod);
    }

    [Fact]
    public async Task Secret_prompt_answers_are_masked_in_the_request_as_sent()
    {
        var handler = new Recorder();
        var runner = new RequestRunner(new HttpEngine(new CookieContainer(), handler))
        {
            Prompt = (_, _, _) => Task.FromResult<IReadOnlyDictionary<string, string>?>(new Dictionary<string, string> { ["Pw"] = "hunter 2" }),
        };
        var req = new RequestItem
        {
            Url = "http://api.test/login", Method = "POST",
            Headers = [new() { Key = "X-Pw", Value = """{{$prompt "Pw" secret}}""" }],
            Auth = { Type = AuthType.Basic, Values = { ["username"] = "ann", ["password"] = """{{$prompt "Pw" secret}}""" } },
            Body = { Mode = BodyMode.FormUrlEncoded, Form = [new() { Key = "pw", Value = """{{$prompt "Pw" secret}}""" }] },
            Scripts = { Test = """pf.visualizer.set('{{p}}', { p: pf.variables.replaceIn('{{$prompt "Pw" secret}}') }); pf.response.setStatus(500);""" },
        };

        var result = await runner.RunAsync(req, new VariableContext(), Ct);

        Assert.Null(result.Error);
        Assert.Equal("pw=hunter+2", Assert.Single(handler.Seen).Body); // sent in clear
        foreach (var r in new[] { result.Response!, result.OriginalResponse! })
        {
            Assert.Equal("pw=" + Prompts.Mask, r.SentBody);
            Assert.Equal(Prompts.Mask, r.SentHeaders!.Single(h => h.Key == "X-Pw").Value);
            Assert.Equal("Basic " + Prompts.Mask, r.SentHeaders!.Single(h => h.Key == "Authorization").Value);
        }
        Assert.Equal(Prompts.Mask, result.Visualizer);
    }
}
