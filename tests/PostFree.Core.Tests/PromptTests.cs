using System.Net;
using System.Text;
using PostFree.Core.CodeGen;
using PostFree.Core.Http;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Scripting;

namespace PostFree.Core.Tests;

public sealed class PromptTests
{
    sealed class Echo : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
        }
    }

    static PromptHandler Answer(Dictionary<string, string>? answers, List<IReadOnlyList<PromptField>>? asked = null) => (_, fields, _) =>
    {
        asked?.Add(fields);
        return Task.FromResult<IReadOnlyDictionary<string, string>?>(answers);
    };

    [Fact]
    public void Parse_reads_label_default_and_flags()
    {
        Assert.Equal(new PromptField("One-time code", "12 34", true, true),
            Prompts.Parse("""$prompt "One-time code" default="12 34" secret remember"""));
        Assert.Equal(new PromptField("user", "ann", false, false), Prompts.Parse("$prompt 'user' default=ann"));
        Assert.Equal(new PromptField("secret", null, false, false), Prompts.Parse("""$prompt "secret" """)); // quoted: a label, not the flag
        Assert.Equal(Prompts.DefaultLabel, Prompts.Parse("$prompt")!.Label);
        Assert.Null(Prompts.Parse("$promptly"));
        Assert.Null(Prompts.Parse("$randomInt 1 2"));

        var found = Prompts.Find("""{{$prompt "OTP" secret}}/{{ $prompt "User" }}?again={{$prompt "OTP" default=x}}&{{other}}""");
        Assert.Equal([new("OTP", null, true, false), new("User", null, false, false)], found); // first occurrence wins
    }

    [Fact]
    public void Find_scans_every_field_the_request_sends()
    {
        static string P(string label) => "{{$prompt \"" + label + "\"}}";
        var col = new Folder { Name = "C", Auth = { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = P("token") } } };
        var folder = new Folder { Name = "F", Parent = col };
        var http = new RequestItem
        {
            Parent = folder,
            Url = "https://x/" + P("url"),
            Headers = [new() { Key = P("hk"), Value = P("hv") }, new() { Key = "Off", Value = P("disabled"), Enabled = false }],
            Body = new()
            {
                Mode = BodyMode.FormData, Raw = P("unused raw"),
                Form = [new() { Key = "f", Value = P("fv"), ContentType = P("fct") }, new() { Key = "file", Value = P("path"), IsFile = true }],
            },
        };
        Assert.Equal(["url", "hk", "hv", "token", "fv", "fct", "path"], Prompts.Find(http).Select(f => f.Label));

        http.Body = new() { Mode = BodyMode.Binary, FilePath = P("bin") };
        http.Auth = new() { Type = AuthType.ApiKey, Values = { [AuthKeys.Key] = "k", [AuthKeys.Value] = P("apikey") } };
        Assert.Equal(["url", "hk", "hv", "apikey", "bin"], Prompts.Find(http).Select(f => f.Label));

        http.Kind = RequestKind.GraphQL;
        http.Body = new() { Raw = P("query"), GraphQLVariables = P("variables") };
        Assert.Equal(["url", "hk", "hv", "apikey", "query", "variables"], Prompts.Find(http).Select(f => f.Label));

        var ws = new RequestItem { Kind = RequestKind.WebSocket, Url = P("wsurl"), WebSocket = new() { Subprotocols = [P("proto")], Messages = [P("msg")] } };
        Assert.Equal(["wsurl", "proto", "msg"], Prompts.Find(ws).Select(f => f.Label));

        var grpc = new RequestItem
        {
            Kind = RequestKind.Grpc, Url = P("addr"), Headers = [new() { Key = "md", Value = P("meta") }],
            Grpc = new() { Service = "s", Method = "m", Message = P("message") },
        };
        Assert.Equal(["addr", "meta", "message"], Prompts.Find(grpc).Select(f => f.Label));

        var mqtt = new RequestItem
        {
            Kind = RequestKind.Mqtt, Url = P("broker"), Auth = new() { Type = AuthType.Basic, Values = { [AuthKeys.Password] = P("pw") } },
            Mqtt = new()
            {
                ClientId = P("id"), Subscriptions = [new() { Topic = P("sub") }, new() { Topic = P("off"), Enabled = false }],
                Will = new() { Topic = P("will"), UserProperties = [new() { Key = "k", Value = P("wp") }] },
                Publish = new() { Topic = P("pub"), Payload = P("payload") }, // asked when published, not on connect
            },
        };
        Assert.Equal(["broker", "pw", "id", "sub", "will", "wp"], Prompts.Find(mqtt).Select(f => f.Label));
        Assert.Equal(["pub", "payload"], Prompts.Find(mqtt.Mqtt.Publish).Select(f => f.Label));

        Assert.Empty(Prompts.Find(new RequestItem { Url = "https://x/{{a}}", Body = { Mode = BodyMode.Json, Raw = "{\"a\": 1}" } }));
    }

    [Fact]
    public void Find_with_vars_sees_prompts_in_variable_values_and_skips_answered_ones()
    {
        var vars = new VariableContext { Environment = { ["otp"] = """{{$prompt "Code" secret}}""" } };
        var req = new RequestItem { Url = """https://x/{{otp}}?u={{$prompt "User"}}""" };
        Assert.Equal(["Code", "User"], Prompts.Find(req, vars).Select(f => f.Label));
        vars.Prompts["User"] = "ann";
        Assert.Equal(["Code"], Prompts.Find(req, vars).Select(f => f.Label));
    }

    [Fact]
    public void Resolve_uses_answers_and_leaves_unanswered_prompts_literal()
    {
        var vars = new VariableContext();
        const string text = """code={{$prompt "OTP" secret}}""";
        Assert.Equal(text, vars.Resolve(text));
        vars.Prompts["OTP"] = "4242";
        Assert.Equal("code=4242", vars.Resolve(text));

        Assert.NotNull(FakeData.Find("$prompt \"OTP\""));
        Assert.Null(FakeData.Generate("$prompt \"OTP\""));
        Assert.Contains("Asks for a value when sent: OTP", FakeData.Describe("""{{$prompt "OTP"}}"""));
        Assert.Contains(Prompts.Name, VariableContext.DynamicNames);
    }

    [Fact]
    public async Task Runner_asks_once_per_send_and_clears_answers()
    {
        var echo = new Echo();
        var asked = new List<IReadOnlyList<PromptField>>();
        var runner = new RequestRunner(new HttpEngine(new CookieContainer(), echo)) { Prompt = Answer(new() { ["OTP"] = "4242" }, asked) };
        var req = new RequestItem
        {
            Name = "Login",
            Url = """https://api.test/login?otp={{$prompt "OTP"}}&who={{$prompt "Who" default=ann}}""",
            Scripts = { PreRequest = "pf.variables.set('seen', 'yes');" },
        };
        var vars = new VariableContext();
        var ct = TestContext.Current.CancellationToken;

        var r = await runner.RunAsync(req, vars, ct);
        Assert.Null(r.Error);
        Assert.Equal("https://api.test/login?otp=4242&who=ann", Assert.Single(echo.Urls));
        Assert.Equal(["OTP", "Who"], Assert.Single(asked).Select(f => f.Label));
        Assert.Empty(vars.Prompts);

        await runner.RunAsync(req, vars, ct);
        Assert.Equal(2, asked.Count); // asked again on the next send

        runner.Prompt = Answer(null);
        r = await runner.RunAsync(req, vars, ct);
        Assert.Equal("Request cancelled.", r.Error);
        Assert.Null(r.Response);
        Assert.Equal(2, echo.Urls.Count);

        runner.Prompt = null;
        r = await runner.RunAsync(req, vars, ct);
        Assert.Equal("This request needs user input ({{$prompt}}): OTP, Who", r.Error);
        Assert.Equal(2, echo.Urls.Count);
    }

    [Fact]
    public async Task Secret_answers_are_masked_in_the_recorded_url_and_console()
    {
        var echo = new Echo();
        var runner = new RequestRunner(new HttpEngine(new CookieContainer(), echo)) { Prompt = Answer(new() { ["Password"] = "hunter 2" }) };
        var req = new RequestItem
        {
            Url = """https://api.test/login?pw={{$prompt "Password" secret}}""",
            Scripts = { Test = """console.log(pf.variables.replaceIn('{{$prompt "Password" secret}}'));""" },
        };
        var r = await runner.RunAsync(req, new VariableContext(), TestContext.Current.CancellationToken);
        Assert.Null(r.Error);
        Assert.Contains("hunter", Assert.Single(echo.Urls)); // sent in clear
        Assert.Equal("https://api.test/login?pw=" + Prompts.Mask, r.Response!.RequestUrl);
        Assert.Equal(Prompts.Mask, Assert.Single(r.Console));
    }

    // A GraphQL body records the answer JSON-escaped, a visualizer template HTML-escaped: both are masked too.
    [Theory]
    [InlineData("abc+123")]
    [InlineData("päss<w>&rd")]
    public void Escaped_secrets_are_masked(string secret)
    {
        foreach (var form in (string[])[secret, Uri.EscapeDataString(secret), System.Text.Json.JsonEncodedText.Encode(secret).ToString(), System.Net.WebUtility.HtmlEncode(secret)])
            Assert.Equal($"x {Prompts.Mask} y", Prompts.MaskSecrets($"x {form} y", [secret]));
    }

    [Fact]
    public async Task Monitor_fails_prompting_requests_and_runs_the_rest()
    {
        var col = new Folder { Name = "C" };
        col.Requests.Add(new RequestItem { Name = "Login", Seq = 0, Parent = col, Url = """https://api.test/{{$prompt "OTP"}}""" });
        col.Requests.Add(new RequestItem { Name = "Ping", Seq = 1, Parent = col, Url = "https://api.test/ping" });
        var ws = new Workspace { Root = "unused", Info = new() };
        ws.Collections.Add(col);
        var echo = new Echo();

        var summary = await MonitorRunner.RunAsync(ws, new MonitorModel { CollectionId = col.Id }, _ => null,
            new HttpEngine(new CookieContainer(), echo), TestContext.Current.CancellationToken);

        Assert.Equal("This request needs user input ({{$prompt}}): OTP", summary.Results[0].Error);
        Assert.Null(summary.Results[1].Error);
        Assert.Equal(["https://api.test/ping"], echo.Urls);
    }

    [Theory]
    [InlineData("{% prompt 'Title', 'Code', 'abc', 'key', true, true %}", """{{$prompt "Code" default="abc" secret remember}}""")]
    [InlineData("{% prompt 'Only title' %}", """{{$prompt "Only title"}}""")]
    [InlineData("{% prompt 'T', '', '', '', false, false %}", """{{$prompt "T"}}""")]
    public void Insomnia_prompt_tag_maps_to_prompt(string tag, string expected) => Assert.Equal(expected, InsomniaTemplateTags.Map(tag));

    [Fact]
    public void Snippets_keep_prompts_literal()
    {
        var req = new RequestItem { Url = """https://api.test/?otp={{$prompt "OTP"}}""" };
        Assert.Contains("""{{$prompt "OTP"}}""", CodeGenerator.Generate(req, new VariableContext(), CodeTarget.Curl), StringComparison.Ordinal);
    }
}
