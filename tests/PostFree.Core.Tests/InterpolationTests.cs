using System.Net;
using PostFree.Core.Http;
using PostFree.Core.Mocks;
using PostFree.Core.Model;

namespace PostFree.Core.Tests;

/// <summary>{{variables}} resolve wherever a value is used: nesting, cycles, the sent request and mock responses.</summary>
public sealed class InterpolationTests
{
    readonly VariableContext _vars = new()
    {
        Environment =
        {
            ["host"] = "http://api.test", ["base"] = "{{host}}/v{{ver}}", ["ver"] = "2", ["self"] = "{{self}}",
            ["ping"] = "{{pong}}", ["pong"] = "{{ping}}", ["min"] = "7", ["max"] = "7", ["where"] = "query", ["k"] = "api_key",
        },
    };

    [Fact]
    public void Nested_values_resolve_and_cycles_and_unknowns_stay_literal()
    {
        Assert.Equal("http://api.test/v2/x", _vars.Resolve("{{base}}/x"));
        Assert.Equal("{{self}}", _vars.Resolve("{{self}}"));
        Assert.Contains(_vars.Resolve("{{ping}}"), new[] { "{{ping}}", "{{pong}}" });
        Assert.Equal("{{nope}} 2", _vars.Resolve("{{nope}} {{ver}}"));
        Assert.Equal("7", _vars.Resolve("{{$randomInt {{min}} {{max}}}}"));
        var pair = _vars.Resolve("{{$guid}} {{$guid}}").Split(' ');
        Assert.NotEqual(pair[0], pair[1]); // each occurrence is its own fake value
    }

    sealed class Capture : HttpMessageHandler
    {
        public HttpRequestMessage? Last;
        public string Body = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            (Last, Body) = (r, r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    [Fact]
    public async Task Sent_request_resolves_every_part_once_including_api_key_location()
    {
        var capture = new Capture();
        var request = new RequestItem
        {
            Method = "POST",
            Url = "{{base}}/items/{{$guid}}",
            Headers = [new KeyValue { Key = "X-{{ver}}", Value = "{{base}}" }],
            Body = new RequestBody { Mode = BodyMode.Json, Raw = """{"n":{{$randomInt {{min}} {{max}}}}}""" },
            Auth = new AuthConfig { Type = AuthType.ApiKey },
        };
        request.Auth.Values[AuthKeys.Key] = "{{k}}";
        request.Auth.Values[AuthKeys.Value] = "{{ver}}";
        request.Auth.Values[AuthKeys.In] = "{{where}}";

        var res = await new HttpEngine(new CookieContainer(), capture).SendAsync(request, _vars, TestContext.Current.CancellationToken);

        var sent = capture.Last!;
        Assert.StartsWith("http://api.test/v2/items/", res.RequestUrl);
        Assert.Equal(res.RequestUrl + "?api_key=2", sent.RequestUri!.ToString()); // the same fake value the URL went out with
        Assert.Equal("http://api.test/v2", sent.Headers.GetValues("X-2").Single());
        Assert.False(sent.Headers.Contains("api_key")); // location resolved to query, so no header
        Assert.Equal("""{"n":7}""", capture.Body);
    }

    [Fact]
    public void Mock_examples_resolve_collection_and_dynamic_variables_per_response()
    {
        var col = new Folder { Name = "c", Variables = [new KeyValue { Key = "who", Value = "{{first}}" }, new KeyValue { Key = "first", Value = "Ada" }] };
        col.Requests.Add(new RequestItem
        {
            Method = "GET", Url = "{{baseUrl}}/me",
            Examples = [new ResponseExample
            {
                Name = "ok", Body = """{"id":"{{$guid}}","name":"{{who}}","n":{{$randomInt 3 3}},"x":"{{unknown}}"}""",
                Headers = [new KeyValue { Key = "X-Who", Value = "{{who}}" }],
            }],
        });
        var m = new MockMatcher(col);

        var a = m.Match("GET", "/me", _ => null);
        var b = m.Match("GET", "/me", _ => null);
        Assert.Contains("\"name\":\"Ada\",\"n\":3,\"x\":\"{{unknown}}\"", a.Body);
        Assert.Equal("Ada", a.Headers.Single().Value);
        Assert.NotEqual(a.Body, b.Body); // a fresh {{$guid}} per response
        Assert.True(Guid.TryParse(a.Body[7..43], out _), a.Body);
    }
}
