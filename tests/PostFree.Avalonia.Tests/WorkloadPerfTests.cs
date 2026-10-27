using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// Heavy workloads on the 2,000-request workspace, headless with Skia, skipped by default. Run in Release:
/// dotnet test --project tests/PostFree.Avalonia.Tests -c Release -- --explicit only --filter-class *WorkloadPerfTests
/// "longest UI step" is the worst wait of a probe posted to the UI thread every 2 ms at Input priority (the input latency).
/// </summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class WorkloadPerfTests
{
    static void Report(string line)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        Console.WriteLine(line);
        if (Environment.GetEnvironmentVariable("POSTFREE_WORKLOAD_LOG") is { Length: > 0 } log) File.AppendAllText(log, line + Environment.NewLine);
    }

    /// <summary>Worst wait of a no-op posted to the UI thread, polled from a background thread.</summary>
    sealed class Probe : IDisposable
    {
        volatile bool _stop;
        double _max;

        public Probe() => new Thread(() =>
        {
            while (!_stop)
            {
                var t = Stopwatch.GetTimestamp();
                Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Input).GetTask().Wait();
                var ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                if (ms > _max) _max = ms;
                Thread.Sleep(2);
            }
        }) { IsBackground = true }.Start();

        public double TakeMax()
        {
            var max = _max;
            _max = 0;
            return max;
        }

        public void Dispose() => _stop = true;
    }

    /// <summary>PF_GCDIAG: every GC with its generation, type, reason and pause (GCStart to RestartEEEnd), from the runtime's events.</summary>
    sealed class GcLog : System.Diagnostics.Tracing.EventListener
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Lines = new();
        public DateTime Start = DateTime.UtcNow;
        DateTime _suspend;
        string _gc = "";

        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime")
                EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Informational, (System.Diagnostics.Tracing.EventKeywords)1);
        }

        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
        {
            switch (e.EventId) // 9 GCSuspendEEBegin, 1 GCStart, 3 GCRestartEEEnd
            {
                case 9: _suspend = e.TimeStamp; break; // events arrive late and batched: use their own time stamps
                case 1: _gc = $"gen{e.Payload![1]} reason {e.Payload[2]} type {e.Payload[3]}"; break;
                case 3:
                    var ms = (e.TimeStamp - _suspend).TotalMilliseconds;
                    if (ms > 5) Lines.Enqueue($"{(_suspend - Start).TotalMilliseconds:0}: {ms:0} ms {_gc}");
                    break;
            }
        }
    }

    /// <summary>Renders frames (~60 Hz) until <paramref name="done"/>; returns the slowest frame (layout + render).</summary>
    static async Task<double> Frames(Func<bool> done, Action? eachFrame = null)
    {
        var worst = 0.0;
        var deadline = Stopwatch.StartNew();
        while (!done())
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException("still not done after 60 s");
            await Task.Delay(16);
            eachFrame?.Invoke();
            var t = Stopwatch.GetTimestamp();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            worst = Math.Max(worst, Stopwatch.GetElapsedTime(t).TotalMilliseconds);
        }
        for (var i = 0; i < 3; i++)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        return worst;
    }

    /// <summary>A Postman v2.1 collection of about <paramref name="bytes"/>: folders of requests with headers, a JSON body and a test.</summary>
    static string PostmanCollection(int bytes)
    {
        var folders = new JsonArray();
        var size = 0;
        for (var f = 0; size < bytes; f++)
        {
            var items = new JsonArray();
            for (var r = 0; r < 50; r++)
            {
                var raw = new StringBuilder("{");
                for (var k = 0; k < 20; k++) raw.Append($"\"field{k}\": \"value {f}-{r}-{k}\", ");
                raw.Append("\"id\": \"{{userId}}\"}");
                var item = new JsonObject
                {
                    ["name"] = $"Request {f}-{r}",
                    ["event"] = new JsonArray(new JsonObject
                    {
                        ["listen"] = "test",
                        ["script"] = new JsonObject { ["exec"] = new JsonArray("pm.test('ok', () => pm.response.to.have.status(200));") },
                    }),
                    ["request"] = new JsonObject
                    {
                        ["method"] = r % 2 == 0 ? "GET" : "POST",
                        ["header"] = new JsonArray(
                            new JsonObject { ["key"] = "Accept", ["value"] = "application/json" },
                            new JsonObject { ["key"] = "Authorization", ["value"] = "Bearer {{token}}" }),
                        ["url"] = new JsonObject { ["raw"] = $"{{{{baseUrl}}}}/api/v1/folders/{f}/items/{r}?page=1&size=20" },
                        ["body"] = new JsonObject { ["mode"] = "raw", ["raw"] = raw.ToString(), ["options"] = new JsonObject { ["raw"] = new JsonObject { ["language"] = "json" } } },
                    },
                };
                size += item.ToJsonString().Length;
                items.Add(item);
            }
            folders.Add(new JsonObject { ["name"] = $"Folder {f}", ["item"] = items });
        }
        return new JsonObject
        {
            ["info"] = new JsonObject { ["name"] = "Big Postman", ["schema"] = "https://schema.getpostman.com/json/collection/v2.1.0/collection.json" },
            ["item"] = folders,
        }.ToJsonString();
    }

    /// <summary>An OpenAPI 3.0 YAML document of about <paramref name="bytes"/>: tagged paths with parameters and JSON bodies.</summary>
    static string OpenApiYaml(int bytes)
    {
        var sb = new StringBuilder("openapi: 3.0.3\ninfo:\n  title: Big API\n  version: '1.0'\nservers:\n  - url: https://api.example.com\npaths:\n");
        for (var p = 0; sb.Length < bytes; p++)
        {
            sb.Append($"  /resources{p}/{{id}}:\n");
            foreach (var method in new[] { "get", "put" })
            {
                sb.Append($"    {method}:\n      tags: [Tag{p % 40}]\n      summary: {method} resource {p}\n      operationId: {method}Resource{p}\n")
                    .Append($"      description: Operation {method} on resource {p}, with a longer description so the document reads like a real one.\n")
                    .Append("      parameters:\n        - name: id\n          in: path\n          required: true\n          schema: {type: string, example: abc}\n")
                    .Append("        - name: X-Trace\n          in: header\n          schema: {type: string}\n");
                if (method == "put")
                {
                    sb.Append("      requestBody:\n        content:\n          application/json:\n            schema:\n              type: object\n              properties:\n");
                    for (var k = 0; k < 8; k++) sb.Append($"                field{k}: {{type: string, example: value{k}}}\n");
                }
                sb.Append("      responses:\n        '200':\n          description: OK\n");
            }
        }
        return sb.ToString();
    }

    static int CountRequests(Folder f) => f.Requests.Count + f.Folders.Sum(CountRequests);

    [Fact(Explicit = true)]
    public Task Palette_import_runner_history_on_2000_requests() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-workload-" + Guid.NewGuid().ToString("N"));
        var scratch = root + "-files";
        var log = root + "-perf.log";
        Environment.SetEnvironmentVariable("POSTFREE_PERF_LOG", log);
        if (Environment.GetEnvironmentVariable("PF_NOPERF") is null) Perf.Init(["--perf"]);
        Directory.CreateDirectory(scratch);
        UiPerfTests.Generate(root);

        // Local server for the runner: a small JSON for every path.
        using var listener = new HttpListener();
        var probePort = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probePort.Start();
        var port = ((IPEndPoint)probePort.LocalEndpoint).Port;
        probePort.Stop();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var small = Encoding.UTF8.GetBytes("""{"ok":true,"items":[1,2,3]}""");
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch (Exception) { return; }
                _ = Task.Run(async () =>
                {
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(small);
                    ctx.Response.Close();
                });
            }
        });
        Guid historyId;
        {
            var store = new WorkspaceStore(root);
            var model = store.Load();
            var runner = store.CreateCollection(model, "Runner");
            for (var i = 0; i < 500; i++)
            {
                var r = store.CreateRequest(runner, $"Run {i}");
                r.Url = $"http://localhost:{port}/items/{i}";
                store.Save(r);
            }
            historyId = model.AllItems().OfType<RequestItem>().First().Id;
            var history = new ResponseHistory(root);
            var body = new StringBuilder(1024 * 1024 + 100).Append('[');
            for (var i = 0; body.Length < 1024 * 1024 - 100; i++) body.Append($$"""{"id":{{i}},"name":"user {{i}}","tags":["a","b"]},""");
            var bytes = Encoding.UTF8.GetBytes(body.Append("{}]").ToString());
            for (var i = 0; i < 25; i++)
                history.Add(historyId, "GET", "http://x/" + i, new ResponseData(200, "OK", [new("Content-Type", "application/json")], bytes, TimeSpan.FromMilliseconds(5), "application/json"));
        }
        var postman = Path.Combine(scratch, "big.postman_collection.json");
        var openapi = Path.Combine(scratch, "big-openapi.yaml");
        await File.WriteAllTextAsync(postman, PostmanCollection(10 * 1024 * 1024));
        await File.WriteAllTextAsync(openapi, OpenApiYaml(5 * 1024 * 1024));

        var settings = new AppSettings();
        AppSettings.Current = settings;
        var vm = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(vm, settings) { Width = 1400, Height = 900 };
        window.Show();
        await vm.OpenRecentCommand.ExecuteAsync(root);
        await Frames(() => true);
        var ws = vm.Workspace!;
        ws.SelectedEnvironment = ws.EnvironmentOptions[^1];
        await Task.Delay(500);
        await Frames(() => true);
        using var probe = new Probe();
        // Let the open's follow-ups (git attach, session, sidebar) finish: quiet = no UI step over 30 ms for half a second.
        for (var i = 0; i < 60; i++)
        {
            probe.TakeMax();
            await Task.Delay(500);
            if (probe.TakeMax() < 30) break;
        }
        Report("WORKLOAD workspace open");

        // POSTFREE_WORKLOAD_ONLY=palette|import|runner|history runs one section.
        var only = Environment.GetEnvironmentVariable("POSTFREE_WORKLOAD_ONLY");
        bool Run(string section) => string.IsNullOrEmpty(only) || only == section;

        // 1. Command palette: type into the query box, one key per frame; then wait for the results to settle.
        if (Run("palette"))
        {
        {
            // Calibration: what one key and frame costs in a plain TextBox in a window of the same size (headless Skia renders it all).
            var plain = new TextBox();
            var cal = new Window { Width = 1400, Height = 900, Content = new StackPanel { Children = { plain } } };
            cal.Show();
            await Frames(() => true);
            probe.TakeMax();
            var calKeys = new List<double>();
            foreach (var ch in "req 15 ord")
            {
                var t = Stopwatch.GetTimestamp();
                plain.Text += ch;
                await Frames(() => true);
                calKeys.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
            }
            Report($"WORKLOAD calibration: plain TextBox typing       {calKeys.Average(),7:0.0} ms/key (max {calKeys.Max():0.0}), longest UI step {probe.TakeMax(),5:0} ms");
            cal.Close();
        }
        vm.Palette.Open(PaletteMode.Requests);
        await Frames(() => true);
        var box = window.GetVisualDescendants().OfType<CommandPalette>().Single().GetVisualDescendants().OfType<TextBox>().First();
        box.Focus();
        await Task.Delay(50);
        await Frames(() => true);
        // Per key, on the UI thread: the keystroke (text, binding, query), applying the ranked rows (perf log "palette apply") and
        // the layout; the headless Skia render of the whole window is reported apart (it is the same for any keystroke).
        foreach (var round in new[] { 1, 2, 3 })
        {
            probe.TakeMax();
            var mark = UiPerfTests.LogLines(log).Count();
            List<double> sync = [], layout = [], render = [], steps = [];
            foreach (var ch in "req 15 ord")
            {
                var t = Stopwatch.GetTimestamp();
                box.Text += ch; // as typed: the TextBox's two-way binding sets Query
                sync.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                while (vm.Palette.IsFiltering) await Task.Delay(1);
                await Dispatcher.Yield(DispatcherPriority.Background);
                t = Stopwatch.GetTimestamp();
                window.UpdateLayout();
                layout.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                t = Stopwatch.GetTimestamp();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                render.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                await Task.Delay(16);
                steps.Add(probe.TakeMax());
            }
            Assert.Equal("req 15 ord", vm.Palette.Query);
            var apply = UiPerfTests.LogLines(log).Skip(mark).Where(l => l.StartsWith("palette apply", StringComparison.Ordinal))
                .Select(l => double.Parse(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[2], System.Globalization.CultureInfo.InvariantCulture)).DefaultIfEmpty(0).ToList();
            var ui = sync.Select((s, i) => s + layout[i]).ToList();
            Report($"WORKLOAD palette typing (round {round})          UI {ui.Average() + apply.Average(),5:0.0} ms/key (keystroke {sync.Average():0.0} max {sync.Max():0.0}, apply {apply.Average():0.0} max {apply.Max():0.0}, layout {layout.Average():0.0} max {layout.Max():0.0}), headless render {render.Average():0.0} ms, longest UI step {steps.Max(),5:0} ms ({string.Join(" ", steps.Select(x => x.ToString("0", System.Globalization.CultureInfo.InvariantCulture)))})");
            box.Text = "";
            await Task.Delay(50);
            await Frames(() => !vm.Palette.IsFiltering);
        }
        vm.Palette.IsOpen = false;
        await Frames(() => true);
        }

        // 2. Import through the auto-detecting Import command's file path (no picker): parse + writes off the UI thread.
        foreach (var (file, label) in Run("import") ? new[] { (postman, "10 MB Postman collection"), (openapi, "5 MB OpenAPI YAML") } : [])
        {
            var before = ws.Workspace.Collections.Count;
            probe.TakeMax();
            var sw = Stopwatch.StartNew();
            var pause = GC.GetTotalPauseDuration();
            var gen2 = GC.CollectionCount(2);
            using var gcLog = Environment.GetEnvironmentVariable("PF_GCDIAG") is null ? null : new GcLog();
            var import = ws.ImportFilesAsync([file]);
            List<(double At, double Step, double Gc)> steps = [];
            var stepPause = pause;
            var frame = await Frames(() => import.IsCompleted, () =>
            {
                var now = GC.GetTotalPauseDuration();
                steps.Add((sw.Elapsed.TotalMilliseconds, probe.TakeMax(), (now - stepPause).TotalMilliseconds));
                stepPause = now;
            });
            Report($"WORKLOAD import GC: {(GC.GetTotalPauseDuration() - pause).TotalMilliseconds:0} ms paused, {GC.CollectionCount(2) - gen2} gen2");
            Report("WORKLOAD import steps over 30 ms (at ms: step ms, GC pause ms in it): " + string.Join(", ", steps.Where(s => s.Step > 30).Select(s => $"{s.At:0}: {s.Step:0}, {s.Gc:0}")));
            if (gcLog is not null) Report("WORKLOAD import GCs over 5 ms: " + string.Join(" | ", gcLog.Lines));
            try { await import; }
            catch (InvalidOperationException) { } // the summary alert: no desktop lifetime to own it headless
            Assert.Equal(before + 1, ws.Workspace.Collections.Count);
            var requests = CountRequests(ws.Workspace.Collections[^1]);
            Report($"WORKLOAD import {label,-26} {sw.Elapsed.TotalMilliseconds,7:0} ms, {requests} requests, longest UI step {Math.Max(probe.TakeMax(), steps.Max(s => s.Step)),5:0} ms, slowest frame {frame,5:0} ms");
            await Task.Delay(1500); // auto-commit
            await Frames(() => true);
        }

        // 3. Collection runner: 500 requests against localhost with its window open (a new window per pass, its first rows painted).
        foreach (var pass in Run("runner") ? new[] { "first run", "second run" } : [])
        {
            var folder = ws.Workspace.Collections.First(c => c.Name == "Runner");
            var runner = new CollectionRunnerViewModel(ws, folder);
            if (Environment.GetEnvironmentVariable("PF_NOWIN") is null) Ui.Show(runner, runner.Cancel);
            await Frames(() => true);
            // Calibration: the same frames for as long with nothing running. Headless, both windows are painted by Skia on the UI
            // thread (the app paints on its render thread), so this is the harness's own floor for "longest UI step".
            probe.TakeMax();
            var idle = Stopwatch.StartNew();
            await Frames(() => idle.ElapsedMilliseconds > 400);
            Report($"WORKLOAD runner calibration: window open, idle      longest UI step {probe.TakeMax(),5:0} ms");
            probe.TakeMax();
            var sw = Stopwatch.StartNew();
            using var gcLog = Environment.GetEnvironmentVariable("PF_GCDIAG") is null ? null : new GcLog();
            var pause = GC.GetTotalPauseDuration();
            var stepPause = pause;
            var run = runner.RunCommand.ExecuteAsync(null);
            List<(double At, double Step, int Rows, double Gc)> steps = [];
            void Step()
            {
                var now = GC.GetTotalPauseDuration();
                steps.Add((sw.Elapsed.TotalMilliseconds, probe.TakeMax(), runner.Results.Count, (now - stepPause).TotalMilliseconds));
                stepPause = now;
            }
            var frame = await Frames(() => run.IsCompleted, Step);
            await run;
            Step();
            var longest = steps.Max(s => s.Step);
            Report($"WORKLOAD runner GC: {(GC.GetTotalPauseDuration() - pause).TotalMilliseconds:0} ms paused");
            Report("WORKLOAD runner steps (at ms: step ms, rows, GC pause ms in it): " + string.Join(", ", steps.Select(s => $"{s.At:0}: {s.Step:0}, {s.Rows}, {s.Gc:0}")));
            if (gcLog is not null) Report("WORKLOAD runner GCs over 5 ms: " + string.Join(" | ", gcLog.Lines));
            var elapsed = sw.Elapsed.TotalSeconds;
            Assert.Equal(500, runner.Results.Count(r => r.StatusCode == 200));
            Report($"WORKLOAD collection runner 500 requests ({pass}) {500 / elapsed,7:0} req/s ({elapsed * 1000:0} ms), longest UI step {longest,5:0} ms, slowest frame {frame,5:0} ms");
            Ui.Close(runner);
            await Frames(() => true);
        }

        // 4. Response history: 25 entries x 1 MB; open the list, then view one entry.
        if (Run("history"))
        {
            ws.Open(ws.Workspace.AllItems().OfType<RequestItem>().First(r => r.Id == historyId));
            await Frames(() => true);
            var tab = (RequestTabViewModel)ws.SelectedTab!;
            probe.TakeMax();
            var sw = Stopwatch.StartNew();
            var open = ResponseViewModel.ShowHistoryAsync(tab);
            var frame = await Frames(() => open.IsCompleted && tab.Response is { History.Count: 25 });
            Report($"WORKLOAD history open (25 x 1 MB)              {sw.Elapsed.TotalMilliseconds,7:0} ms, longest UI step {probe.TakeMax(),5:0} ms, slowest frame {frame,5:0} ms");
            var response = tab.Response!;
            sw.Restart();
            var view = response.ViewEntryCommand.ExecuteAsync(response.History[5]);
            frame = await Frames(() => view.IsCompleted);
            Assert.NotNull(response.Viewing);
            Assert.True(response.Viewing.Data!.Body.Length > 1000);
            Report($"WORKLOAD history view entry (1 MB)             {sw.Elapsed.TotalMilliseconds,7:0} ms, longest UI step {probe.TakeMax(),5:0} ms, slowest frame {frame,5:0} ms");
        }

        listener.Stop();
        window.Close();
        foreach (var line in UiPerfTests.LogLines(log).Where(l => !l.StartsWith("---", StringComparison.Ordinal)).Where(l =>
            l.Contains("palette", StringComparison.Ordinal) || l.Contains("tree", StringComparison.Ordinal) || l.Contains("stall", StringComparison.Ordinal)
            || l.Contains("import", StringComparison.Ordinal) || l.Contains("sidebar", StringComparison.Ordinal) || l.Contains("runner", StringComparison.Ordinal)).Take(200))
            Report("PERFLOG " + line);
        try
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(scratch, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    });
}
