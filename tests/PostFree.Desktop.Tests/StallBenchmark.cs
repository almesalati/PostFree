using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using LibGit2Sharp;
using PostFree.Core.Git;
using PostFree.Core.Import;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>
/// Worst UI-thread stall per scenario on a 5,000-request workspace, driven at view-model level on an STA dispatcher with the
/// <see cref="Perf"/> watchdog. Explicit (minutes, needs the generated workspace): <c>dotnet test --project tests/PostFree.Desktop.Tests -- --explicit only</c>.
/// Source: PF_BENCH_WS (default D:\MyWork\pf-perf\big-ws, made by gen.py); results are appended to PF_BENCH_OUT (default bench.txt next to it).
/// Views are not loaded, so layout/render cost is not included: the --perf-auto GUI run covers that.
/// </summary>
public sealed class StallBenchmark
{
    static readonly GitAuthor Author = new("bench", "bench@localhost");
    readonly ConcurrentDictionary<string, double> _worst = new();
    readonly List<string> _lines = [];
    volatile string _scenario = "setup";

    [Fact(Explicit = true)]
    public Task WorstStallPerScenario() => Sta.Run(async () =>
    {
        var source = Environment.GetEnvironmentVariable("PF_BENCH_WS") ?? @"D:\MyWork\pf-perf\big-ws";
        Assert.True(Directory.Exists(source), $"{source} missing: run gen.py");
        var scratch = Path.Combine(Path.GetTempPath(), "pf-bench", Guid.NewGuid().ToString("N"));
        var root = Path.Combine(scratch, "ws");
        await Task.Run(() => CopyWorkspace(source, root));
        var bigBody = await File.ReadAllBytesAsync(Path.Combine(source, "..", "serve", "big.json"), TestContext.Current.CancellationToken);
        using var server = Serve(bigBody);
        var postman = Path.Combine(scratch, "large.postman_collection.json");
        await Task.Run(() => WriteLargePostmanCollection(root, postman));

        Perf.StartWatchdog(Dispatcher.CurrentDispatcher, ms => _worst.AddOrUpdate(_scenario, ms, (_, w) => Math.Max(w, ms)), thresholdMs: 0);
        WorkspaceViewModel ws = null!;
        try
        {
            await Measure("open workspace", async () => ws = new WorkspaceViewModel(await Task.Run(() => WorkspaceViewModel.Load(root))));
            ws.SelectedEnvironment = ws.Workspace.Environments.Single(); // {{baseUrl}}
            await ws.AttachGitAsync(new ServerSession(new AppSettings { GitName = Author.Name, GitEmail = Author.Email })); // initial commit of 5k files, off-thread

            await Measure("expand all", () =>
            {
                foreach (var n in ws.Roots) Expand(n);
                return Task.CompletedTask;
            });
            await Measure("search", async () =>
            {
                ws.SearchText = "Request 17";
                await Task.Delay(500);
                ws.SearchText = "";
                await Task.Delay(500);
            });
            await Measure("tab switch", async () =>
            {
                foreach (var r in ws.Workspace.AllItems().OfType<RequestItem>().Where(r => r.Name != "big").Take(10).ToList()) ws.Open(r);
                for (var i = 0; i < 20; i++)
                {
                    ws.SelectedTab = ws.Tabs[ws.Tabs.Count - 1 - i % 6];
                    await Sta.Idle();
                }
            });
            await Measure("10 MB response", async () =>
            {
                ws.Open(ws.Workspace.AllItems().OfType<RequestItem>().First(r => r.Name == "big"));
                var tab = (RequestTabViewModel)ws.SelectedTab!;
                await tab.SendCommand.ExecuteAsync(null);
                Assert.Equal(200, tab.Response?.Data?.StatusCode);
            });
            await Measure("collection run (500 requests)", async () =>
            {
                var runner = new CollectionRunnerViewModel(ws, Collection(ws, "Collection 2"));
                await runner.RunCommand.ExecuteAsync(null);
                Assert.Equal(500, runner.Results.Count(r => r.StatusCode == 200));
            });
            await Measure("sync (pull 500 changed, 100 new)", async () =>
            {
                await Task.Run(() => PushTeammateChanges(ws, scratch));
                await ws.RunGitAsync(g => g.Sync(Author));
                await ws.ReloadFromDiskAsync();
            });
            await Measure("import Postman collection (5,000 requests)", () => ws.ImportFilesAsync([postman]));
            await Measure("duplicate 500-request collection", () => ws.DuplicateAsync(Collection(ws, "Collection 3")));
            await Measure("rename 500-request collection", () => ws.RenameAsync(Collection(ws, "Collection 5"), "Renamed 5"));
            await Measure("move 25-request folder", () =>
                ws.DropAsync(Collection(ws, "Collection 7").Folders[0], Collection(ws, "Collection 8"), before: false));
            await Measure("delete 500-request collection", () => ws.DeleteCoreAsync(Collection(ws, "Collection 4")));
            await Measure("monitor run (500 requests)", async () =>
            {
                using var scheduler = MonitorScheduler.Start(ws, null, () => null);
                var monitor = ws.Store.CreateMonitor(ws.Workspace, "Bench", Collection(ws, "Collection 6").Id);
                monitor.EnvironmentId = ws.Workspace.Environments.Single().Id;
                var run = await scheduler.RunNowAsync(monitor);
                Assert.Equal(500, run?.Results.Count(r => r.Status == 200));
            });
            await Measure("close (session + commit flush)", () =>
            {
                ws.Changed("bench");
                return ws.CloseAsync();
            });
        }
        finally
        {
            var output = Environment.GetEnvironmentVariable("PF_BENCH_OUT") ?? Path.Combine(source, "..", "bench.txt");
            var label = Environment.GetEnvironmentVariable("PF_BENCH_LABEL") ?? "";
            await File.AppendAllLinesAsync(output, [$"== {DateTime.Now:yyyy-MM-dd HH:mm} {label}", .. _lines]);
            try { await Task.Run(() => TempWorkspace.DeleteTree(scratch)); }
            catch (IOException) { /* temp */ }
        }
    });

    async Task Measure(string name, Func<Task> scenario)
    {
        await Sta.Idle(300); // the previous scenario's tail stays with it
        _scenario = name;
        var sw = Stopwatch.StartNew();
        await scenario();
        var elapsed = sw.Elapsed.TotalMilliseconds;
        await Sta.Idle(2500); // debounced follow-ups (session save, auto-commit) count too
        _scenario = "between";
        var worst = _worst.GetValueOrDefault(name);
        _lines.Add($"{name,-46} worst stall {worst,6:0} ms   (took {elapsed:0} ms)");
        TestContext.Current.TestOutputHelper?.WriteLine(_lines[^1]);
    }

    static Folder Collection(WorkspaceViewModel ws, string name) => ws.Workspace.Collections.First(c => c.Name == name);

    static void Expand(TreeNodeViewModel node)
    {
        node.IsExpanded = true;
        foreach (var c in node.Children) Expand(c);
    }

    static void CopyWorkspace(string from, string to)
    {
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(from, dir);
            if (!rel.StartsWith(".git", StringComparison.Ordinal) && !rel.StartsWith(".postfree", StringComparison.Ordinal))
                Directory.CreateDirectory(Path.Combine(to, rel));
        }
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(from, file);
            if (!rel.StartsWith(".git", StringComparison.Ordinal) && !rel.StartsWith(".postfree", StringComparison.Ordinal))
                File.Copy(file, Path.Combine(to, rel));
        }
        File.WriteAllText(Path.Combine(to, ".gitignore"), ".postfree/\n");
    }

    /// <summary>All ten collections as folders of one Postman collection.</summary>
    static void WriteLargePostmanCollection(string root, string path)
    {
        var ws = new WorkspaceStore(root).Load();
        var items = new JsonArray();
        foreach (var c in ws.Collections)
        {
            var exported = JsonNode.Parse(PostmanConverter.ExportCollection(c))!;
            items.Add(new JsonObject { ["name"] = c.Name, ["item"] = exported["item"]!.DeepClone() });
        }
        var collection = new JsonObject
        {
            ["info"] = new JsonObject { ["name"] = "Large import", ["schema"] = "https://schema.getpostman.com/json/collection/v2.1.0/collection.json" },
            ["item"] = items,
        };
        File.WriteAllText(path, collection.ToJsonString());
    }

    /// <summary>A bare remote, our first push, then a teammate clone that edits 500 requests, adds 100, and pushes.</summary>
    static void PushTeammateChanges(WorkspaceViewModel ws, string scratch)
    {
        var bare = Path.Combine(scratch, "remote.git");
        Repository.Init(bare, isBare: true);
        using (var repo = new Repository(bare)) repo.Refs.UpdateTarget("HEAD", "refs/heads/main"); // like the server's repos
        var mine = new GitSync(ws.Workspace.Root);
        mine.SetRemote(bare);
        mine.Sync(Author);

        var theirs = GitSync.Clone(bare, Path.Combine(scratch, "teammate"));
        var store = new WorkspaceStore(theirs.Root);
        var model = store.Load();
        var c1 = model.Collections.First(c => c.Name == "Collection 1");
        foreach (var r in c1.Folders.SelectMany(f => f.Requests))
        {
            r.Url += "&changed=1";
            store.Save(r);
        }
        for (var i = 0; i < 100; i++) store.CreateRequest(c1.Folders[i % c1.Folders.Count], $"New {i}");
        theirs.CommitAll("Teammate edits", new GitAuthor("mate", "mate@localhost"));
        theirs.Sync(new GitAuthor("mate", "mate@localhost"));
    }

    /// <summary>Serves /big.json (10 MB) and anything else as a small JSON on localhost:5099, like pf-perf/serve.</summary>
    static IDisposable? Serve(byte[] big)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add("http://localhost:5099/");
        try { listener.Start(); }
        catch (HttpListenerException) { return null; } // pf-perf/serve already listens there
        byte[] small = """{"ok":true,"items":[1,2,3]}"""u8.ToArray();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                _ = Task.Run(async () =>
                {
                    var body = ctx.Request.Url!.AbsolutePath.EndsWith("big.json", StringComparison.Ordinal) ? big : small;
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = body.Length;
                    try { await ctx.Response.OutputStream.WriteAsync(body); ctx.Response.Close(); }
                    catch (HttpListenerException) { /* client went away */ }
                });
            }
        });
        return listener;
    }
}
