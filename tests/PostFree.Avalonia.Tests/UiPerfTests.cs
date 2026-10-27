using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// UI timings on the headless platform (Skia rendering), skipped by default. Run in Release:
/// dotnet test --project tests/PostFree.Avalonia.Tests -c Release -- --explicit only --filter-class *UiPerfTests
/// Each line is wall time from the action to the next rendered frame and the worst UI-thread stall (input latency) on the way.
/// </summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class UiPerfTests
{
    static void Report(string line)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        Console.WriteLine(line);
    }

    /// <summary>2,000 requests in 100 folders over 4 collections, an environment and <c>{{vars}}</c> everywhere.</summary>
    public static string Generate(string root)
    {
        var ws = WorkspaceStore.Create(root, "Perf");
        var store = new WorkspaceStore(root);
        var env = store.CreateEnvironment(ws, "Staging");
        env.Variables = [new() { Key = "baseUrl", Value = "http://127.0.0.1:1" }, new() { Key = "userId", Value = "7" }, new() { Key = "token", Value = "t" }];
        store.Save(env);
        var n = 0;
        for (var c = 0; c < 4; c++)
        {
            var col = store.CreateCollection(ws, $"Collection {c}");
            col.Variables.Add(new KeyValue { Key = "apiVersion", Value = "v1" });
            store.Save(col);
            List<Folder> folders = [];
            for (var f = 0; f < 25; f++)
            {
                var parent = f == 0 ? col : folders[(f - 1) / 3];
                var folder = store.CreateFolder(parent, $"Folder {c}-{f}");
                folders.Add(folder);
                for (var r = 0; r < 20; r++, n++)
                {
                    var req = store.CreateRequest(folder, $"Request {n}");
                    req.Method = n % 3 == 0 ? "POST" : "GET";
                    req.Url = "{{baseUrl}}/api/{{apiVersion}}/users/{{userId}}/orders?page=" + n;
                    req.Headers = [new() { Key = "Accept", Value = "application/json" }, new() { Key = "Authorization", Value = "Bearer {{token}}" }];
                    req.Body = new RequestBody { Mode = BodyMode.Json, Raw = $$$"""{"id": {{{n}}}, "user": "{{userId}}", "tags": ["a", "b"]}""" };
                    store.Save(req);
                }
            }
        }
        return root;
    }

    /// <summary>Generates the workspace into POSTFREE_PERF_WORKSPACE (for startup runs of the real app).</summary>
    [Fact(Explicit = true)]
    public void Generate_perf_workspace()
    {
        var root = Environment.GetEnvironmentVariable("POSTFREE_PERF_WORKSPACE") ?? throw new InvalidOperationException("set POSTFREE_PERF_WORKSPACE");
        Generate(root);
    }

    // ---- measurement ----

    static readonly ConcurrentQueue<double> Stalls = new();
    static bool _watching;

    static async Task Settle(Window? window, int frames = 3)
    {
        for (var i = 0; i < frames; i++)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (window is not null) AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    static async Task<double> Measure(string name, Window? window, Func<Task> action, int frames = 3)
    {
        await Settle(window, 1);
        Stalls.Clear();
        var t = Stopwatch.GetTimestamp();
        await action();
        await Settle(window, frames);
        var ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
        var worst = Stalls.IsEmpty ? 0 : Stalls.Max();
        Report($"UIPERF {name,-48} {ms,8:0.0} ms   worst stall {worst,6:0} ms");
        return ms;
    }

    static Task<double> Measure(string name, Window window, Action action, int frames = 3) =>
        Measure(name, window, () => { action(); return Task.CompletedTask; }, frames);

    /// <summary>Per-keystroke: average and worst over the typed text.</summary>
    static async Task Typing(string name, Window window, Action<char> type, string text)
    {
        await Settle(window, 1);
        Stalls.Clear();
        var times = new List<double>();
        foreach (var ch in text)
        {
            var t = Stopwatch.GetTimestamp();
            type(ch);
            await Settle(window, 1);
            times.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
        }
        var worst = Stalls.IsEmpty ? 0 : Stalls.Max();
        Report($"UIPERF {name,-48} {times.Average(),8:0.0} ms/key (max {times.Max():0.0})   worst stall {worst,6:0} ms");
    }

    /// <summary>
    /// Repeated runs of the sidebar and tab-rebuild paths, with p50 / p90 / max of the worst UI step per run (one run is too noisy):
    /// expand all / collapse all over every collection, the sidebar following tab switches into another collection (all expanded),
    /// and showing a tab whose view was evicted (outside the built window).
    /// </summary>
    [Fact(Explicit = true)]
    public Task Sidebar_and_evicted_tab_paths() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-uiperf-" + Guid.NewGuid().ToString("N"));
        Generate(root);
        if (!_watching)
        {
            _watching = true;
            Perf.StartWatchdog(Dispatcher.UIThread, Stalls.Enqueue, 0, 2);
        }
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var vm = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(vm, settings) { Width = 1400, Height = 900 };
        window.Show();
        await Settle(window, 6);
        await vm.OpenRecentCommand.ExecuteAsync(root);
        var ws = vm.Workspace!;
        await Settle(window, 6);

        async Task<List<double>> Runs(string name, int count, Func<int, Task> action, int frames = 6)
        {
            List<double> worst = [], wall = [], mb = [];
            int gen0 = GC.CollectionCount(0), gen2 = GC.CollectionCount(2);
            var pause = GC.GetTotalPauseDuration();
            for (var i = 0; i < count; i++)
            {
                await Settle(window, 2);
                Stalls.Clear();
                var bytes = GC.GetTotalAllocatedBytes();
                var t = Stopwatch.GetTimestamp();
                await action(i);
                await Settle(window, frames);
                wall.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                mb.Add((GC.GetTotalAllocatedBytes() - bytes) / 1048576.0);
                worst.Add(Stalls.IsEmpty ? 0 : Stalls.Max());
            }
            worst.Sort();
            mb.Sort();
            Report($"UIPERF {name,-44} worst UI step p50 {worst[count / 2],5:0} p90 {worst[count * 9 / 10],5:0} max {worst[^1],5:0} ms; "
                + $"wall p50 {wall.Order().ElementAt(count / 2),5:0} ms; alloc p50 {mb[count / 2],5:0.0} MB/run; "
                + $"GCs gen0 {GC.CollectionCount(0) - gen0} gen2 {GC.CollectionCount(2) - gen2}, paused {(GC.GetTotalPauseDuration() - pause).TotalMilliseconds:0} ms");
            return worst;
        }

        ws.Sidebar.SelectCollection(null);
        await Settle(window, 6);
        await Runs("expand all / collapse all (all collections)", 20, i =>
        {
            (i % 2 == 0 ? ws.Sidebar.ExpandAllCommand : ws.Sidebar.CollapseAllCommand).Execute(null);
            return Task.CompletedTask;
        });

        var requests = ws.Workspace.AllItems().OfType<RequestItem>().ToList();
        ws.Open(requests[0]);
        ws.Open(requests[^1]);
        await Settle(window, 6);
        var (a, b) = (ws.Tabs[^2], ws.Tabs[^1]);
        ws.Sidebar.SelectCollection(requests[^1].Collection);
        ws.Sidebar.ExpandAllCommand.Execute(null);
        await Settle(window, 6);
        await Runs("tab switch, sidebar follows (all expanded)", 40, i =>
        {
            ws.SelectedTab = i % 2 == 0 ? a : b;
            return Task.CompletedTask;
        });

        // 12 more tabs, each shown: the first ones fall out of the built window.
        foreach (var r in requests.Skip(100).Take(12))
        {
            ws.Open(r);
            await Settle(window, 6);
        }
        var tabs = ws.Tabs.ToList();
        await Runs("tab switch to an evicted tab (view rebuilt)", 14, i =>
        {
            ws.SelectedTab = tabs[i % tabs.Count]; // 14 tabs, window of 8: each is evicted again by the time it comes round
            return Task.CompletedTask;
        }, 12);
        window.Close();
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    });

    /// <summary>The perf log's lines so far: flushes the background writer, then reads alongside its open handle.</summary>
    internal static List<string> LogLines(string log)
    {
        Perf.Flush();
        if (!File.Exists(log)) return [];
        using var reader = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        List<string> lines = [];
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }

    static T Find<T>(Visual root, Func<T, bool>? where = null) where T : Visual =>
        root.GetVisualDescendants().OfType<T>().First(c => where?.Invoke(c) ?? true);

    static string Json(int bytes)
    {
        var sb = new StringBuilder(bytes + 256).Append('[');
        for (var i = 0; sb.Length < bytes; i++)
            sb.Append(i == 0 ? "" : ",").Append($$$"""{"id":{{{i}}},"name":"user {{{i}}}","email":"user{{{i}}}@example.com","active":{{{(i % 2 == 0 ? "true" : "false")}}},"tags":["a","b","c"],"address":{"street":"{{{i}}} Main St","city":"Springfield","zip":"{{{10000 + i}}}"}}""");
        return sb.Append(']').ToString();
    }

    [Fact(Explicit = true)]
    public Task Ui_paths_on_2000_requests() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-uiperf-" + Guid.NewGuid().ToString("N"));
        var log = root + "-perf.log";
        Environment.SetEnvironmentVariable("POSTFREE_PERF_LOG", log);
        Perf.Init(["--perf"]);
        Generate(root);
        // A "feature" branch that differs in 340 requests: 300 changed, 20 deleted, 20 added.
        {
            var author = new PostFree.Core.Git.GitAuthor("Perf", "perf@example.com");
            var git = PostFree.Core.Git.GitSync.Init(root, author);
            git.CreateBranch("feature");
            var store = new WorkspaceStore(root);
            var all = store.Load().AllItems().OfType<RequestItem>().ToList();
            foreach (var r in all.Take(300)) { r.Url += "&feature=1"; store.Save(r); }
            foreach (var r in all.Skip(300).Take(20)) File.Delete(r.Path);
            for (var i = 0; i < 20; i++) store.CreateRequest(all[0].Parent!, "Feature " + i);
            git.CommitAll("feature work", author);
            git.Checkout("main");
        }
        if (!_watching)
        {
            _watching = true;
            Perf.StartWatchdog(Dispatcher.UIThread, Stalls.Enqueue, 16, 2);
        }
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var vm = new MainViewModel(settings, new ServerSession(settings));
        MainWindow window = null!;
        await Measure("window built and shown (shell after first frame)", window, async () =>
        {
            window = new MainWindow(vm, settings) { Width = 1400, Height = 900 };
            window.Show();
            await Settle(window);
            while (window.GetVisualDescendants().OfType<DockShell>().FirstOrDefault() is null) await Task.Delay(5);
        });

        await Settle(window, 6);
        {
            var plain = new TextBox();
            var cal = new Window { Width = 1400, Height = 900, Content = new StackPanel { Children = { plain } } };
            cal.Show();
            await Settle(cal, 3);
            plain.Focus();
            await Typing("calibration: plain TextBox typing (1400x900)", cal, ch => cal.KeyTextInput(ch.ToString()), "abcdefghijkl");
            cal.Close();
        }
        await Measure("calibration: idle, 1 frame", window, () => { }, 1);
        await Measure("calibration: idle, 3 frames", window, () => { }, 3);
        await Measure("calibration: idle, 6 frames", window, () => { }, 6);
        await Measure("open workspace (2,000 requests)", window, () => vm.OpenRecentCommand.ExecuteAsync(root));
        var ws = vm.Workspace!;
        ws.SelectedEnvironment = ws.EnvironmentOptions[^1];
        await Measure("show all collections", window, () => ws.Sidebar.SelectCollection(null));
        await Measure("expand all folders", window, () => ws.Sidebar.ExpandAllCommand.Execute(null));
        await Measure("collapse all folders", window, () => ws.Sidebar.CollapseAllCommand.Execute(null));
        await Measure("expand all folders (again)", window, () => ws.Sidebar.ExpandAllCommand.Execute(null));

        var query = "";
        await Typing("sidebar filter typing (incl. 150 ms debounce)", window, ch =>
        {
            ws.SearchText = query += ch;
        }, "request 15");
        await Task.Delay(300);
        await Settle(window);
        await Measure("sidebar filter clear", window, async () => { ws.SearchText = ""; await Task.Delay(200); });

        var requests = ws.Workspace.AllItems().OfType<RequestItem>().ToList();
        if (Environment.GetEnvironmentVariable("POSTFREE_PERF_LOOP") == "open")
        {
            var mark = LogLines(log).Count();
            for (var i = 0; i < 15; i++)
            {
                await Measure("tab open (loop, new tab)", window, () => ws.Open(requests[100 + i]), 8);
                if (i % 3 == 2) foreach (var t in ws.Tabs.ToList()) await ws.CloseTabAsync(t);
            }
            foreach (var line in LogLines(log).Skip(mark).Where(l => l.Contains("tab open") || l.Contains("stall"))) Report("PERFLOG " + line);
            return;
        }
        await Measure("tab open (first request view)", window, () => ws.Open(requests[0]), 6);
        await Measure("tab open (second)", window, () => ws.Open(requests[1]), 6);
        for (var i = 2; i < 20; i++) ws.Open(requests[i * 37]);
        await Settle(window, 6);
        while (ws.Git is null) await Task.Delay(20);
        await Settle(window, 3);
        {
            var mark = LogLines(log).Count();
            foreach (var branch in new[] { "feature", "main", "feature", "main" })
                await Measure($"branch switch → {branch} (2,000 requests, 340 differ)", window, async () => Assert.True(await ws.SwitchBranchAsync(branch)), 3);
            foreach (var line in LogLines(log).Skip(mark).Where(l => l.Contains("branch") || l.Contains("reload") || l.Contains("stall")))
                Report("PERFLOG " + line);
        }
        if (Environment.GetEnvironmentVariable("POSTFREE_PERF_LOOP") == "branch") return;
        // POSTFREE_PERF_LOOP=<scenario>: repeat one path 30 times and stop, for a focused dotnet-trace.
        var loop = Environment.GetEnvironmentVariable("POSTFREE_PERF_LOOP");
        if (loop == "follow")
        {
            var a = ws.Tabs.First(t => t.Item is RequestItem r && r.Collection == requests[0].Collection);
            ws.Open(requests[^1]);
            var b = ws.SelectedTab!;
            ws.Sidebar.SelectCollection(requests[^1].Collection);
            ws.Sidebar.ExpandAllCommand.Execute(null);
            await Settle(window, 6);
            var mark = LogLines(log).Count();
            for (var i = 0; i < 50; i++) await Measure("tab switch, sidebar follows (loop)", window, () => ws.SelectedTab = i % 2 == 0 ? a : b, 6);
            foreach (var line in LogLines(log).Skip(mark).Where(l => l.Contains("sidebar") || l.Contains("stall"))) Report("PERFLOG " + line);
            var tree = Find<ListBox>(window, l => l.Name == "Tree");
            Report($"UIPERF sidebar rows {ws.Sidebar.Rows.Count}, realized {tree.GetRealizedContainers().Count()}, list height {tree.Bounds.Height}");
            return;
        }
        if (loop == "switch")
        {
            for (var i = 0; i < 30; i++)
            {
                await Measure("tab switch (loop)", window, () => ws.SelectedTab = ws.Tabs[i % 2 == 0 ? 3 : 10], 6);
            }
            foreach (var line in LogLines(log).Where(l => l.Contains("tab switch"))) Report("PERFLOG " + line);
            return;
        }
        if (loop == "palette")
        {
            vm.Palette.Open(PaletteMode.Requests);
            await Settle(window, 3);
            for (var i = 0; i < 30; i++) await Measure("palette (loop)", window, () => vm.Palette.Query = i % 2 == 0 ? "req 1" : "req 15", 1);
            return;
        }
        // Tabs[^3] was opened late (pre-built at idle); Tabs[3] and [10] fell out of the window of built views (built when shown).
        await Measure("tab switch (first show of a background tab)", window, () => ws.SelectedTab = ws.Tabs[^3], 6);
        await Measure("tab switch (first show, outside the built window)", window, () => ws.SelectedTab = ws.Tabs[3], 6);
        await Measure("tab switch (first show, outside, another)", window, () => ws.SelectedTab = ws.Tabs[10], 6);
        await Measure("tab switch (repeat)", window, () => ws.SelectedTab = ws.Tabs[3], 6);
        await Measure("tab switch (repeat, another)", window, () => ws.SelectedTab = ws.Tabs[10], 6);
        // The sidebar follows the tab into its collection: every folder expanded, tabs in two collections (500 rows each).
        {
            var a = ws.Tabs.First(t => t.Item is RequestItem r && r.Collection == requests[0].Collection);
            ws.Open(requests[^1]);
            var b = ws.SelectedTab!;
            await Settle(window, 6);
            ws.Sidebar.SelectCollection(requests[^1].Collection);
            ws.Sidebar.ExpandAllCommand.Execute(null);
            await Settle(window, 6);
            for (var i = 0; i < 4; i++)
                await Measure($"tab switch, sidebar follows ({(i < 2 ? "first" : "repeat")}, all expanded)", window, () => ws.SelectedTab = i % 2 == 0 ? a : b, 6);
            ws.Sidebar.SelectCollection(null);
            await ws.CloseTabAsync(b);
            ws.SelectedTab = ws.Tabs[10]; // the typing below goes to this one
            await Settle(window, 6);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Report($"UIPERF 20 tabs open: managed {GC.GetTotalMemory(true) / 1048576.0:0.0} MB, working set {Process.GetCurrentProcess().WorkingSet64 / 1048576.0:0.0} MB");

        // Typing with variable highlighting.
        var tab = (RequestTabViewModel)ws.SelectedTab!;
        var view = Find<RequestView>(window, v => v.DataContext == tab);
        var url = Find<UrlBox>(view);
        url.Focus();
        url.CaretIndex = url.Text?.Length ?? 0;
        await Typing("typing in URL box", window, ch => window.KeyTextInput(ch.ToString()), "&q={{userId}}x");
        if (loop == "url")
        {
            var mark = LogLines(log).Count();
            for (var i = 0; i < 3; i++) await Typing("typing in URL box (loop)", window, ch => window.KeyTextInput(ch.ToString()), "abcdefghijklmnopqrst");
            foreach (var line in LogLines(log).Skip(mark)) Report("PERFLOG " + line);
            return;
        }

        tab.SubTab = 1; // Headers
        await Settle(window, 6);
        var grid = view.GetVisualDescendants().OfType<KeyValueGrid>().First(g => g.IsEffectivelyVisible);
        var cell = grid.GetVisualDescendants().OfType<TextBox>().First(b => b.IsEffectivelyVisible);
        cell.Focus();
        await Typing("typing in key-value grid", window, ch => window.KeyTextInput(ch.ToString()), "X-{{token}}y");

        tab.SubTab = 2; // Body
        await Settle(window, 6);
        if (view.GetVisualDescendants().OfType<TextEditor>().FirstOrDefault(e => e.IsEffectivelyVisible) is { } body)
        {
            body.TextArea.Focus();
            body.TextArea.Caret.Offset = body.Document.TextLength;
            await Typing("typing in body editor", window, ch => window.KeyTextInput(ch.ToString()), " {{userId}}abc");
        }
        else Report("UIPERF typing in body editor: editor not found");

        // Responses.
        foreach (var size in new[] { 1, 10 })
        {
            var bytes = Encoding.UTF8.GetBytes(Json(size * 1024 * 1024));
            var data = new ResponseData(200, "OK", [new("Content-Type", "application/json")], bytes, TimeSpan.FromMilliseconds(5), "application/json");
            var ui = Thread.CurrentThread;
            var sw = Stopwatch.StartNew();
            var response = await Task.Run(() => new ResponseViewModel(data, null, [], [], ui));
            Report($"UIPERF {size} MB response view-model (pool)                {sw.Elapsed.TotalMilliseconds,8:0.0} ms");
            response.BodyView = ResponseViewModel.PrettyView;
            await Measure($"{size} MB JSON response rendered (pretty)", window, () => tab.Response = response, 6);
            await Measure($"{size} MB JSON response → raw", window, () => response.BodyView = ResponseViewModel.RawView, 6);
            await Measure($"{size} MB JSON response → tree", window, async () =>
            {
                response.BodyView = ResponseViewModel.TreeView;
                await Task.Delay(50);
                await Settle(window);
                await Task.Delay(50);
            }, 6);
            response.BodyView = ResponseViewModel.PrettyView;
        }
        tab.Response = null;

        // Send round trip on localhost.
        using var listener = new HttpListener();
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var body16k = Encoding.UTF8.GetBytes(Json(16 * 1024));
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch (Exception) { return; }
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(body16k);
                ctx.Response.Close();
            }
        });
        tab.Url = $"http://localhost:{port}/users/{{{{userId}}}}";
        await tab.SendCommand.ExecuteAsync(null);
        await Settle(window);
        var sends = new List<double>();
        for (var i = 0; i < 10; i++)
            sends.Add(await Measure("send round trip (16 KB JSON, localhost)", window, () => tab.SendCommand.ExecuteAsync(null), 3));
        Report($"UIPERF send round trip median                          {sends.Order().ElementAt(5),8:0.0} ms");
        listener.Stop();

        // Command palette over 2,000 requests.
        vm.Palette.Open(PaletteMode.Requests);
        await Settle(window, 3);
        var pq = "";
        await Typing("command palette typing", window, ch => vm.Palette.Query = pq += ch, "req 15 ord");
        vm.Palette.IsOpen = false;

        // Leaks: tabs, Preferences window.
        List<WeakReference> refs = [];
        for (var round = 0; round < 3; round++)
        {
            foreach (var r in requests.Skip(500 + round * 20).Take(20)) ws.Open(r);
            await Settle(window, 6);
            foreach (var t in ws.Tabs.OfType<RequestTabViewModel>().Where(t => requests.IndexOf((RequestItem)t.Item!) >= 500).ToList())
            {
                refs.Add(new(t));
                if (window.GetVisualDescendants().OfType<RequestView>().FirstOrDefault(v => v.DataContext == t) is { } v) refs.Add(new(v));
                await ws.CloseTabAsync(t);
            }
            await Settle(window, 3);
        }
        var prefs = vm.Find(MainViewModel.PreferencesPath)!;
        for (var i = 0; i < 3; i++)
        {
            prefs.Command!.Execute(prefs.Parameter);
            await Settle(window, 3);
            var shown = (Dictionary<object, Window>)typeof(Ui).GetField("Shown", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            foreach (var w in shown.Values.OfType<PreferencesWindow>().ToList())
            {
                refs.Add(new(w));
                w.Close();
            }
            await Settle(window, 3);
        }
        for (var i = 0; i < 3; i++)
        {
            await Settle(window, 2);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Report($"UIPERF leak check: {refs.Count(r => r.IsAlive)} of {refs.Count} closed tabs/views/windows still alive: "
            + string.Join(", ", refs.Where(r => r.IsAlive).Select(r => r.Target?.GetType().Name).GroupBy(n => n).Select(g => $"{g.Key} x{g.Count()}")));

        foreach (var line in LogLines(log)) Report("PERFLOG " + line);
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    });
}

[Collection(nameof(SmokeTests))]
public sealed class ControlCostTests
{
    /// <summary>First-layout cost of the controls a request tab is made of: 10 of each, attached to a shown window, measured and arranged.</summary>
    [Fact(Explicit = true)]
    public Task Control_first_layout_costs() => Sta.Run(async () =>
    {
        var window = new Window { Width = 1400, Height = 900 };
        window.Show();
        await Sta.Idle();
        (string Name, Func<Control> Create)[] kinds =
        [
            ("TextBlock", () => new TextBlock { Text = "x" }),
            ("Button", () => new Button { Content = "x" }),
            ("TextBox", () => new TextBox()),
            ("UrlBox", () => new UrlBox()),
            ("ComboBox editable", () => new ComboBox { IsEditable = true }),
            ("FAInfoBar (closed)", () => new FluentAvalonia.UI.Controls.FAInfoBar()),
            ("SymbolIcon", () => new FluentIcons.Avalonia.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Send }),
            ("CheckBox", () => new CheckBox()),
            ("TabControl x7", () => new TabControl { ItemsSource = Enumerable.Range(0, 7).Select(i => new TabItem { Header = "Tab " + i }).ToList() }),
            ("CodeEditor", () => new CodeEditor()),
            ("KeyValueGrid", () => new KeyValueGrid()),
            ("RequestBreadcrumb", () => new RequestBreadcrumb()),
            ("ResponseView", () => new ResponseView()),
            ("RequestView", () => new RequestView()),
            ("RequestView (again)", () => new RequestView()),
        ];
        foreach (var (name, create) in kinds)
        {
            var panel = new StackPanel();
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < 10; i++) panel.Children.Add(create());
            var built = sw.Elapsed.TotalMilliseconds;
            window.Content = panel;
            window.UpdateLayout();
            Console.WriteLine($"COST {name,-22} build {built / 10,6:0.00} ms  build+style+layout {sw.Elapsed.TotalMilliseconds / 10,6:0.00} ms each");
            window.Content = null;
            await Sta.Idle();
        }
        window.Close();
    });
}

/// <summary>Diff views on the headless platform: a 25k-line file diff, the inline / side-by-side toggle and a 500-file change list.</summary>
[Collection(nameof(SmokeTests))]
public sealed class DiffPerfTests
{
    [Fact(Explicit = true)]
    public Task Diff_view_paths() => Sta.Run(async () =>
    {
        AppSettings.Current = new AppSettings();
        var stalls = new ConcurrentQueue<double>();
        Perf.StartWatchdog(Dispatcher.UIThread, stalls.Enqueue, 0, 2);
        var oldLines = Enumerable.Range(0, 25_000).Select(i => $$"""  "user{{i}}": { "active": true },""").ToArray();
        var newLines = (string[])oldLines.Clone();
        for (var i = 10; i < newLines.Length; i += 40) newLines[i] = newLines[i].Replace("true", "false");
        var (oldText, newText) = (string.Join("\n", oldLines) + "\n", string.Join("\n", newLines) + "\n");
        var window = new Window { Width = 1400, Height = 900 };
        window.Show();
        await Sta.Idle();

        async Task Measure(string name, Action action)
        {
            await Sta.Idle();
            stalls.Clear();
            var sw = Stopwatch.StartNew();
            action();
            for (var i = 0; i < 4; i++) { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
            var worst = stalls.IsEmpty ? 0 : stalls.Max();
            var line = $"UIPERF {name,-48} {sw.Elapsed.TotalMilliseconds,8:0.0} ms   worst UI step {worst,6:0} ms";
            TestContext.Current.TestOutputHelper?.WriteLine(line);
            Console.WriteLine(line);
        }

        for (var round = 0; round < 4; round++)
        {
            var vm = await Task.Run(() => DiffViewModel.Build(oldText, newText));
            var view = new DiffView();
            window.Content = view;
            await Sta.Idle();
            await Measure($"diff shown ({(oldText.Length + newText.Length) / 1048576.0:0.0} MB, {vm.Rows.Count:N0} rows)", () => view.DataContext = vm);
            await Measure("diff → inline / side by side", () => vm.Inline = !vm.Inline);
            await Measure("diff → inline / side by side (back)", () => vm.Inline = !vm.Inline);
        }

        var changes = Enumerable.Range(0, 500).Select(i => new PostFree.Core.Git.FileChange($"collections/c/folder {i / 20}/request {i}.req.json", null,
            (PostFree.Core.Git.FileChangeKind)(i % 3))).ToList();
        for (var round = 0; round < 4; round++)
        {
            var changesVm = new ChangesViewModel("Perf", new(() => Task.FromResult<IReadOnlyList<PostFree.Core.Git.FileChange>>(changes),
                _ => Task.FromResult<(string?, string?)>(("a\n", "b\n"))));
            window.Content = new ChangesView { DataContext = changesVm };
            await Sta.Idle();
            await Measure("change list shown (500 files)", () => _ = changesVm.LoadAsync());
        }
        window.Close();
    });
}
