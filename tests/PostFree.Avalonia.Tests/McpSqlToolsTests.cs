using System.Text.Json;
using PostFree.Core.Http;
using PostFree.Core.Mcp;
using PostFree.Core.Model;
using PostFree.Core.Sql;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>The MCP server's database tools, and those that compare, check and export.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class McpSqlToolsTests
{
    [Fact]
    public Task A_database_is_described_queried_and_explained() => McpToolsTests.Run(async (_, _, _, call) =>
    {
        var all = await call("describe_database", """{"connection":"shop"}""");
        Assert.Contains("table  main.people (id INTEGER, name TEXT", all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("people", await call("describe_database", """{"connection":"shop","query":"log"}"""));
        var table = await call("describe_database", """{"connection":"shop","table":"People","ddl":true}""");
        Assert.Contains("create table people", table, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("id  INTEGER  primary key", table, StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAsync<McpToolException>(() => call("describe_database", """{"connection":"shop","table":"nope"}"""));
        await Assert.ThrowsAsync<McpToolException>(() => call("describe_database", """{"connection":"shop","database":"other"}"""));

        Assert.Equal("id,name\r\n1,person 1\r\n2,person 2\r\n\n(The first 2 rows: there are more. Narrow it, aggregate, or page with LIMIT and OFFSET.)",
            await call("query_database", """{"connection":"shop","sql":"select id, name from people order by id","limit":2,"format":"csv"}"""));
        Assert.DoesNotContain("there are more", await call("query_database", """{"connection":"shop","sql":"select id from people limit 2","limit":2}"""));

        Assert.Contains("people", await call("explain_query", """{"connection":"shop","sql":"select * from people where name = 'x'"}"""));
        await Assert.ThrowsAsync<McpToolException>(() => call("explain_query", """{"connection":"shop","sql":"select 1; delete from people"}"""));
    });

    [Fact]
    public Task A_change_runs_only_after_the_user_saw_its_sql_even_when_sends_are_not_asked_about() => McpToolsTests.Run(async (_, ws, _, call) =>
    {
        async Task<string> Count() => await call("query_database", """{"connection":"shop","sql":"select count(*) as n from log"}""");
        List<string> shown = [];
        string? answer = null;
        Ui.NoticeOverride = (_, message, _, _) =>
        {
            shown.Add(message);
            return Task.FromResult(answer);
        };
        try
        {
            const string Delete = """{"connection":"shop","sql":"delete\tfrom log"}""";
            await Assert.ThrowsAsync<McpToolException>(() => call("execute_sql", Delete)); // askFirst is off here
            Assert.Contains("\"n\":1", await Count());
            Assert.Contains("delete from log", shown[0]);
            Assert.Contains("shop.db", shown[0]);
            Assert.Contains("Careful", shown[0]);

            answer = "Run";
            Assert.StartsWith("Committed.", await call("execute_sql", Delete));
            Assert.Contains("\"n\":0", await Count());
            await Assert.ThrowsAsync<InvalidOperationException>(() => call("execute_sql", """{"connection":"shop","sql":"insert into log values ('a'); insert into nope values (1)"}"""));
            Assert.Contains("\"n\":0", await Count());
            var history = await call("sql_history", """{"connection":"shop","failed":true}""");
            Assert.Contains("nope", history);
            Assert.DoesNotContain("delete", history);

            // What can't be shown as it runs isn't asked about at all.
            var asked = shown.Count;
            await Assert.ThrowsAsync<McpToolException>(() => call("execute_sql", """{"connection":"shop","sql":"delete from log -- \u202e x"}"""));
            await Assert.ThrowsAsync<McpToolException>(() => call("execute_sql", """{"connection":"shop","sql":"delete from log \u001b[2K"}"""));
            await Assert.ThrowsAsync<McpToolException>(() => call("execute_sql", $$"""{"connection":"shop","sql":"delete from log -- {{new string('x', 9000)}}"}"""));
            await Assert.ThrowsAsync<InvalidOperationException>(() => call("execute_sql", """{"connection":"shop","sql":"delete from log; commit"}"""));
            Assert.Equal(asked, shown.Count);
            Assert.Contains("-- a\ndrop table log", Mcp.ShownSql(ws.Databases.Connections[0], ws.Databases.Target(ws.Databases.Connections[0]), null, "-- a\rdrop table log", ["x"]));

            var readOnly = DatabasesViewModel.Clone(ws.Databases.Connections[0]);
            readOnly.ReadOnly = true;
            await ws.Databases.SaveConnectionAsync(readOnly, ws.Databases.Connections[0].Group, null, passwordChanged: false);
            await Assert.ThrowsAsync<McpToolException>(() => call("execute_sql", Delete));
            Assert.Equal(asked, shown.Count);
        }
        finally { Ui.NoticeOverride = null; }
    });

    [Fact]
    public Task Saved_queries_are_written_run_and_opened_but_never_over_unsaved_work() => McpToolsTests.Run(async (_, ws, _, call) =>
    {
        await call("save_query", """{"name":"Two","sql":"select 2 as two","connection":"shop"}""");
        var id = ws.Databases.Tree.AllQueries().Single(q => q.Name == "Two").Id;
        Assert.Contains($"{id}  Local/Two  shop", await call("list_queries", """{"query":"two"}"""));
        Assert.Contains("\"two\":2", await call("query_database", $$"""{"queryId":"{{id}}"}"""));

        await call("save_query", $$"""{"id":"{{id}}","name":"Three","sql":"select 3 as three"}""");
        Assert.EndsWith("select 3 as three", await call("get_query", $$"""{"id":"{{id}}"}"""));
        Assert.Contains("Three  shop", await call("list_queries", "{}"));

        await call("open_item", $$"""{"id":"{{id}}"}""");
        var tab = Assert.IsType<SqlQueryTabViewModel>(ws.SelectedTab);
        Assert.Equal("select 3 as three", tab.Sql);
        tab.Sql = "select 4";
        await Until(() => tab.IsDirty, "the edit marks the tab unsaved");
        await Assert.ThrowsAsync<McpToolException>(() => call("save_query", $$"""{"id":"{{id}}","sql":"select 5"}"""));

        await call("create_environment", """{"name":"S","secrets":{"token":"s3cret-value"}}""");
        await Assert.ThrowsAsync<McpToolException>(() => call("save_query", """{"name":"Leak","sql":"select 's3cret-value'"}"""));
    });

    [Fact]
    public Task Responses_are_compared_checked_and_exported() => McpToolsTests.Run(async (_, ws, server, call) =>
    {
        var request = McpToolsTests.Echo(ws);
        await call("create_environment", """{"name":"A","variables":{"who":"ann"}}""");
        await call("create_environment", """{"name":"B","variables":{"who":"bob"}}""");
        var compared = await call("compare_responses", $$"""{"id":"{{request.Id}}","environments":["A","B"]}""");
        Assert.Equal(2, server.Requests.Count);
        Assert.Contains("-   \"who\": \"ann\"", compared);
        Assert.Contains("+   \"who\": \"bob\"", compared);
        Assert.Contains("Body: the same", await call("compare_responses", $$"""{"id":"{{request.Id}}","environments":["A","B"],"filter":"$.items"}"""));

        // Sends keep their response in the background.
        foreach (var environment in (string[])["A", "B"]) await call("send_request", $$"""{"id":"{{request.Id}}","environment":"{{environment}}"}""");
        var kept = new Core.Storage.ResponseHistory(ws.Workspace.Root);
        await Until(() => kept.List(request.Id).Count >= 2, "both responses are kept");
        Assert.Contains("+   \"who\": \"bob\"", await call("compare_responses", $$"""{"id":"{{request.Id}}"}"""));

        Assert.Contains("\"properties\"", await call("check_response", $$"""{"id":"{{request.Id}}"}"""));
        Assert.Contains("matches", await call("check_response", $$$"""{"id":"{{{request.Id}}}","schema":{"required":["who"]} }"""));
        Assert.Contains("$.who", await call("check_response", $$$"""{"id":"{{{request.Id}}}","schema":{"properties":{"who":{"type":"number"} } } }"""));
        await call("update_item", $$$"""{"id":"{{{request.Id}}}","patch":{"responseSchemas":[{"status":"200","schema":{"required":["missing"]} }]} }""");
        Assert.Contains("missing", await call("check_response", $$"""{"id":"{{request.Id}}"}"""));
        Assert.Contains("have.status(200)", await call("generate_tests", $$"""{"id":"{{request.Id}}"}"""));

        using var openApi = JsonDocument.Parse(await call("export_collection", $$"""{"id":"{{request.Parent!.Id}}","format":"openapi"}"""));
        Assert.True(openApi.RootElement.GetProperty("paths").TryGetProperty("/echo", out var echo) && echo.ValueKind == JsonValueKind.Object);
        await Assert.ThrowsAsync<McpToolException>(() => call("export_collection", """{"format":"7"}"""));
        Assert.Contains("Hint: Not resolved: {{nobody}}", await call("http_request", $$$"""{"url":"{{{server.Url}}}/x?a={{nobody}}"}"""));
    });

    [Fact]
    public Task Sessions_are_asked_about_and_refuse_other_kinds() => McpToolsTests.Run(async (main, ws, server, call) =>
    {
        await call("create_request", $$"""{"parentId":"{{McpToolsTests.Echo(ws).Parent!.Id}}","name":"Rpc","kind":"Grpc","url":"https://localhost:1","open":false}""");
        var rpc = ws.Workspace.AllItems().OfType<RequestItem>().Single(r => r.Name == "Rpc");
        Assert.Contains("call_grpc", (await Assert.ThrowsAsync<McpToolException>(() => call("send_request", $$"""{"id":"{{rpc.Id}}"}"""))).Message);
        await Assert.ThrowsAsync<McpToolException>(() => call("send_websocket", $$"""{"id":"{{rpc.Id}}"}"""));

        var tools = Mcp.Tools(main, fullAccess: false, askFirst: true).ToDictionary(t => t.Name);
        List<(string Message, int Choices)> shown = [];
        Ui.NoticeOverride = (_, message, allow, _) =>
        {
            shown.Add((message, allow.Count));
            return Task.FromResult<string?>(null);
        };
        try
        {
            foreach (var plaintext in (bool[])[false, true])
            {
                rpc.Grpc!.Plaintext = plaintext;
                using var arguments = JsonDocument.Parse($$$"""{"id":"{{{rpc.Id}}}","service":"a.B","method":"C","message":{"x":1} }""");
                await Assert.ThrowsAsync<McpToolException>(() => tools["call_grpc"].Call(arguments.RootElement, new McpCall()));
            }
        }
        finally { Ui.NoticeOverride = null; }
        Assert.Contains("a.B/C", shown[0].Message);
        Assert.Contains("{\"x\":1}", shown[0].Message);
        Assert.Equal((2, 1), (shown[0].Choices, shown[1].Choices)); // an allowed https host never covers a call that isn't encrypted
        Assert.Equal("", rpc.Grpc!.Service); // the overrides are for that call only
    });

    [Fact]
    public Task A_websocket_reply_comes_back_with_variables_resolved() => McpToolsTests.Run(async (_, ws, _, call) =>
    {
        using var free = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        free.Start();
        var url = $"localhost:{((System.Net.IPEndPoint)free.LocalEndpoint).Port}/";
        free.Stop();
        using var listener = new System.Net.HttpListener { Prefixes = { "http://" + url } };
        listener.Start();
        _ = Task.Run(async () =>
        {
            var socket = (await (await listener.GetContextAsync()).AcceptWebSocketAsync(null)).WebSocket;
            var buffer = new byte[1024];
            var got = await socket.ReceiveAsync(buffer, default);
            await socket.SendAsync(buffer.AsMemory(0, got.Count), System.Net.WebSockets.WebSocketMessageType.Text, true, default);
            await socket.ReceiveAsync(buffer, default);
        });
        await call("create_environment", """{"name":"W","variables":{"who":"ann"}}""");
        await call("create_request", $$"""{"parentId":"{{McpToolsTests.Echo(ws).Parent!.Id}}","name":"Live","kind":"WebSocket","url":"ws://{{url}}","open":false}""");
        var live = ws.Workspace.AllItems().OfType<RequestItem>().Single(r => r.Name == "Live");
        var log = await call("send_websocket", $$$"""{"id":"{{{live.Id}}}","environment":"W","messages":["hi {{who}}"],"maxMessages":1,"seconds":20}""");
        Assert.Contains("Received 1.", log);
        Assert.Contains("received  hi ann", log);
    });

    [Fact]
    public void A_measured_plan_names_the_slow_step_and_the_wrong_estimate()
    {
        var text = Mcp.ShowPlan(ExplainPlan.FromPostgresJson("""
            [{"Plan":{"Node Type":"Sort","Total Cost":9,"Plan Rows":1,"Actual Rows":500,"Actual Total Time":12,"Actual Loops":1,
              "Plans":[{"Node Type":"Seq Scan","Relation Name":"orders","Total Cost":8,"Plan Rows":500,"Actual Rows":500,"Actual Total Time":11,"Actual Loops":1}]},"Planning Time":0.1,"Execution Time":12.5}]
            """));
        Assert.Contains("Slowest: Seq Scan on orders 11 ms", text);
        Assert.Contains("Wrong estimate: Sort, 1 rows expected, 500 came", text);
        Assert.DoesNotContain("Wrong estimate: Seq Scan", text);
    }
}
