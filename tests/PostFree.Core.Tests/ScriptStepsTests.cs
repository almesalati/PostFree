using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using PostFree.Core.Http;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

public sealed class ScriptStepsTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
    }

    static RequestRunner Runner() => new(new HttpEngine(new CookieContainer(), new OkHandler()));

    static ScriptStep Step(string name, string code, bool enabled = true) => new() { Name = name, Code = code, Enabled = enabled };

    static ScriptSet Set(ScriptStage stage, params ScriptStep[] steps)
    {
        var s = new ScriptSet();
        s.SetSteps(stage, steps);
        return s;
    }

    [Fact]
    public void Old_format_files_keep_their_bytes_and_steps_appear_only_when_needed()
    {
        var store = new WorkspaceStore(_root);
        var ws = WorkspaceStore.Create(_root, "W");
        var req = store.CreateRequest(store.CreateCollection(ws, "C"), "R");
        req.Scripts = new ScriptSet { PreRequest = "pm.environment.set('a', 1);", Test = "pm.test('t', () => {});" };
        store.Save(req);
        var before = File.ReadAllBytes(req.Path);

        var loaded = store.Load().Collections.Single().Requests.Single();
        Assert.Null(loaded.Scripts.PreRequestSteps);
        store.Save(loaded);
        Assert.Equal(before, File.ReadAllBytes(req.Path));

        // One plain, enabled, unnamed step set through the step API is still today's string.
        loaded.Scripts = Set(ScriptStage.PreRequest, Step("", "pm.environment.set('a', 1);"));
        loaded.Scripts.SetSteps(ScriptStage.PostResponse, [Step("", "pm.test('t', () => {});")]);
        store.Save(loaded);
        Assert.Equal(before, File.ReadAllBytes(req.Path));

        // A named step switches that stage (only) to the list.
        loaded.Scripts.SetSteps(ScriptStage.PostResponse, [Step("Status", "pm.test('t', () => {});")]);
        store.Save(loaded);
        var json = JsonNode.Parse(File.ReadAllText(req.Path))!["scripts"]!;
        Assert.Equal("pm.environment.set('a', 1);", (string?)json["preRequest"]);
        Assert.Null(json["test"]);
        Assert.Null(json["preRequestSteps"]);
        Assert.Equal("Status", (string?)json["postResponseSteps"]![0]!["name"]);
        Assert.Equal("Status", store.Load().Collections.Single().Requests.Single().Scripts.Steps(ScriptStage.PostResponse).Single().Name);
    }

    [Fact]
    public async Task Steps_run_in_order_disabled_ones_are_skipped_and_console_lines_are_prefixed()
    {
        var col = new Folder { Name = "C" };
        var req = new RequestItem { Name = "R", Url = "http://api.test/x", Parent = col };
        req.Scripts = Set(ScriptStage.PreRequest,
            Step("A", "console.log('a');"), Step("Off", "console.log('off');", enabled: false), Step("", "console.log('third');"));

        var r = await Runner().RunAsync(req, new VariableContext(), TestContext.Current.CancellationToken);

        Assert.Null(r.Error);
        Assert.Equal(["[A] a", "[Step 3] third"], r.Console);
    }

    [Fact]
    public async Task Chain_runs_collection_then_folder_then_request_for_each_stage()
    {
        var col = new Folder { Name = "C" };
        col.Scripts = Set(ScriptStage.PreRequest, Step("c1", "console.log('pre c1');"), Step("c2", "console.log('pre c2');"));
        col.Scripts.SetSteps(ScriptStage.PostResponse, [Step("", "console.log('post c');")]);
        var folder = new Folder { Name = "F", Parent = col, Scripts = { PreRequest = "console.log('pre f');" } };
        var req = new RequestItem { Name = "R", Url = "http://api.test/x", Parent = folder, Scripts = { PreRequest = "console.log('pre r');", Test = "console.log('post r');" } };

        var r = await Runner().RunAsync(req, new VariableContext(), TestContext.Current.CancellationToken);

        Assert.Equal(["[c1] pre c1", "[c2] pre c2", "pre f", "pre r", "post c", "post r"], r.Console);
    }

    [Fact]
    public async Task Errors_name_the_item_and_the_step()
    {
        var col = new Folder { Name = "Users" };
        col.Scripts = Set(ScriptStage.PreRequest, Step("Auth", "throw new Error('no token');"), Step("Next", "console.log('never');"));
        var req = new RequestItem { Name = "R", Url = "http://api.test/x", Parent = col, Scripts = { Test = "undefinedFn();" } };

        var pre = await Runner().RunAsync(req, new VariableContext(), TestContext.Current.CancellationToken);
        Assert.StartsWith("Pre-request step 'Auth' of 'Users': ", pre.Error);
        Assert.Contains("no token", pre.Error);
        Assert.Empty(pre.Console);

        col.Scripts = new ScriptSet();
        var post = await Runner().RunAsync(req, new VariableContext(), TestContext.Current.CancellationToken);
        Assert.StartsWith("Post-response script of 'R': ", post.Error);
    }

    [Fact]
    public void Postman_export_joins_enabled_steps_and_import_keeps_one_step()
    {
        var store = new WorkspaceStore(_root);
        var ws = WorkspaceStore.Create(_root, "W");
        var col = store.CreateCollection(ws, "C");
        col.Scripts = Set(ScriptStage.PreRequest, Step("Auth", "a();"), Step("Off", "off();", enabled: false), Step("", "b();"));
        col.Scripts.SetSteps(ScriptStage.PostResponse, [Step("", "t();")]);

        var exported = JsonNode.Parse(PostmanConverter.ExportCollection(col))!["event"]!.AsArray();
        string Exec(string listen) => string.Join("\n", exported.Single(e => (string?)e!["listen"] == listen)!["script"]!["exec"]!.AsArray().Select(l => (string?)l));
        Assert.Equal("// step: Auth\na();\n// step: Step 3\nb();", Exec("prerequest"));
        Assert.Equal("t();", Exec("test"));

        var imported = PostmanConverter.ImportCollection(store, ws, PostmanConverter.ExportCollection(col));
        var step = Assert.Single(imported.Scripts.Steps(ScriptStage.PreRequest));
        Assert.Equal("// step: Auth\na();\n// step: Step 3\nb();", step.Code);
        Assert.Null(imported.Scripts.PreRequestSteps);
    }
}
