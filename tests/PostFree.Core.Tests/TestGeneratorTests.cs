using System.Net;
using System.Text;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;

namespace PostFree.Core.Tests;

public sealed class TestGeneratorTests
{
    const string Body = """{"id":7,"name":"ann","odd key":true,"tags":["a"],"owner":{"email":"a@b.c","since":null},"items":[]}""";

    static ResponseData Response(string body = Body, string contentType = "application/json; charset=utf-8") =>
        new(200, "OK", [KeyValuePair.Create("Content-Type", contentType)], Encoding.UTF8.GetBytes(body), TimeSpan.FromMilliseconds(42), contentType);

    sealed class Handler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    /// <summary>Runs <paramref name="script"/> as the post-response script of a request answered with <paramref name="body"/>.</summary>
    static async Task<RunResult> Run(string script, string body = Body)
    {
        var col = new Folder { Name = "C" };
        var req = new RequestItem { Name = "R", Url = "http://api.test/x", Parent = col, Scripts = { Test = script } };
        col.Requests.Add(req);
        return await new RequestRunner(new HttpEngine(new CookieContainer(), new Handler(body))).RunAsync(req, new VariableContext(), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Generated_tests_pass_against_the_response_they_came_from()
    {
        var script = TestGenerator.FromResponse(Response());
        Assert.Contains("to.have.status(200)", script);
        Assert.Contains("to.be.below(200)", script); // 3 × 42 ms, at least 200
        Assert.Contains("body['odd key']", script);
        Assert.Contains("body.owner.email", script);
        Assert.DoesNotContain("body.owner.since).to.be", script); // null: the property is checked, not its type

        var result = await Run(script);
        Assert.Null(result.Error);
        Assert.NotEmpty(result.Tests);
        Assert.All(result.Tests, t => Assert.True(t.Passed, $"{t.Name}: {t.Error}"));
    }

    [Fact]
    public async Task Generated_shape_tests_fail_when_the_shape_changes()
    {
        var result = await Run(TestGenerator.FromResponse(Response()), """{"id":"7"}""");
        Assert.Contains(result.Tests, t => t.Name == "Body has the expected shape" && !t.Passed);
    }

    [Fact]
    public void Non_json_bodies_get_status_time_and_type_only()
    {
        var script = TestGenerator.FromResponse(Response("<p>hi</p>", "text/html"));
        Assert.Contains("text/html", script);
        Assert.DoesNotContain("pf.response.json()", script);
    }

    [Theory]
    [InlineData("$.owner.email", "\"a@b.c\"")]
    [InlineData("$['odd key']", "true")]
    [InlineData("$.tags", "[\"a\"]")]
    [InlineData("$.owner", "{\"email\":\"a@b.c\",\"since\":null}")]
    public async Task A_picked_value_becomes_a_passing_test(string path, string raw)
    {
        var result = await Run(TestGenerator.ForValue(path, raw));
        Assert.Null(result.Error);
        Assert.True(Assert.Single(result.Tests).Passed);
    }
}
