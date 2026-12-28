using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>The seam request hooks use: off unless a caller passes it for one send, and it can only touch the outgoing message.</summary>
public sealed class HttpEngineBeforeSendTests
{
    readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    sealed class Recorder : HttpMessageHandler
    {
        public List<(string Method, string Url, string Body, HttpRequestMessage Message)> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent.Add((request.Method.Method, request.RequestUri!.OriginalString, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct), request));
            return new(HttpStatusCode.OK) { Content = new StringContent("ok") };
        }
    }

    static RequestItem Request() => new()
    {
        Name = "R", Method = "POST", Url = "http://api.test/{{path}}",
        Parent = new Folder { Name = "C" },
        Headers = [new() { Key = "X-Value", Value = "{{value}}" }],
        Body = new RequestBody { Mode = BodyMode.Raw, Raw = "{{value}}" },
    };

    static VariableContext Vars() => new() { Collection = { ["path"] = "items", ["value"] = "resolved" } };

    [Fact]
    public async Task No_hook_sends_as_before()
    {
        var handler = new Recorder();
        var response = await new HttpEngine(new CookieContainer(), handler).SendAsync(Request(), Vars(), _ct);
        Assert.Equal(("POST", "http://api.test/items", "resolved"), (handler.Sent[0].Method, handler.Sent[0].Url, handler.Sent[0].Body));
        Assert.Equal("http://api.test/items", response.RequestUrl);
    }

    [Fact]
    public async Task A_hook_sees_the_resolved_message_and_its_change_is_what_is_sent_and_recorded()
    {
        var handler = new Recorder();
        var request = Request();
        var saved = JsonSerializer.Serialize(request, WorkspaceStore.Json);
        string? seenBody = null, seenHeader = null, seenUrl = null, seenSummary = null;

        var response = await new HttpEngine(new CookieContainer(), handler).SendAsync(request, Vars(), async (message, sentBody, ct) =>
        {
            seenBody = await message.Content!.ReadAsStringAsync(ct);
            seenHeader = message.Headers.GetValues("X-Value").Single();
            seenUrl = message.RequestUri!.OriginalString;
            seenSummary = sentBody;
            message.Method = HttpMethod.Put;
            message.RequestUri = new("http://other.test/changed");
            message.Headers.TryAddWithoutValidation("X-Added", "1");
            message.Content = new ByteArrayContent("new body"u8.ToArray());
        }, _ct);

        Assert.Equal(("resolved", "resolved", "http://api.test/items", "resolved"), (seenBody, seenHeader, seenUrl, seenSummary));
        Assert.Equal(("PUT", "http://other.test/changed", "new body"), (handler.Sent[0].Method, handler.Sent[0].Url, handler.Sent[0].Body));
        Assert.Equal(("PUT", "http://other.test/changed", "new body"), (response.SentMethod, response.RequestUrl, response.SentBody));
        Assert.Contains(response.SentHeaders!, h => h.Key == "X-Added");
        Assert.Equal(saved, JsonSerializer.Serialize(request, WorkspaceStore.Json));
    }

    [Fact]
    public async Task A_binary_replacement_body_is_recorded_as_binary_and_removing_it_records_none()
    {
        var engine = new HttpEngine(new CookieContainer(), new Recorder());
        var binary = await engine.SendAsync(Request(), Vars(), (message, _, _) =>
        {
            message.Content = new ByteArrayContent([0xFF, 0xFE, 0x00]);
            return Task.CompletedTask;
        }, _ct);
        Assert.Equal("binary, 3 bytes", binary.SentBody);

        var none = await engine.SendAsync(Request(), Vars(), (message, _, _) =>
        {
            message.Content = null;
            return Task.CompletedTask;
        }, _ct);
        Assert.Null(none.SentBody);
    }

    [Fact]
    public async Task A_query_api_key_is_masked_in_a_url_the_hook_rewrote()
    {
        var request = Request();
        request.Auth = new() { Type = AuthType.ApiKey, Values = { [AuthKeys.Key] = "k", [AuthKeys.Value] = "se cret", [AuthKeys.In] = "query" } };
        var handler = new Recorder();
        var response = await new HttpEngine(new CookieContainer(), handler).SendAsync(request, Vars(), (message, _, _) =>
        {
            message.RequestUri = new(message.RequestUri!.OriginalString + "&more=1");
            return Task.CompletedTask;
        }, _ct);

        Assert.Equal("http://api.test/items?k=se%20cret&more=1", handler.Sent[0].Url);
        Assert.Equal($"http://api.test/items?k={Prompts.Mask}&more=1", response.RequestUrl);
    }

    [Fact]
    public async Task A_hooks_time_does_not_count_against_the_request_timeout()
    {
        var engine = new HttpEngine(new CookieContainer(), new Recorder()) { Options = HttpOptions.Default with { TimeoutMs = 50 } };
        var response = await engine.SendAsync(Request(), Vars(), (_, _, ct) => Task.Delay(300, ct), _ct);
        Assert.Equal(200, response.StatusCode);
    }

    [Fact]
    public async Task Cancelling_during_a_hook_cancels_the_send()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var handler = new Recorder();
        var run = new HttpEngine(new CookieContainer(), handler).SendAsync(Request(), Vars(), (_, _, ct) => Task.Delay(Timeout.Infinite, ct), cts.Token);
        cts.CancelAfter(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Empty(handler.Sent);
    }

    [Fact]
    public async Task The_runner_uses_it_for_the_main_request_only_never_a_scripts_send_and_keeps_the_saved_request()
    {
        var handler = new Recorder();
        var request = Request();
        request.Scripts.PreRequest = """pf.sendRequest("http://api.test/from-script", () => {});""";
        var saved = JsonSerializer.Serialize(request, WorkspaceStore.Json);
        List<string> hooked = [];

        var result = await new RequestRunner(new HttpEngine(new CookieContainer(), handler)).RunAsync(request, Vars(), _ct, (message, _, _) =>
        {
            hooked.Add(message.RequestUri!.OriginalString);
            message.Headers.TryAddWithoutValidation("X-Hooked", "1");
            return Task.CompletedTask;
        });

        Assert.Null(result.Error);
        Assert.Equal(["http://api.test/items"], hooked);
        Assert.Equal(2, handler.Sent.Count);
        Assert.Equal(saved, JsonSerializer.Serialize(request, WorkspaceStore.Json));
    }

    /// <summary>A hook can only come in as an argument of one send. Nothing that lives on these types could turn it on for a whole engine, so collection runs, monitors and the server have no way to get one.</summary>
    [Theory]
    [InlineData(typeof(HttpEngine))]
    [InlineData(typeof(RequestRunner))]
    [InlineData(typeof(ScriptEngine))]
    [InlineData(typeof(CollectionRunner))]
    public void Nothing_holds_a_hook(Type type)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        Assert.DoesNotContain(type.GetFields(all), f => f.FieldType == typeof(BeforeSendHook));
        Assert.DoesNotContain(type.GetProperties(all), p => p.PropertyType == typeof(BeforeSendHook));
    }

    [Fact]
    public void Monitors_and_collection_runs_take_no_hook_themselves()
    {
        Assert.DoesNotContain(typeof(MonitorRunner).GetMethods(), m => m.GetParameters().Any(p => p.ParameterType == typeof(BeforeSendHook)));
        Assert.DoesNotContain(typeof(CollectionRunner).GetMethods(), m => m.GetParameters().Any(p => p.ParameterType == typeof(BeforeSendHook)));
        Assert.DoesNotContain(typeof(ScriptEngine).GetMethods(), m => m.GetParameters().Any(p => p.ParameterType == typeof(BeforeSendHook)));
    }

    [Fact]
    public void The_contract_does_not_expose_core_types() =>
        Assert.DoesNotContain(typeof(PostFree.Plugins.PluginRequest).Assembly.GetReferencedAssemblies(), a => a.Name!.Contains("PostFree.Core", StringComparison.Ordinal));
}
