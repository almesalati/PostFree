using System.Text.Json;
using PostFree.Core.Mcp;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Plugins;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>The MCP server's tools and a plugin's workspace, both on a real workspace and a local server. The protocol is in McpServerTests.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class McpToolsTests
{
    static Task Run(Func<MainViewModel, WorkspaceViewModel, PluginHooksTests.Recorder, Func<string, string, Task<string>>, Task> test) => Sta.Run(async () =>
    {
        using var server = new PluginHooksTests.Recorder();
        var (root, _) = Generate();
        var store = new WorkspaceStore(root);
        var loaded = store.Load();
        var api = store.CreateCollection(loaded, "Api");
        api.Variables = [new() { Key = "base", Value = server.Url }];
        store.Save(api);
        var echo = store.CreateRequest(api, "Echo");
        (echo.Method, echo.Url) = ("POST", "{{base}}/echo");
        echo.Body = new() { Mode = BodyMode.Json, Raw = """{"items":[{"id":7},{"id":8}],"who":"{{who}}"}""" };
        echo.Scripts.Test = "pf.test('is 200', () => pf.response.to.have.status(200)); pf.test('is 500', () => pf.response.to.have.status(500));";
        store.Save(echo);
        var (window, main, ws) = await Open(root);
        try
        {
            var tools = Mcp.Tools(main, fullAccess: true).ToDictionary(t => t.Name);
            await test(main, ws, server, async (name, json) =>
            {
                using var arguments = JsonDocument.Parse(json);
                return await tools[name].Call(arguments.RootElement, CancellationToken.None);
            });
        }
        finally { Close(window, root); }
    });

    static RequestItem Echo(WorkspaceViewModel ws) => ws.Workspace.AllItems().OfType<RequestItem>().Single(r => r.Name.StartsWith("Echo", StringComparison.Ordinal));

    [Fact]
    public Task Only_full_access_offers_the_tools_that_edit_and_query() => Run((main, _, _, call) =>
    {
        string[] gated = ["update_item", "delete_item", "set_variable", "import_collection", "query_database"];
        var normal = Mcp.Tools(main, fullAccess: false);
        Assert.DoesNotContain(normal, t => gated.Contains(t.Name));
        Assert.Contains(normal, t => t.Name == "run_collection");
        Assert.Equal(normal.Count + gated.Length, Mcp.Tools(main, fullAccess: true).Count);
        return Task.CompletedTask;
    });

    [Fact]
    public Task An_edit_reaches_the_file_and_the_open_tab_but_never_over_unsaved_work() => Run(async (_, ws, _, call) =>
    {
        var request = Echo(ws);
        ws.Open(request);
        var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);

        await call("update_item", $$"""{"id":"{{request.Id}}","patch":{"name":"Echo two","headers":[{"key":"X-A","value":"1"}],"body":{"raw":"[]"} } }""");

        var saved = new WorkspaceStore(ws.Workspace.Root).Load().AllItems().OfType<RequestItem>().Single(r => r.Id == request.Id);
        Assert.Equal(("Echo two", "POST", "[]", BodyMode.Json), (saved.Name, saved.Method, saved.Body.Raw, saved.Body.Mode)); // what the patch leaves out stays
        Assert.Equal("X-A", Assert.Single(saved.Headers).Key);
        Assert.Equal(("Echo two", "[]"), (tab.Title, tab.BodyRaw));

        foreach (var bad in (string[])["""{"id":"x"}""", """{"haeders":[]}""", """{"headers":[null]}""", """{"body":{"mode":"Nope"}}""", """{"name":""}"""])
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => call("update_item", $$"""{"id":"{{request.Id}}","patch":{{bad}}}"""));

        tab.Url = "https://draft.example";
        await Until(() => tab.IsDirty, "the edit marks the tab unsaved");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => call("update_item", $$"""{"id":"{{request.Id}}","patch":{"method":"GET"} }"""));
        Assert.Contains("unsaved edits", refused.Message);
        Assert.Equal("POST", request.Method);
    });

    [Fact]
    public Task Sends_runs_and_history_return_what_the_client_needs() => Run(async (_, ws, server, call) =>
    {
        var request = Echo(ws);
        await call("set_variable", $$"""{"scope":"collection","id":"{{request.Id}}","name":"who","value":"me"}""");

        var sent = await call("send_request", $$"""{"id":"{{request.Id}}","filter":"$.items[*].id"}""");
        Assert.Contains("PASS is 200", sent);
        Assert.Contains("FAIL is 500", sent);
        Assert.DoesNotContain("who", sent[sent.IndexOf("Body", StringComparison.Ordinal)..]);
        Assert.Contains("filter not applied", await call("send_request", $$"""{"id":"{{request.Id}}","filter":"$["}"""));

        string kept = "";
        for (var i = 0; i < 100 && !kept.Contains("  1  ", StringComparison.Ordinal); i++) // recorded in the background
        {
            await Task.Delay(20);
            try { kept = await call("get_response", $$"""{"id":"{{request.Id}}","filter":"$.who"}"""); }
            catch (McpToolException) { }
        }
        Assert.Contains("me", kept);

        var run = await call("run_collection", $$"""{"id":"{{request.Parent!.Id}}","data":[{"who":"a"},{"who":"b"}]}""");
        Assert.StartsWith("2 requests", run);
        Assert.Contains("Tests: 2/4 passed", run);
        Assert.Equal(["a", "b"], server.Requests.TakeLast(2).Select(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("who").GetString()));

        var tabs = ws.Tabs.Count;
        Assert.Contains("200", await call("http_request", $$"""{"url":"{{server.Url}}/once","headers":{"X-B":"2"} }"""));
        Assert.Equal("2", server.Requests[^1].Headers["X-B"]);
        Assert.Equal(tabs, ws.Tabs.Count);
        Assert.Contains("{{base}}/echo", await call("generate_code", $$"""{"id":"{{request.Id}}","language":"python"}"""));
    });

    [Fact]
    public Task Items_are_created_imported_and_deleted_and_databases_are_read_only() => Run(async (_, ws, _, call) =>
    {
        var created = await call("create_folder", """{"name":"New"}""");
        var folder = ws.Workspace.Collections.Single(c => c.Name == "New");
        Assert.Contains(folder.Id.ToString(), created);
        await call("create_folder", $$"""{"name":"Inner","parentId":"{{folder.Id}}"}""");
        Assert.Equal("Inner", Assert.Single(folder.Folders).Name);
        await call("delete_item", $$"""{"id":"{{folder.Id}}"}""");
        Assert.DoesNotContain(folder, ws.Workspace.Collections);
        Assert.False(Directory.Exists(folder.Path));

        await call("import_collection", """{"name":"From curl","content":"curl https://example.com/x -H 'A: b'"}""");
        Assert.Equal("https://example.com/x", ws.Workspace.Collections.Single(c => c.Name == "From curl").Requests.Single().Url);
        await Assert.ThrowsAsync<InvalidDataException>(() => call("import_collection", """{"content":"nonsense"}"""));

        Assert.Contains("shop  (Sqlite)", await call("get_workspace", "{}"));
        Assert.Contains("3", await call("query_database", """{"connection":"shop","sql":"select $1 + 1 as n","parameters":[2]}"""));
        await Assert.ThrowsAnyAsync<Exception>(() => call("query_database", """{"connection":"shop","sql":"create table hacked(a)"}"""));
        Assert.DoesNotContain("hacked", await call("query_database", """{"connection":"shop","sql":"select name from sqlite_schema"}"""));
    });

    [Fact]
    public Task A_plugin_sends_adds_and_uses_variables_through_the_app() => Run(async (main, ws, server, call) =>
    {
        PluginHostBridge.Instance.Main = main;
        var workspace = PluginHostBridge.Instance.Workspace;
        var ct = CancellationToken.None;
        var listed = (await workspace.ListRequestsAsync(ct)).Single(r => r.Request.Name == "Echo");
        Assert.Equal(["Api"], listed.Folders);

        var run = await workspace.SendSavedAsync(listed.Request.Id, ct);
        Assert.Equal(200, run.Response!.StatusCode);
        Assert.Equal([true, false], run.Tests.Select(t => t.Passed));
        await Assert.ThrowsAsync<ArgumentException>(() => workspace.SendSavedAsync(Guid.NewGuid(), ct));

        // An environment locked to a collection still applies to a request that is in none.
        var env = ws.Store.CreateEnvironment(ws.Workspace, "Locked");
        env.CollectionId = Echo(ws).Collection.Id;
        ws.RefreshEnvironments();
        ws.SelectedEnvironment = env;
        await workspace.SetVariableAsync("token", "abc", ct);
        Assert.Equal("abc", await workspace.GetVariableAsync("token", ct));
        Assert.Null(await workspace.GetVariableAsync("missing", ct));
        Assert.DoesNotContain("abc", File.ReadAllText(env.Path)); // local only
        await workspace.SendAsync(new PluginImportRequest { Name = "Once", Method = "GET", Url = server.Url + "/x", Headers = [new("T", "{{token}}")] }, ct);
        Assert.Equal("abc", server.Requests[^1].Headers["T"]);
        await Assert.ThrowsAsync<InvalidDataException>(() => workspace.SendAsync(new PluginImportRequest { Name = "Bad", Method = "NOT VALID", Url = server.Url }, ct));

        await workspace.AddCollectionsAsync(new() { Collections = [new() { Name = "Made", Requests = [new() { Name = "R", Method = "GET", Url = "https://example.com" }] }] }, ct);
        Assert.Equal("R", ws.Workspace.Collections.Single(c => c.Name == "Made").Requests.Single().Name);
    });
}
