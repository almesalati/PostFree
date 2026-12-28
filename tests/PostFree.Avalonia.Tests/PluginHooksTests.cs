using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Loader;
using System.Text;
using PostFree.Core.Model;
using PostFree.Core.Plugins;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;
using PostFree.Core.Tests;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>Real plugins through real load contexts, on a real send from a request tab to a local server. Sets the static <see cref="PluginService.Current"/>,
/// so it runs in the non-parallel plugin collection and resets it.</summary>
[Collection(PluginTestCollection.Name)]
public sealed class PluginHooksTests : IDisposable
{
    const string Secret = "s3cret-token-value", Hook = """{ "requestHooks": [{ "id": "hook", "title": "Test hook" }] }""";

    readonly PluginTestFolder _folder = new();
    readonly RecordingBridge _bridge = new();
    readonly string _root;
    readonly Recorder _server = new();

    public PluginHooksTests() => _root = Path.Combine(_folder.Path, "ws");

    public void Dispose()
    {
        PluginService.Current = null;
        _server.Dispose();
        _folder.Dispose();
    }

    static string NewId(string prefix = "t") => "com.example." + prefix + Guid.NewGuid().ToString("N");

    async Task Install(string id, string entryType = "HookModesPlugin", string contributions = Hook)
    {
        var result = await new PluginCatalog(_folder.Root).InstallAsync(PluginTestKit.RealPackage(_folder.Path, PluginTestKit.Manifest(id: id, entryType: entryType, contributions: contributions)));
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    async Task<PluginService> Start(bool safeMode = false) => PluginService.Current = await PluginService.StartAsync(_folder.Root, safeMode, _bridge);

    async Task<PluginService> InstallAndStart(string? id = null, string entryType = "HookModesPlugin", string contributions = Hook)
    {
        await Install(id ?? NewId(), entryType, contributions);
        return await Start();
    }

    /// <summary>A workspace with one request, saved to disk, open in a tab.</summary>
    async Task<(WorkspaceViewModel Ws, RequestTabViewModel Tab, RequestItem Saved)> Open(string? mode, Action<RequestItem>? change = null)
    {
        var created = WorkspaceStore.Create(_root, "Hooks");
        var store = new WorkspaceStore(_root);
        var collection = store.CreateCollection(created, "C");
        collection.Variables.Add(new() { Key = "base", Value = _server.Url });
        collection.Variables.Add(new() { Key = "token", Value = Secret });
        store.Save(collection);
        var request = store.CreateRequest(collection, "Saved request");
        request.Method = "POST";
        request.Url = "{{base}}/items";
        request.Headers = [new() { Key = "Authorization", Value = "Bearer {{token}}" }, new() { Key = "X-Remove", Value = "1" }];
        if (mode is not null) request.Headers.Add(new() { Key = "X-Hook-Mode", Value = mode });
        request.Body.Mode = BodyMode.Json;
        request.Body.Raw = """{"token":"{{token}}"}""";
        change?.Invoke(request);
        store.Save(request);
        var ws = new WorkspaceViewModel(await Task.Run(() => WorkspaceViewModel.Load(_root)));
        var item = ws.Workspace.AllItems().OfType<RequestItem>().Single();
        ws.Open(item);
        return (ws, Assert.IsType<RequestTabViewModel>(ws.SelectedTab), item);
    }

    static string Lines(WorkspaceViewModel ws) => string.Join("\n", ws.Console.Visible.Select(e => $"{e.Level}: {e.Text}"));

    [Fact]
    public Task A_hook_changes_what_is_sent_and_only_that() => Sta.Run(async () =>
    {
        await InstallAndStart();
        var (ws, tab, saved) = await Open("rewrite");
        var file = File.ReadAllBytes(saved.Path);
        var before = System.Text.Json.JsonSerializer.Serialize(tab.BuildRequest(), WorkspaceStore.Json);

        var run = await tab.SendCoreAsync(null);

        var sent = _server.Requests.Single();
        Assert.Equal("PUT", sent.Method);
        Assert.Equal("/items?signed=1", sent.Path);
        Assert.Equal("rewritten", sent.Body);
        Assert.Equal("signed:Bearer " + Secret, sent.Headers["X-Signature"]);
        Assert.Null(sent.Headers["X-Remove"]);
        Assert.Equal(200, run!.Response!.StatusCode);

        // What was sent shows where the user looks.
        Assert.Equal("PUT", run.Response.SentMethod);
        Assert.EndsWith("/items?signed=1", run.Response.RequestUrl);
        Assert.Equal("rewritten", run.Response.SentBody);
        Assert.Contains(run.Response.SentHeaders!, h => h.Key == "X-Signature");

        // The console says who changed what, by name only. The network row below it shows the values, as for any send.
        var note = ws.Console.Visible.Single(e => e.Text.Contains("changed the request", StringComparison.Ordinal));
        Assert.Equal(ConsoleLevel.Info, note.Level);
        Assert.Contains("Plugin \"Test plugin\", hook \"Test hook\"", note.Text);
        Assert.Contains("the method", note.Text);
        Assert.Contains("the URL", note.Text);
        Assert.Contains("X-Remove", note.Text);
        Assert.Contains("X-Signature", note.Text);
        Assert.Contains("the body (now 9 bytes)", note.Text);
        Assert.DoesNotContain(Secret, note.Text);
        Assert.Equal(tab.Title, note.Source);
        Assert.True(ws.Console.Visible.ToList().IndexOf(note) < ws.Console.Visible.ToList().FindIndex(e => e.IsNetwork));

        // Nothing leaked back: the file, the saved model, the editors.
        Assert.Equal(file, File.ReadAllBytes(saved.Path));
        Assert.False(tab.IsDirty);
        Assert.Equal("POST", tab.Method);
        Assert.Equal("{{base}}/items", tab.Url);
        Assert.Equal("""{"token":"{{token}}"}""", tab.BodyRaw);
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(tab.BuildRequest(), WorkspaceStore.Json));
        Assert.Equal("POST", saved.Method);
        await ws.FlushOnExit();
        Assert.Equal(file, File.ReadAllBytes(saved.Path));

        // Without the plugin the same tab sends what it always said.
        PluginService.Current = null;
        await tab.SendCoreAsync(null);
        var plain = _server.Requests[^1];
        Assert.Equal(("POST", "/items"), (plain.Method, plain.Path));
        Assert.Contains(Secret, plain.Body);
    });

    [Fact]
    public Task A_hook_sees_resolved_values_including_auth_and_secrets() => Sta.Run(async () =>
    {
        await InstallAndStart();
        var (ws, tab, _) = await Open("see", r =>
        {
            r.Headers.RemoveAt(0);
            r.Auth = new() { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = "{{token}}" } };
        });

        await tab.SendCoreAsync(null);

        var sent = _server.Requests.Single();
        Assert.Equal("Saved request", sent.Headers["X-Seen-Name"]);
        Assert.Equal(_server.Url + "/items", sent.Headers["X-Seen-Url"]);
        Assert.Equal("Bearer " + Secret, sent.Headers["X-Seen-Auth"]);
        Assert.Equal($$"""{"token":"{{Secret}}"}""", sent.Headers["X-Seen-Body"]);
        Assert.Contains("application/json", sent.Headers["X-Seen-Type"]);
        Assert.Equal("", sent.Headers["X-Seen-Streamed"]);
        await ws.FlushOnExit();
    });

    [Theory]
    [InlineData("throw")]
    [InlineData("hang")]
    [InlineData("ignore-token")]
    [InlineData("block")]
    [InlineData("null-task")]
    [InlineData("bad-url")]
    [InlineData("bad-method")]
    [InlineData("bad-header-name")]
    [InlineData("bad-header-value")]
    [InlineData("null-headers")]
    [InlineData("lying-list")]
    public Task A_failing_hook_still_sends_the_original_within_budget(string mode) => Sta.Run(async () =>
    {
        var id = NewId();
        var service = await InstallAndStart(id);
        Assert.True((await service.Runtime.ActivateAsync(id)).Succeeded);
        var (ws, tab, _) = await Open(mode);

        var clock = Stopwatch.StartNew();
        var run = await tab.SendCoreAsync(null);
        clock.Stop();

        Assert.Equal(200, run!.Response!.StatusCode);
        Assert.Null(run.Error);
        var sent = _server.Requests.Single();
        Assert.Equal(("POST", "/items"), (sent.Method, sent.Path));
        Assert.Equal("Bearer " + Secret, sent.Headers["Authorization"]);
        Assert.Equal("1", sent.Headers["X-Remove"]);
        Assert.Contains(Secret, sent.Body);
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, RequestHookSend.Budget + TimeSpan.FromSeconds(3.5));

        var error = ws.Console.Visible.Single(e => e.Level == ConsoleLevel.Error);
        Assert.Contains("Plugin \"Test plugin\", hook \"Test hook\"", error.Text);
        Assert.Contains("went without its change", error.Text);
        Assert.DoesNotContain(Secret, error.Text); // "throw" quotes the token in its own message
        Assert.DoesNotContain(_bridge.Logs, l => l.Contains(Secret, StringComparison.Ordinal));
        Assert.DoesNotContain(ws.Console.Visible, e => e.Text.Contains("changed the request", StringComparison.Ordinal));
        await ws.FlushOnExit();
    });

    [Fact]
    public Task A_failing_hook_on_a_url_with_an_empty_query_still_sends() => Sta.Run(async () =>
    {
        await InstallAndStart();
        var (ws, tab, _) = await Open("throw", r => r.Url = "{{base}}/items?");
        Assert.Equal(200, (await tab.SendCoreAsync(null))!.Response!.StatusCode);
        Assert.DoesNotContain(Secret, ws.Console.Visible.Single(e => e.Level == ConsoleLevel.Error).Text);
        await ws.FlushOnExit();
    });

    [Theory]
    [InlineData("unchanged")]
    [InlineData("same")]
    public Task A_hook_that_changes_nothing_says_nothing(string mode) => Sta.Run(async () =>
    {
        await InstallAndStart();
        var (ws, tab, _) = await Open(mode);
        await tab.SendCoreAsync(null);
        Assert.Equal(("POST", "/items"), (_server.Requests.Single().Method, _server.Requests.Single().Path));
        Assert.DoesNotContain(ws.Console.Visible, e => e.Text.Contains("Plugin", StringComparison.Ordinal));
        await ws.FlushOnExit();
    });

    [Fact]
    public Task Hooks_run_in_plugin_id_order_each_seeing_the_last_result() => Sta.Run(async () =>
    {
        await Install(NewId("b"));
        await Install(NewId("a"));
        await Start();
        var (ws, tab, _) = await Open(null);
        await tab.SendCoreAsync(null);
        Assert.Equal("a, ab", _server.Requests.Single().Headers["X-Order"]);
        Assert.Equal(2, ws.Console.Visible.Count(e => e.Text.Contains("changed the request", StringComparison.Ordinal)));
        await ws.FlushOnExit();
    });

    [Fact]
    public Task No_active_hook_means_no_activation_and_no_allocation() => Sta.Run(async () =>
    {
        var id = NewId();
        var service = await InstallAndStart(id, contributions: PluginTestKit.OneCommand);
        var (ws, tab, _) = await Open(null);

        Assert.Equal(200, (await tab.SendCoreAsync(null))!.Response!.StatusCode);

        Assert.DoesNotContain(AssemblyLoadContext.All, c => c.Name == "plugin:" + id);
        Assert.Null(service.BeginSend("x"));
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100_000; i++)
            if (PluginService.Current?.BeginSend("x") is not null) Assert.Fail();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        PluginService.Current = null;
        Assert.Equal(200, (await tab.SendCoreAsync(null))!.Response!.StatusCode);
        await ws.FlushOnExit();
    });

    [Fact]
    public Task A_disabled_plugin_and_safe_mode_run_no_hook() => Sta.Run(async () =>
    {
        var id = NewId();
        await Install(id);
        Assert.Null((await Start(safeMode: true)).BeginSend("x"));
        await new PluginCatalog(_folder.Root).SetEnabledAsync(id, false);
        Assert.Null((await Start()).BeginSend("x"));
        Assert.DoesNotContain(AssemblyLoadContext.All, c => c.Name == "plugin:" + id);
    });

    [Fact]
    public Task The_first_send_waits_for_activation_so_the_hook_applies() => Sta.Run(async () =>
    {
        await InstallAndStart(entryType: "SlowHookPlugin");
        var (ws, tab, _) = await Open(null);
        await tab.SendCoreAsync(null);
        Assert.Equal("t", _server.Requests.Single().Headers["X-Order"]);
        await ws.FlushOnExit();
    });

    [Fact]
    public Task A_plugin_that_fails_to_activate_does_not_stop_the_send() => Sta.Run(async () =>
    {
        await InstallAndStart(entryType: "ThrowingPlugin");
        var (ws, tab, _) = await Open(null);
        Assert.Equal(200, (await tab.SendCoreAsync(null))!.Response!.StatusCode);
        Assert.Contains("did not run", ws.Console.Visible.Single(e => e.Level == ConsoleLevel.Error).Text);
        await ws.FlushOnExit();
    });

    [Fact]
    public Task A_hanging_activation_can_be_cancelled_and_then_ends_at_its_budget() => Sta.Run(async () =>
    {
        await InstallAndStart(entryType: "HangingPlugin");
        var (ws, tab, _) = await Open(null);

        var clock = Stopwatch.StartNew();
        var cancelled = tab.SendCoreAsync(null);
        await Task.Delay(300);
        Assert.True(tab.IsSending); // the UI thread is free meanwhile
        tab.CancelCommand.Execute(null);
        Assert.Equal(RequestRunner.CancelledMessage, (await cancelled)!.Error);
        Assert.Empty(_server.Requests);
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));

        var run = await tab.SendCoreAsync(null); // joins the same activation
        Assert.Equal(200, run!.Response!.StatusCode);
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(16));
        Assert.Single(ws.Console.Visible, e => e.Text.Contains("did not run", StringComparison.Ordinal));
        await ws.FlushOnExit();
    });

    [Fact]
    public Task A_file_body_is_described_and_still_streams_whole() => Sta.Run(async () =>
    {
        await InstallAndStart();
        var path = Path.Combine(_folder.Path, "photo.bin");
        File.WriteAllText(path, "file contents");
        var (ws, tab, _) = await Open("see", r =>
        {
            r.Body.Mode = BodyMode.Binary;
            r.Body.FilePath = path;
        });

        var run = await tab.SendCoreAsync(null);

        var sent = _server.Requests.Single();
        Assert.Equal("file photo.bin", sent.Headers["X-Seen-Streamed"]);
        Assert.Equal("", sent.Headers["X-Seen-Body"]);
        Assert.Equal("file contents", sent.Body);
        Assert.Equal("file photo.bin", run!.Response!.SentBody);
        await ws.FlushOnExit();
    });

    [Fact]
    public Task A_multipart_body_is_described_keeps_its_boundary_and_can_be_replaced_or_removed() => Sta.Run(async () =>
    {
        await InstallAndStart();
        var (ws, tab, _) = await Open("see", r =>
        {
            r.Body.Mode = BodyMode.FormData;
            r.Body.Form = [new() { Key = "a", Value = "one" }, new() { Key = "b", Value = "two" }];
        });

        await tab.SendCoreAsync(null);
        var sent = _server.Requests[^1];
        Assert.Equal("multipart/form-data, 2 parts", sent.Headers["X-Seen-Streamed"]);
        Assert.Equal("", sent.Headers["X-Seen-Body"]);
        Assert.StartsWith("multipart/form-data; boundary=", sent.Headers["Content-Type"]);
        Assert.Contains("one", sent.Body);
        Assert.Contains("two", sent.Body);

        tab.Headers.Single(h => h.Key == "X-Hook-Mode").Value = "rewrite";
        await tab.SendCoreAsync(null);
        Assert.Equal("rewritten", _server.Requests[^1].Body);

        tab.Headers.Single(h => h.Key == "X-Hook-Mode").Value = "no-body";
        await tab.SendCoreAsync(null);
        Assert.Equal("", _server.Requests[^1].Body);
        await ws.FlushOnExit();
    });

    [Fact]
    public Task A_wrong_content_length_from_a_hook_cannot_fail_the_send() => Sta.Run(async () =>
    {
        await InstallAndStart();
        var (ws, tab, _) = await Open("wrong-length");
        Assert.Equal(200, (await tab.SendCoreAsync(null))!.Response!.StatusCode);
        Assert.Equal("longer than it says", _server.Requests.Single().Body);
        await ws.FlushOnExit();
    });

    [Fact]
    public Task A_query_api_key_stays_out_of_the_shown_url_when_a_hook_rewrites_it() => Sta.Run(async () =>
    {
        await InstallAndStart();
        var (ws, tab, _) = await Open("rewrite", r =>
            r.Auth = new() { Type = AuthType.ApiKey, Values = { [AuthKeys.Key] = "apikey", [AuthKeys.Value] = "{{token}}", [AuthKeys.In] = "query" } });

        var run = await tab.SendCoreAsync(null);

        Assert.Equal($"/items?apikey={Secret}&signed=1", _server.Requests.Single().Path);
        Assert.DoesNotContain(Secret, run!.Response!.RequestUrl);
        Assert.EndsWith("&signed=1", run.Response.RequestUrl);
        await ws.FlushOnExit();
    });

    [Fact]
    public Task Only_the_tabs_own_send_runs_hooks_not_collection_runs_or_a_scripts_send() => Sta.Run(async () =>
    {
        await InstallAndStart();
        var (ws, tab, saved) = await Open(null, r => r.Scripts.PreRequest = """pf.sendRequest(pf.variables.get("base") + "/from-script", () => {});""");

        await tab.SendCoreAsync(null);
        Assert.Null(_server.Requests.Single(r => r.Path == "/from-script").Headers["X-Order"]);
        Assert.Equal("t", _server.Requests.Single(r => r.Path == "/items").Headers["X-Order"]);

        var count = _server.Requests.Count;
        var summary = await new CollectionRunner(ws.Runner).RunAsync(saved.Parent!, ws.CreateVariableContext(saved));
        Assert.Equal(0, summary.Errors);
        var run = _server.Requests.Skip(count).ToList();
        Assert.Contains(run, r => r.Path == "/items");
        Assert.All(run, r => Assert.Null(r.Headers["X-Order"]));
        await ws.FlushOnExit();
    });

    [Fact]
    public Task An_unattended_hook_also_runs_in_collection_runs_and_monitors_and_its_failure_is_an_error() => Sta.Run(async () =>
    {
        await InstallAndStart(contributions: """{ "requestHooks": [{ "id": "hook", "title": "Test hook", "unattended": true }] }""");
        var (ws, _, saved) = await Open(null);
        var run = await ws.RunFolderAsync(saved.Parent!, null, new(), CancellationToken.None);
        Assert.Equal((0, "t"), (run.Errors, Assert.Single(_server.Requests).Headers["X-Order"]));

        var monitor = ws.Store.CreateMonitor(ws.Workspace, "M", saved.Collection!.Id);
        monitor.Enabled = false; // run by hand only
        using var scheduler = MonitorScheduler.Start(ws, null, () => null);
        Assert.Equal(0, (await scheduler.RunNowAsync(monitor))!.Errors);
        Assert.Equal((2, "t"), (_server.Requests.Count, _server.Requests[1].Headers["X-Order"]));

        saved.Headers.Add(new() { Key = "X-Hook-Mode", Value = "throw" });
        ws.Store.Save(saved);
        var failed = (await scheduler.RunNowAsync(monitor))!;
        Assert.Equal((1, 200), (failed.Errors, failed.Results[0].Status));
        Assert.Contains("went without its change", failed.Results[0].Error);
        Assert.DoesNotContain(Secret, failed.Results[0].Error);
        await ws.FlushOnExit();
    });

    [Fact]
    public Task After_response_hears_what_was_sent_and_what_came_back_without_holding_the_send() => Sta.Run(async () =>
    {
        var id = NewId();
        var service = await InstallAndStart(id);
        var (ws, tab, _) = await Open("rewrite");
        await tab.SendCoreAsync(null);
        var mark = Path.Combine(service.Catalog.DataFolder(id), "after.txt");
        var clock = Stopwatch.StartNew();
        while (!File.Exists(mark) && clock.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
        await Task.Delay(100);
        Assert.Equal("PUT 200 ok", File.ReadAllText(mark));
        await ws.FlushOnExit();
    });

    /// <summary>Records every request, whole.</summary>
    internal sealed class Recorder : IDisposable
    {
        readonly HttpListener _listener = new();
        readonly List<Received> _requests = [];

        public Recorder()
        {
            using var free = new TcpListener(IPAddress.Loopback, 0);
            free.Start();
            Url = $"http://localhost:{((IPEndPoint)free.LocalEndpoint).Port}";
            free.Stop();
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        public string Url { get; }

        public IReadOnlyList<Received> Requests
        {
            get { lock (_requests) return [.. _requests]; }
        }

        async Task LoopAsync()
        {
            try
            {
                while (true)
                {
                    var context = await _listener.GetContextAsync();
                    using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                    var received = new Received(context.Request.HttpMethod, context.Request.RawUrl!, context.Request.Headers, await reader.ReadToEndAsync());
                    lock (_requests) _requests.Add(received);
                    await context.Response.OutputStream.WriteAsync(received.Path.StartsWith("/echo", StringComparison.Ordinal) ? Encoding.UTF8.GetBytes(received.Body) : "ok"u8.ToArray());
                    context.Response.Close();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
        }

        public void Dispose() => _listener.Close();
    }

    internal sealed record Received(string Method, string Path, System.Collections.Specialized.NameValueCollection Headers, string Body);
}
