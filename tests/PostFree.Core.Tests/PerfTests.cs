using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PostFree.Core.Git;
using PostFree.Core.Http;
using PostFree.Core.Mocks;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;
using PostFree.Core.Text;

namespace PostFree.Core.Tests;

/// <summary>Benchmarks, skipped by default. Run: dotnet test --project tests/PostFree.Core.Tests -- --explicit only</summary>
public sealed class PerfTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-perf-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    static void Report(string name, TimeSpan elapsed, int ops = 1)
    {
        var line = ops == 1
            ? $"PERF {name}: {elapsed.TotalMilliseconds:0.0} ms"
            : $"PERF {name}: {elapsed.TotalMilliseconds:0.0} ms total, {elapsed.TotalMilliseconds * 1000 / ops:0.00} us/op";
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        Console.WriteLine(line);
    }

    static TimeSpan Time(Action action)
    {
        var sw = Stopwatch.StartNew();
        action();
        return sw.Elapsed;
    }

    static RequestItem RealisticRequest(Folder parent, int i) => new()
    {
        Name = $"Request {i}",
        Seq = i,
        Method = i % 3 == 0 ? "POST" : "GET",
        Url = "{{baseUrl}}/api/v1/users/{{userId}}/orders?page=" + i,
        Parent = parent,
        Headers =
        [
            new() { Key = "Accept", Value = "application/json" },
            new() { Key = "Authorization", Value = "Bearer {{token}}" },
            new() { Key = "X-Request-Id", Value = "{{$guid}}" },
            new() { Key = "X-Trace", Value = "trace-" + i, Enabled = false, Description = "debug only" },
        ],
        Body = new RequestBody
        {
            Mode = BodyMode.Json,
            Raw = $$$"""{"id": {{{i}}}, "name": "item {{{i}}}", "tags": ["a", "b", "c"], "nested": {"x": 1, "y": [1, 2, 3], "note": "{{{"lorem ipsum ".PadRight(200, 'x')}}}"}}""",
        },
        Scripts = new ScriptSet
        {
            PreRequest = "pf.environment.set('ts', Date.now());\npf.request.headers.add({ key: 'X-Ts', value: String(pf.environment.get('ts')) });",
            Test = "pf.test('status ok', () => pf.response.to.have.status(200));\npf.test('has id', () => pf.expect(pf.response.json()).to.have.property('id'));",
        },
        Examples =
        [
            new()
            {
                Name = "OK",
                Headers = [new() { Key = "Content-Type", Value = "application/json" }],
                Body = $$"""{"id": {{i}}, "status": "shipped", "items": [{"sku": "A-1", "qty": 2}, {"sku": "B-2", "qty": 1}], "total": 42.5}""",
            },
        ],
    };

    /// <summary>5,000 requests in 200 folders (4 collections, each a 50-folder tree), 25 requests per folder.</summary>
    static void Generate(string root) => Generate(root, 50, 25, rename: true);

    static void Generate(string root, int foldersPerCollection, int requestsPerFolder, bool rename)
    {
        Directory.CreateDirectory(Path.Combine(root, "collections"));
        File.WriteAllText(Path.Combine(root, ".gitignore"), WorkspaceStore.LocalDir + "/\n");
        Put(Path.Combine(root, WorkspaceStore.WorkspaceFile), new WorkspaceInfo { Name = "Perf" });
        var n = 0;
        for (var c = 0; c < 4; c++)
        {
            var col = NewFolder(Path.Combine(root, "collections"), $"Collection {c}", c);
            col.Variables.Add(new KeyValue { Key = "baseUrl", Value = "http://api.test" });
            Put(Path.Combine(col.Path, WorkspaceStore.FolderFile), col);
            List<Folder> folders = [];
            for (var f = 0; f < foldersPerCollection; f++)
            {
                var parent = f == 0 ? col : folders[(f - 1) / 3]; // ~4 levels deep
                var folder = NewFolder(parent.Path, $"Folder {c}-{f}", f);
                folders.Add(folder);
                AddRequests(folder, requestsPerFolder, ref n);
            }
            if (c == 0 && rename) AddRequests(NewFolder(col.Path, "Rename me", 99), 100, ref n);
        }
        // Back-date so git sees settled (non-racy) files, like a real workspace.
        var past = DateTime.UtcNow.AddHours(-1);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, past);
    }

    /// <summary>Same settings as WorkspaceStore.Json but a separate instance, so the store's first Load stays cold.</summary>
    static readonly JsonSerializerOptions GenJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    static void Put(string path, object value) => File.WriteAllText(path, JsonSerializer.Serialize(value, value.GetType(), GenJson) + "\n");

    static Folder NewFolder(string dir, string name, int seq)
    {
        var folder = new Folder { Name = name, Seq = seq, Path = Path.Combine(dir, name) };
        Directory.CreateDirectory(folder.Path);
        Put(Path.Combine(folder.Path, WorkspaceStore.FolderFile), folder);
        return folder;
    }

    static void AddRequests(Folder folder, int count, ref int n)
    {
        for (var r = 0; r < count; r++)
        {
            var req = RealisticRequest(folder, n++);
            Put(Path.Combine(folder.Path, req.Name + WorkspaceStore.RequestExt), req);
        }
    }

    [Fact(Explicit = true)]
    public void Workspace_load_save_rename_and_git()
    {
        Report("generate 5,100 requests / 201 folders", Time(() => Generate(_root)));
        var store = new WorkspaceStore(_root);

        Workspace ws = null!;
        Report("Load (cold, first in process)", Time(() => ws = store.Load()));
        Assert.Equal(5100, ws.AllItems().OfType<RequestItem>().Count());
        Report("Load (warm, best of 5)", Enumerable.Range(0, 5).Min(_ => Time(() => store.Load())));

        var one = ws.Collections[1].Folders[0].Requests[3];
        one.Url += "&changed=1";
        Report("Save one request (first)", Time(() => store.Save(one)));
        var saves = Time(() => { for (var i = 0; i < 200; i++) { one.Seq = i % 2 == 0 ? 3 : 4; store.Save(one); } });
        Report("Save one request (changed, x200)", saves, 200);
        var same = Time(() => { for (var i = 0; i < 200; i++) store.Save(one); });
        Report("Save one request (unchanged, x200)", same, 200);

        var renameMe = ws.Collections[0].Folders.Single(f => f.Name == "Rename me");
        Report("Rename folder with 100 children", Time(() => store.Rename(renameMe, "Renamed")));

        GitSync git = null!;
        Report("GitSync.Init (initial commit of everything)", Time(() => git = GitSync.Init(_root, new("Perf", "perf@example.com"))));
        var target = ws.Collections[2].Folders[0].Requests[5];
        Report("GitSync.CommitAll after one-file change (best of 3)", Enumerable.Range(0, 3).Min(i =>
        {
            target.Url += "&v=" + i;
            store.Save(target);
            return Time(() => Assert.NotNull(git.CommitAll("one change", new("Perf", "perf@example.com"))));
        }));
        Report("GitSync.CommitAll with nothing changed", Time(() => Assert.Null(git.CommitAll("noop", new("Perf", "perf@example.com")))));
        var rel = Path.GetRelativePath(_root, target.Path);
        Report("GitSync.History(path)", Time(() => Assert.Equal(4, git.History(rel).Count))); // initial + 3 edits
    }

    /// <summary>2,000 requests in 100 folders: the first commit of a workspace, a later one, and a clone of it.</summary>
    [Fact(Explicit = true)]
    public void Git_init_commit_and_clone_2000()
    {
        var ws = Path.Combine(_root, "ws");
        Generate(ws, 25, 20, rename: false);
        var author = new GitAuthor("Perf", "perf@example.com");
        GitSync git = null!;
        Report("GitSync.Init, 2,000 requests (initial commit)", Time(() => git = GitSync.Init(ws, author)));
        using (var repo = new LibGit2Sharp.Repository(ws))
        {
            Assert.Equal(2000, repo.Index.Count(e => e.Path.EndsWith(WorkspaceStore.RequestExt, StringComparison.Ordinal)));
            Assert.DoesNotContain(repo.RetrieveStatus(new LibGit2Sharp.StatusOptions()), e => e.State != LibGit2Sharp.FileStatus.Ignored);
        }
        var store = new WorkspaceStore(ws);
        var one = store.Load().Collections[1].Folders[0].Requests[3];
        Report("GitSync.CommitAll after one-file change (best of 3)", Enumerable.Range(0, 3).Min(i =>
        {
            one.Url += "&v=" + i;
            store.Save(one);
            return Time(() => Assert.NotNull(git.CommitAll("one change", author)));
        }));
        Report("GitSync.CommitAll with nothing changed", Time(() => Assert.Null(git.CommitAll("noop", author))));

        var remote = Path.Combine(_root, "remote.git");
        LibGit2Sharp.Repository.Init(remote, isBare: true);
        using (var bare = new LibGit2Sharp.Repository(remote)) bare.Refs.UpdateTarget("HEAD", "refs/heads/main");
        git.SetRemote(remote);
        Report("GitSync.Sync (first push, 2,000 requests)", Time(() => Assert.True(git.Sync(author).Pushed)));
        var clone = Path.Combine(_root, "clone");
        Report("GitSync.Clone, 2,000 requests", Time(() => GitSync.Clone(remote, clone)));
        using (var repo = new LibGit2Sharp.Repository(clone))
            Assert.DoesNotContain(repo.RetrieveStatus(new LibGit2Sharp.StatusOptions()), e => e.State != LibGit2Sharp.FileStatus.Ignored);
        Assert.Equal(File.ReadAllBytes(one.Path), File.ReadAllBytes(Path.Combine(clone, Path.GetRelativePath(ws, one.Path))));
    }

    /// <summary>The plugin catalog at app start: with nothing installed it must cost next to nothing, and 50 manifests must stay well under a frame.</summary>
    [Fact(Explicit = true)]
    public void Plugin_startup_scan()
    {
        var none = new Core.Plugins.PluginCatalog(Path.Combine(_root, "none"));
        Report("Plugin startup, no plugins folder, first call", Time(() => none.StartupAsync().GetAwaiter().GetResult()));
        Report("Plugin startup, no plugins folder (x1000)", Time(() =>
        {
            for (var i = 0; i < 1000; i++) none.StartupAsync().GetAwaiter().GetResult();
        }), 1000);
        Assert.False(Directory.Exists(none.Root));
        Report("Plugin startup, what --plugin-dev adds without the flag (x1000)", Time(() =>
        {
            for (var i = 0; i < 1000; i++) Core.Plugins.PluginDevelopment.CleanUp(Core.Plugins.PluginDevelopment.RootFor(none.Root));
        }), 1000);

        var root = Path.Combine(_root, "plugins");
        var state = new StringBuilder("""{ "plugins": {""");
        for (var i = 0; i < 50; i++)
        {
            var id = $"com.example.plugin{i}";
            var folder = Path.Combine(root, id, "1.0.0");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "plugin.json"), PluginTestKit.Manifest(id: id, contributions: PluginTestKit.AllContributions));
            File.WriteAllText(Path.Combine(folder, "PostFree.Plugins.TestPlugin.dll"), "stub");
            state.Append(i == 0 ? "" : ",").Append($$"""  "{{id}}": { "enabled": true, "activeVersion": "1.0.0" }""");
        }
        File.WriteAllText(Path.Combine(root, "state.json"), state.Append("} }").ToString());

        var catalog = new Core.Plugins.PluginCatalog(root);
        IReadOnlyList<Core.Plugins.PluginEntry> entries = [];
        Report("Plugin startup, 50 manifests, first call (cold)", Time(() => entries = catalog.StartupAsync().GetAwaiter().GetResult().Entries));
        Assert.Equal(50, entries.Count);
        Assert.All(entries, e => Assert.Equal(Core.Plugins.PluginState.Enabled, e.State));
        Report("Plugin startup, 50 manifests (warm, best of 20)", Enumerable.Range(0, 20).Min(_ => Time(() => catalog.StartupAsync().GetAwaiter().GetResult())));
        Report("Plugin scan only, 50 manifests (warm, best of 20)", Enumerable.Range(0, 20).Min(_ => Time(() => catalog.ScanAsync().GetAwaiter().GetResult())));
    }

    /// <summary>Switching between branches that differ in 340 of 2,000 requests (300 changed, 20 deleted, 20 added).</summary>
    [Fact(Explicit = true)]
    public void Git_branch_switch_2000()
    {
        var ws = Path.Combine(_root, "ws");
        Generate(ws, 25, 20, rename: false);
        var author = new GitAuthor("Perf", "perf@example.com");
        var git = GitSync.Init(ws, author);
        git.CreateBranch("feature");
        var store = new WorkspaceStore(ws);
        var requests = store.Load().AllItems().OfType<RequestItem>().ToList();
        foreach (var r in requests.Take(300)) { r.Url += "&feature=1"; store.Save(r); }
        foreach (var r in requests.Skip(300).Take(20)) File.Delete(r.Path);
        var folder = requests[0].Parent!;
        for (var i = 0; i < 20; i++) store.CreateRequest(folder, "Feature " + i);
        Assert.NotNull(git.CommitAll("feature work", author));
        var featureBytes = File.ReadAllBytes(requests[0].Path);

        Report("GitSync.Checkout main (first)", Time(() => git.Checkout("main")));
        Assert.False(File.Exists(Path.Combine(folder.Path, "Feature 0" + WorkspaceStore.RequestExt)));
        Report("GitSync.Checkout feature", Time(() => git.Checkout("feature")));
        Report("GitSync.Checkout main / feature (best of 3)", Enumerable.Range(0, 6).Min(i => Time(() => git.Checkout(i % 2 == 0 ? "main" : "feature"))));
        Assert.Equal("feature", git.CurrentBranch);
        Assert.Equal(featureBytes, File.ReadAllBytes(requests[0].Path));
        Assert.True(File.Exists(Path.Combine(folder.Path, "Feature 0" + WorkspaceStore.RequestExt)));
        Assert.False(File.Exists(requests[300].Path));
        requests[5].Url += "&after=1";
        store.Save(requests[5]);
        Report("GitSync.CommitAll after the switch (one change)", Time(() => Assert.NotNull(git.CommitAll("after", author))));
        using var repo = new LibGit2Sharp.Repository(ws);
        Assert.DoesNotContain(repo.RetrieveStatus(new LibGit2Sharp.StatusOptions()), e => e.State != LibGit2Sharp.FileStatus.Ignored);
    }

    sealed class FakeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id": 1, "name": "ann", "tags": ["a", "b"]}""", Encoding.UTF8, "application/json"),
            });
    }

    /// <summary>One send through the engine and through the runner, with no plugin hook: time and bytes allocated per send, against a handler that answers at once.</summary>
    [Fact(Explicit = true)]
    public async Task Send_path_per_request()
    {
        var col = new Folder { Name = "C" };
        var request = RealisticRequest(col, 1);
        request.Scripts = new ScriptSet();
        col.Requests.Add(request);
        var vars = new VariableContext { Collection = { ["baseUrl"] = "http://api.test", ["userId"] = "7", ["token"] = "t" } };
        var engine = new HttpEngine(new CookieContainer(), new FakeHandler());
        var runner = new RequestRunner(engine);
        var ct = TestContext.Current.CancellationToken;

        async Task Round(string name, int ops, Func<Task> send)
        {
            for (var i = 0; i < 2000; i++) await send();
            var (best, bytes) = (TimeSpan.MaxValue, long.MaxValue);
            for (var round = 0; round < 30; round++)
            {
                var before = GC.GetTotalAllocatedBytes(precise: true);
                var sw = Stopwatch.StartNew();
                for (var i = 0; i < ops; i++) await send();
                var elapsed = sw.Elapsed;
                bytes = Math.Min(bytes, (GC.GetTotalAllocatedBytes(precise: true) - before) / ops);
                if (elapsed < best) best = elapsed;
            }
            Report($"{name} (best of 30, {bytes} bytes/op)", best, ops);
        }

        await Round("HttpEngine.SendAsync", 1000, () => engine.SendAsync(request, vars, ct));
        await Round("RequestRunner.RunAsync", 500, () => runner.RunAsync(request, vars, ct));
    }

    [Fact(Explicit = true)]
    public async Task Collection_run_with_scripts()
    {
        var col = new Folder { Name = "C", Scripts = { PreRequest = "pf.variables.set('run', 'yes');", Test = "pf.test('col', () => pf.expect(1).to.equal(1));" } };
        col.Variables.Add(new KeyValue { Key = "baseUrl", Value = "http://api.test" });
        for (var i = 0; i < 200; i++)
        {
            var r = RealisticRequest(col, i);
            r.Body.Mode = BodyMode.Json;
            col.Requests.Add(r);
        }
        static VariableContext Vars() => new() { Collection = { ["baseUrl"] = "http://api.test", ["userId"] = "7", ["token"] = "t" } };
        var runner = new CollectionRunner(new RequestRunner(new HttpEngine(new CookieContainer(), new FakeHandler())));
        var ct = TestContext.Current.CancellationToken;

        CollectionRunSummary first = null!;
        var sw = Stopwatch.StartNew();
        first = await runner.RunAsync(col, Vars(), ct: ct);
        Report("Collection run 200 requests (first)", sw.Elapsed, 200);
        Assert.Equal(0, first.Errors);
        Assert.Equal(0, first.FailedTests);
        Assert.Equal(600, first.TotalTests);

        var best = TimeSpan.MaxValue;
        for (var i = 0; i < 5; i++)
        {
            sw.Restart();
            Assert.Equal(0, (await runner.RunAsync(col, Vars(), ct: ct)).Errors);
            best = sw.Elapsed < best ? sw.Elapsed : best;
        }
        Report("Collection run 200 requests (warm, best of 5)", best, 200);
    }

    [Fact(Explicit = true)]
    public void Script_engine_per_script_cost()
    {
        var engine = new ScriptEngine(new HttpEngine(new CookieContainer(), new FakeHandler()));
        var folder = new Folder { Name = "C" };
        var response = new ResponseData(200, "OK", [new("Content-Type", "application/json")], """{"id": 1, "name": "ann"}"""u8.ToArray(), TimeSpan.FromMilliseconds(5), "application/json");
        var ct = TestContext.Current.CancellationToken;
        (string Name, string Script, bool Post)[] cases =
        [
            ("variables only", "pf.variables.set('run', 'yes');", false),
            ("request header", "pf.request.headers.add({ key: 'X-Ts', value: '1' });", false),
            ("response test", "pf.test('status ok', () => pf.response.to.have.status(200));", true),
            ("CryptoJS HMAC", "pf.variables.set('sig', CryptoJS.HmacSHA256('msg', 'key').toString(CryptoJS.enc.Base64));", false),
        ];
        ScriptContext Ctx(bool post) => new(new VariableContext(), RealisticRequest(folder, 1)) { Response = post ? response : null };
        foreach (var c in cases)
            for (var i = 0; i < 2000; i++) Assert.Null(engine.Run(c.Script, Ctx(c.Post), ct));
        // Interleaved rounds, so tiering and GC phases hit every case alike.
        var best = cases.Select(_ => TimeSpan.MaxValue).ToArray();
        for (var round = 0; round < 30; round++)
            for (var n = 0; n < cases.Length; n++)
            {
                var c = cases[n];
                var t = Time(() => { for (var i = 0; i < 300; i++) engine.Run(c.Script, Ctx(c.Post), ct); });
                if (t < best[n]) best[n] = t;
            }
        for (var n = 0; n < cases.Length; n++) Report($"Script {cases[n].Name} (best of 30)", best[n], 300);
    }

    /// <summary>Minified JSON of user objects, about <paramref name="bytes"/> long.</summary>
    static string UsersJson(int bytes)
    {
        var sb = new StringBuilder(bytes + 256).Append('[');
        for (var i = 0; sb.Length < bytes; i++)
            sb.Append(i == 0 ? "" : ",").Append($$$"""{"id":{{{i}}},"name":"user {{{i}}}","email":"user{{{i}}}@example.com","active":{{{(i % 2 == 0 ? "true" : "false")}}},"tags":["a","b","c"],"address":{"street":"{{{i}}} Main St","city":"Springfield","zip":"{{{10000 + i}}}"}}""");
        return sb.Append(']').ToString();
    }

    /// <summary>Typing a JSONPath filter over a 10 MB body: each settled query is one evaluation.</summary>
    [Fact(Explicit = true)]
    public void Json_filter_queries_on_10MB()
    {
        var json = UsersJson(10 * 1024 * 1024);
        string[] queries = ["$[0]", "$[0].address", "$[0].address.city", "$[?@.id < 3].name", "$[5].tags"];
        JsonFilter.Apply(json, "$[1]");
        Report("JsonFilter.Apply 10 MB, 5 queries (best of 3)", Enumerable.Range(0, 3).Min(_ => Time(() =>
        {
            foreach (var q in queries) JsonFilter.Apply(json, q);
        })), queries.Length);
        Report("JsonFilter.Parse once + Apply(root) 10 MB, 5 queries (best of 3)", Enumerable.Range(0, 3).Min(_ => Time(() =>
        {
            var root = JsonFilter.Parse(json);
            foreach (var q in queries) JsonFilter.Apply(root, q);
        })), queries.Length);
        var parsed = JsonFilter.Parse(json);
        Report("JsonFilter.Apply(root) 10 MB, one query, body parsed (best of 3)", Enumerable.Range(0, 3).Min(_ => Time(() => JsonFilter.Apply(parsed, "$[5].tags"))));
        Assert.Equal("\"Springfield\"", JsonFilter.Apply(json, "$[0].address.city"));
    }

    /// <summary>Recording a send in the response history and listing it again (what every send does, off the UI thread).</summary>
    [Fact(Explicit = true)]
    public void Response_history_add_and_list()
    {
        var body = Encoding.UTF8.GetBytes(UsersJson(1000 * 1024)); // under MaxBodyBytes: kept whole
        var response = new ResponseData(200, "OK", [new("Content-Type", "application/json"), new("X-Request-Id", "abc")], body, TimeSpan.FromMilliseconds(12), "application/json");
        var history = new ResponseHistory(_root, 25);
        var id = Guid.NewGuid();
        for (var i = 0; i < 25; i++) history.Add(id, "GET", "http://api.test/users", response);
        Report("ResponseHistory.Add 1 MB JSON (best of 10)", Enumerable.Range(0, 10).Min(_ => Time(() => history.Add(id, "GET", "http://api.test/users", response))));
        Report("ResponseHistory.List 25 x 1 MB (best of 5)", Enumerable.Range(0, 5).Min(_ => Time(() => Assert.Equal(25, history.List(id).Count))));
        var list = history.List(id);
        Report("ResponseHistory.Load 1 MB (best of 5)", Enumerable.Range(0, 5).Min(_ => Time(() => Assert.Equal(body, history.Load(id, list[3])!.ToResponse().Body))));
        Report($"  (entry file {new FileInfo(Directory.EnumerateFiles(Path.Combine(_root, WorkspaceStore.LocalDir, "responses", id.ToString("N"))).First()).Length / 1024} KB)", TimeSpan.Zero);
    }

    [Fact(Explicit = true)]
    public void Prompt_scan_100k_without_prompts()
    {
        var col = new Folder { Name = "C" };
        var req = RealisticRequest(col, 1);
        req.Body.Mode = BodyMode.Json;
        req.Body.Raw = string.Concat(Enumerable.Repeat("""{"name": "{{$randomFullName}}", "tags": ["a", "b"]},""", 300)); // ~15 KB
        var vars = new VariableContext { Collection = { ["baseUrl"] = "http://api.test", ["userId"] = "7", ["token"] = "t" } };
        for (var i = 0; i < 1000; i++) Prompts.Find(req, vars);
        long allocated = 0;
        Report("Prompts.Find x100k (no prompts, 15 KB body)", Time(() =>
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100_000; i++) Prompts.Find(req, vars);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }), 100_000);
        Assert.Equal(0, allocated);
    }

    [Fact(Explicit = true)]
    public void Variable_resolve_100k()
    {
        var vars = new VariableContext();
        vars.Environment["baseUrl"] = "http://api.test";
        vars.Environment["userId"] = "42";
        vars.Collection["token"] = "abc";
        const string plain = "application/json; charset=utf-8", templ = "{{baseUrl}}/api/v1/users/{{userId}}/orders", unknown = "{{nope}}/x";

        for (var i = 0; i < 1000; i++) { vars.Resolve(plain); vars.Resolve(templ); vars.Resolve(unknown); }
        Report("Resolve x100k (no {{)", Time(() => { for (var i = 0; i < 100_000; i++) vars.Resolve(plain); }), 100_000);
        Report("Resolve x100k (2 vars)", Time(() => { for (var i = 0; i < 100_000; i++) vars.Resolve(templ); }), 100_000);
        Report("Resolve x100k (unknown var)", Time(() => { for (var i = 0; i < 100_000; i++) vars.Resolve(unknown); }), 100_000);
        Assert.Equal("http://api.test/api/v1/users/42/orders", vars.Resolve(templ));
        Assert.Equal(unknown, vars.Resolve(unknown));
    }

    [Fact(Explicit = true)]
    public void Mock_match_100k_against_2000_examples()
    {
        var col = new Folder { Name = "C" };
        for (var i = 0; i < 1000; i++)
        {
            var r = new RequestItem { Name = "R" + i, Method = i % 2 == 0 ? "GET" : "POST", Url = $"{{{{baseUrl}}}}/api/res{i}/:id/items", Parent = col };
            r.Examples.Add(new ResponseExample { Name = "OK", Status = 200, Body = "{}" });
            r.Examples.Add(new ResponseExample { Name = "Missing", Status = 404, Body = "{}" });
            col.Requests.Add(r);
        }
        var matcher = new MockMatcher(col);
        Func<string, string?> noHeaders = _ => null;
        Assert.Equal(200, matcher.Match("GET", "/api/res500/7/items", noHeaders).Status);

        var elapsed = Time(() =>
        {
            for (var i = 0; i < 100_000; i++) matcher.Match("GET", $"/api/res{i % 1000}/7/items?x=1", noHeaders);
        });
        Report("MockMatcher x100k (2,000 examples)", elapsed, 100_000);
    }

    [Fact(Explicit = true)]
    public void Git_diff_of_a_2000_file_change_set()
    {
        Generate(_root);
        var author = new GitAuthor("Perf", "perf@example.com");
        GitSync git = null!;
        Report("(setup) Init 5,100-request workspace", Time(() => git = GitSync.Init(_root, author)));
        git.CreateBranch("feature");
        var files = Directory.EnumerateFiles(Path.Combine(_root, "collections"), "*" + WorkspaceStore.RequestExt, SearchOption.AllDirectories).ToList();
        for (var i = 0; i < 1800; i++) File.AppendAllText(files[i], " \n");
        for (var i = 1800; i < 2000; i++) File.Move(files[i], files[i].Replace(WorkspaceStore.RequestExt, " moved" + WorkspaceStore.RequestExt));
        IReadOnlyList<FileChange> working = [];
        Report("Diff(main, working tree) 2,000 changes", Time(() => working = git.Diff("main")));
        Report($"  ({working.Count} entries, {working.Count(c => c.Kind == FileChangeKind.Renamed)} renames)", TimeSpan.Zero);
        git.CommitAll("2,000 changes", author);
        Report("Diff(main, feature) 2,000 changes (first)", Time(() => Assert.Equal(2000, git.Diff("main", "feature").Count)));
        var changes = git.Diff("main", "feature", mergeBase: true);
        Assert.Equal(200, changes.Count(c => c.Kind == FileChangeKind.Renamed));
        Report("Diff(main, feature, mergeBase) 2,000 changes (best of 3)",
            Enumerable.Range(0, 3).Min(_ => Time(() => git.Diff("main", "feature", mergeBase: true))));
        Report("PreviewMerge 2,000 changes", Time(() => Assert.True(git.PreviewMerge("feature", "main").CanFastForward)));
    }

    [Fact(Explicit = true)]
    public void Text_diff_of_a_1MB_file()
    {
        var random = new Random(1);
        var lines = Enumerable.Range(0, 22_000).Select(i => $"    \"field{i}\": \"{new string((char)('a' + i % 26), random.Next(10, 50))}\",").ToList();
        var oldText = string.Join("\n", lines);
        for (var i = 0; i < 200; i++) lines[random.Next(lines.Count)] = $"    \"changed{i}\": {i},";
        for (var i = 0; i < 50; i++) lines.Insert(random.Next(lines.Count), "    \"inserted\": true,");
        var newText = string.Join("\n", lines);
        Assert.InRange(oldText.Length, 1_000_000, 1_500_000);
        TextDiff.Lines("a\nb", "a\nc");

        IReadOnlyList<DiffHunk> hunks = [];
        Report("TextDiff.Lines 1 MB, 250 scattered edits (best of 5)", Enumerable.Range(0, 5).Min(_ => Time(() => hunks = TextDiff.Lines(oldText, newText))));
        var addedLines = hunks.Sum(h => h.Lines.Count(l => l.Kind == DiffLineKind.Added));
        Report($"  ({hunks.Count} hunks, {addedLines} added lines)", TimeSpan.Zero);
        Assert.InRange(addedLines, 200, 250);
        Report("TextDiff.Lines 1 MB, identical", Time(() => Assert.Empty(TextDiff.Lines(oldText, oldText))));
        var other = string.Join("\n", Enumerable.Range(0, 22_000).Select(i => $"    \"other{i}\": {i},"));
        Report("TextDiff.Lines 1 MB vs completely different", Time(() => TextDiff.Lines(oldText, other)));
        var pair = hunks.SelectMany(h => h.Rows()).First(r => r.IsModified);
        Report("TextDiff.Words x10k", Time(() => { for (var i = 0; i < 10_000; i++) TextDiff.Words(pair.Old!.Text, pair.New!.Text); }), 10_000);
    }
}
