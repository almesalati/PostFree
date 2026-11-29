using System.Diagnostics;
using System.Text;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;

namespace PostFree.Core.Tests;

public sealed class ScriptCompletionsTests
{
    static readonly ResponseData Response = new(200, "OK", [new("Content-Type", "application/json"), new("X-Rate", "5")],
        Encoding.UTF8.GetBytes("""{"data":{"token":"t","items":[{"id":1}]},"content-type":"x"}"""), TimeSpan.Zero, "application/json");

    static CompletionContext Ctx(ScriptStage stage)
    {
        var vars = new VariableContext();
        vars.Environment["token"] = "1";
        vars.Environment["baseUrl"] = "2";
        vars.Collection["pageSize"] = "3";
        vars.Globals["tenant"] = "4";
        return CompletionContext.For(stage, vars, stage == ScriptStage.PostResponse ? Response : null);
    }

    /// <summary>Completes at the end of <paramref name="script"/>, or at "|" when it has one.</summary>
    static CompletionResult At(string script, ScriptStage stage = ScriptStage.PostResponse)
    {
        var caret = script.IndexOf('|');
        if (caret < 0) caret = script.Length;
        else script = script.Remove(caret, 1);
        return ScriptCompletions.Complete(script, caret, Ctx(stage));
    }

    static string[] Labels(CompletionResult r) => [.. r.Items.Select(i => i.Label)];

    [Fact]
    public void Require_offers_library_modules_and_bundled_libraries()
    {
        var ctx = new CompletionContext { Modules = ["scripts/auth/login", "scripts/auth/my.tokens", "scripts/util"] };
        CompletionResult Require(string script) => ScriptCompletions.Complete(script, script.Length, ctx);

        var all = Labels(Require("const a = require('"));
        Assert.Equal(["scripts/auth/login", "scripts/auth/my.tokens", "scripts/util"], all[..3]); // the library first, dots kept
        Assert.Contains("lodash", all);
        Assert.Equal("scripts/auth/my.tokens", Require("require(\"scripts/auth/my").Items[0].Label);
        var item = Require("require('scripts/ut").Items[0];
        Assert.Equal(("scripts/util", "scripts/util"), (item.Label, item.Insert));
        Assert.Empty(Require("x.require('").Items); // only the global require
        Assert.Empty(Require("required('").Items);
    }

    [Fact]
    public void Inventory_values_are_a_submenu_one_level_per_dot()
    {
        var vars = new VariableContext();
        vars.Globals["tenant"] = "4";
        foreach (var field in new[] { "ip", "mac", "url" }) vars.Globals[$"infra.core-switch.{field}"] = "x";
        vars.Globals["infra.web.url"] = "y";
        var ctx = CompletionContext.For(ScriptStage.PreRequest, vars);
        CompletionResult Complete(string s) => ScriptCompletions.Complete(s, s.Length, ctx);

        var top = Complete("pf.globals.get(\"");
        Assert.Equal(["infra.", "tenant"], Labels(top).Order());
        Assert.True(top.Items.Single(i => i.Label == "infra.").Reopens);
        Assert.Equal(["infra.core-switch.", "infra.web."], Labels(Complete("pf.globals.get(\"infra.")).Order());
        Assert.Equal(["infra.core-switch.ip", "infra.core-switch.mac", "infra.core-switch.url"], Labels(Complete("pf.globals.get(\"infra.core-switch.")).Order());
        Assert.Equal("infra.web.url}}", Complete("const u = \"{{infra.web.").Items.Single(i => i.Label == "infra.web.url").Insert);
        Assert.Contains("infra.", Labels(Complete("const u = \"{{")));
        Assert.DoesNotContain("infra.web.url", Labels(Complete("const u = \"{{")));
    }

    [Fact]
    public void Variable_completion_in_any_field_continues_an_open_brace_or_inserts_a_new_one()
    {
        var ctx = Ctx(ScriptStage.PreRequest);
        var inside = ScriptCompletions.CompleteVariable("https://{{bas/users", "https://{{bas".Length, ctx);
        Assert.Equal("https://{{".Length, inside.Start);
        Assert.Equal("baseUrl}}", inside.Items[0].Insert);
        var closed = ScriptCompletions.CompleteVariable("{{to}}", 4, ctx);
        Assert.Equal("token", closed.Items[0].Insert); // the closing braces are already there

        var fresh = ScriptCompletions.CompleteVariable("Bearer ", 7, ctx);
        Assert.Equal(7, fresh.Start);
        var token = fresh.Items.Single(i => i.Label == "token");
        Assert.Equal(("{{token}}", "{{token}}".Length), (token.Insert, token.Caret));
        Assert.Contains(fresh.Items, i => i.Label.StartsWith('$')); // fake data
        Assert.Equal(5, ScriptCompletions.CompleteVariable("{{a b", 5, ctx).Start); // a space ends the name: a new one at the caret
    }

    [Fact]
    public void Libraries_and_pm_crypto_are_offered()
    {
        var globals = Labels(At("", ScriptStage.PreRequest));
        Assert.Contains("CryptoJS", globals);
        Assert.Contains("_", globals);
        Assert.Contains("require", globals);
        Assert.Contains("crypto", Labels(At("pf.", ScriptStage.PreRequest)));
        Assert.Equal(["decode", "sign", "verify"], Labels(At("pf.crypto.jwt.")).Order());
        Assert.Contains("HmacSHA256", Labels(At("CryptoJS.")));
        Assert.Contains("Base64", Labels(At("CryptoJS.enc.")));
        Assert.Contains("parse", Labels(At("CryptoJS.enc.Utf8.")));
        Assert.Contains("toString", Labels(At("CryptoJS.HmacSHA256(msg, key).")));
        Assert.Contains("salt", Labels(At("CryptoJS.AES.encrypt(text, 'p').")));
        Assert.Contains("groupBy", Labels(At("_.")));
        Assert.Contains("formatJson", Labels(At("pf.tools.")));
        Assert.Equal("data-json-yaml", At("pf.tools.run('data-json-y").Items[0].Label); // tool ids in run / result / options
        Assert.DoesNotContain("sec-tls-inspect", Labels(At("pf.tools.run('")));     // network tools don't run in scripts
    }

    [Fact]
    public void Response_test_and_expect_are_offered_only_after_the_response()
    {
        var pre = Labels(At("pf.", ScriptStage.PreRequest));
        Assert.DoesNotContain("response", pre);
        Assert.DoesNotContain("test", pre);
        Assert.DoesNotContain("expect", pre);
        Assert.Equal("request", pre[0]); // request mutation is what pre-request scripts are for
        Assert.Empty(At("pf.response.", ScriptStage.PreRequest).Items);

        var post = Labels(At("pf."));
        Assert.Contains("response", post);
        Assert.Contains("test", post);
        Assert.Contains("expect", post);
        Assert.Contains("ok", Labels(At("pf.response.to.be.")));
        Assert.Contains("equal", Labels(At("pf.expect(pf.response.code).to.")));
        Assert.Contains("upsert", Labels(At("pf.request.headers.", ScriptStage.PreRequest)));
        Assert.Contains("upsert", Labels(At("pf.response.headers."))); // post-response scripts may change the response
        Assert.Contains("setBody", Labels(At("pf.response.")));
        Assert.Equal(["clear", "set"], Labels(At("pf.visualizer.")).Order());
        Assert.DoesNotContain("visualizer", pre);
        Assert.Contains("upsert", Labels(At("pf.request.url.query.", ScriptStage.PreRequest)));
        Assert.Contains("formdata", Labels(At("pf.request.body.", ScriptStage.PreRequest)));
        Assert.Contains("use", Labels(At("pf.request.auth.", ScriptStage.PreRequest)));
        Assert.Contains("get", Labels(At("pf.request.auth.bearer.", ScriptStage.PreRequest)));
    }

    [Fact]
    public void Variable_names_of_the_matching_scope_inside_get_set_and_braces()
    {
        var r = At("""pf.environment.get("to""");
        Assert.Equal("token", r.Items[0].Label);
        Assert.Equal("pf.environment.get(\"".Length, r.Start);
        Assert.DoesNotContain("pageSize", Labels(r));

        Assert.Equal(["baseUrl", "token"], Labels(At("pf.environment.set('")));
        Assert.Equal(["pageSize"], Labels(At("pf.collectionVariables.unset(\"")));
        Assert.Contains("tenant", Labels(At("pf.variables.get(\"")));
        Assert.Equal("X-Rate", At("pf.response.headers.get(\"X-").Items[0].Label);

        var braces = At("""pf.sendRequest("{{ba|/x")""");
        Assert.Equal("baseUrl", braces.Items[0].Label);
        Assert.Equal("baseUrl}}", braces.Items[0].Insert);
        Assert.Equal("baseUrl", At("""const u = "{{ba|}}/x";""").Items[0].Insert);
    }

    [Fact]
    public void Nothing_in_comments_or_unrelated_strings()
    {
        Assert.Empty(At("""console.log("a.""").Items);
        Assert.Empty(At("// pf.").Items);
        Assert.Empty(At("/* pf.").Items);
        Assert.Empty(At("pf.environment.get(\"a\", \"").Items); // second argument
        Assert.NotEmpty(At("/* x */ pf.").Items);
        Assert.NotEmpty(At("// pf.\npf.").Items);
        Assert.NotEmpty(At("const s = 'a.b'; pf.").Items);
    }

    [Fact]
    public void Json_body_paths_through_the_response_and_aliases()
    {
        Assert.Equal(["data"], Labels(At("pf.response.json().")));
        Assert.Equal(["token", "items"], Labels(At("const json = pf.response.json();\npf.expect(json.data.")));
        Assert.Equal(["id"], Labels(At("pf.response.json().data.items[0].")));
        Assert.Equal(["id"], Labels(At("pf.response.json()['data'].items[3].")));
    }

    [Fact]
    public void Methods_snippets_and_ranking()
    {
        var get = At("pf.environment.g").Items[0];
        Assert.Equal(("get", "get()", 4), (get.Label, get.Insert, get.Caret));
        Assert.Equal("toObject()", At("pf.environment.toO").Items[0].Insert[..10]);
        Assert.Equal("get", At("pf.environment.g|(\"x\")").Items[0].Insert); // a call already follows

        Assert.Equal("collectionVariables", At("pf.cv").Items[0].Label); // fuzzy after no prefix match
        Assert.Equal("environment", At("pf.env").Items[0].Label);

        var snippet = At("if (x) {\n    test|").Items.Single(i => i.Label == "test status is 200");
        Assert.Equal(CompletionKind.Snippet, snippet.Kind);
        Assert.Contains("\n        pf.response.to.have.status(200);\n    });", snippet.Insert);
        Assert.Equal(snippet.Insert.Length, snippet.Caret);
        Assert.DoesNotContain("test status is 200", Labels(At("", ScriptStage.PreRequest)));

        var recent = CompletionContext.For(ScriptStage.PostResponse, null, recent: ["has"]);
        Assert.Equal("has", ScriptCompletions.Complete("pf.globals.", 11, recent).Items[0].Label);
    }

    [Fact]
    public void Completes_a_long_script_quickly()
    {
        var script = string.Concat(Enumerable.Repeat("pf.test(\"a\", () => { pf.expect(pf.response.json().data).to.have.property('x'); }); // c\n", 2000))
            + "const json = pf.response.json();\njson.data.";
        var ctx = Ctx(ScriptStage.PostResponse);
        ScriptCompletions.Complete(script, script.Length, ctx);
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 10; i++) Assert.NotEmpty(ScriptCompletions.Complete(script, script.Length, ctx).Items);
        Assert.True(sw.Elapsed.TotalMilliseconds / 10 < 20, $"{sw.Elapsed.TotalMilliseconds / 10:0.0} ms per completion");
    }

    [Fact]
    public void Names_declared_in_the_script_are_offered()
    {
        const string script = """
            const json = pf.response.json();
            let { data: payload, items = [], ...rest } = json;
            var [first, second] = items;
            function check(status, body = {}) { return status; }
            class Client {}
            try { x(); } catch (err) { }
            pf.sendRequest(req, (error, res) => { const inner = 1; });
            items.forEach(item => item);
            // const commented = 1;
            const s = "let quoted = 1";
            for (const entry of items) {}

            """;
        var names = Labels(At(script + "|"));
        string[] declared = ["json", "payload", "items", "rest", "first", "second", "check", "status", "body", "Client", "err", "error", "res", "inner", "item", "s", "entry"];
        Assert.Equal(declared, names[..declared.Length]); // declared names first on Ctrl+Space, in order
        Assert.DoesNotContain("data", names); // a renamed key binds its new name
        Assert.DoesNotContain("commented", names);
        Assert.DoesNotContain("quoted", names);
        Assert.Contains("pf", names); // the globals still follow

        Assert.Equal("payload", At(script + "pay").Items[0].Label);
        Assert.Equal(CompletionKind.Local, At(script + "pay").Items[0].Kind);
        Assert.DoesNotContain("later", Labels(At("const a = |;" + Environment.NewLine + "const later = 1;"))); // only what's declared above the caret
    }
}
