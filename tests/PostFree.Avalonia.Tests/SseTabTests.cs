using System.Net;
using System.Net.Sockets;
using System.Text;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Server-sent events tab: the setting saves with the request, a fast stream reaches the list in a few batches,
/// filter / pretty data / clear work, and the view builds headless.</summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class SseTabTests
{
    const int Count = 2000;

    [Fact]
    public Task A_fast_stream_lands_in_batches_and_the_list_filters() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-sse-" + Guid.NewGuid().ToString("N"));
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        using var listener = new HttpListener { Prefixes = { $"http://localhost:{port}/" } };
        listener.Start();
        var server = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.SendChunked = true;
            var all = new StringBuilder();
            for (var i = 0; i < Count; i++) all.Append("event: tick\nid: ").Append(i).Append("\ndata: {\"n\":").Append(i).Append("}\n\n");
            var bytes = Encoding.UTF8.GetBytes(all.ToString());
            for (var i = 0; i < bytes.Length; i += 4096) // in pieces, as a server flushes them
            {
                await ctx.Response.OutputStream.WriteAsync(bytes.AsMemory(i, Math.Min(4096, bytes.Length - i)));
                await ctx.Response.OutputStream.FlushAsync();
            }
            ctx.Response.Close();
        });
        try
        {
            var created = WorkspaceStore.Create(root, "Sse");
            var store = new WorkspaceStore(root);
            var request = store.CreateRequest(store.CreateCollection(created, "C"), "Feed", RequestKind.Sse);
            request.Url = $"http://localhost:{port}/";
            store.Save(request);
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            ws.Open(ws.Workspace.AllItems().OfType<RequestItem>().Single());
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
            Assert.Equal("SSE", CommandPaletteViewModel.Badge(tab.Kind, tab.Method));

            var window = new Window { Width = 1000, Height = 700, Content = ViewMap.Create(tab) };
            window.Show();
            await Settle(() => window.GetVisualDescendants().OfType<SseEventsView>().Any());

            tab.SseAutoReconnect = false; // the stream ends after the last event: no reconnect
            Assert.True(tab.IsDirty);
            tab.Save();
            Assert.Contains("\"autoReconnect\": false", File.ReadAllText(request.Path));

            var changes = 0;
            tab.SseEvents.CollectionChanged += (_, _) => changes++;
            tab.ExecutePrimaryCommand.Execute(null); // Ctrl+Enter connects
            await Settle(() => tab.SseEvents.Count == Count + 2 && !tab.IsSseConnected, // + "Connected" and the closing note
                () => $"{tab.SseEvents.Count} rows, {tab.SseState}, last: {(tab.SseEvents.Count > 0 ? tab.SseEvents[^1].Data : "")}");
            await server;

            Assert.InRange(changes, 1, Count / 20); // batched, not one list change per event
            Assert.Equal(("tick", "1999", "{\"n\":1999}"), (tab.SseEvents[^2].Type, tab.SseEvents[^2].Id, tab.SseEvents[^2].Data));
            Assert.True(tab.SseEvents[^1].IsNote);
            Assert.Equal("Disconnected", tab.SseState);

            tab.SelectedSseEntry = tab.SseEvents[^2];
            Assert.Equal(("{\n  \"n\": 1999\n}", "Json"), (tab.SseDetail.ReplaceLineEndings("\n"), tab.SseDetailSyntax));

            tab.SseFilter = "\"n\":199";
            Assert.Equal(11, tab.SseEvents.Count); // 199 and 1990-1999
            Assert.Equal($"11 of {Count + 2}", tab.SseCountText);
            tab.ClearSseCommand.Execute(null);
            Assert.Empty(tab.SseEvents);
            Assert.False(tab.HasSseEntries);

            window.Close();
            await ws.FlushOnExit();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    /// <summary>
    /// UI cost of a flood: 50,000 events as fast as the socket takes them (past the list's cap, so the trim runs too), with the
    /// view rendering. Reports the throughput and the worst UI-thread step. Run in Release:
    /// dotnet test --project tests/PostFree.Avalonia.Tests -c Release -- --explicit only --filter-class *SseTabTests
    /// </summary>
    [Fact(Explicit = true)]
    public Task A_flood_keeps_the_ui_responsive() => Sta.Run(async () =>
    {
        const int flood = 50_000;
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        using var listener = new HttpListener { Prefixes = { $"http://localhost:{port}/" } };
        listener.Start();
        var server = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.SendChunked = true;
            var chunk = new StringBuilder();
            for (var i = 0; i < flood; i++)
            {
                chunk.Append("id: ").Append(i).Append("\ndata: {\"n\":").Append(i).Append(",\"text\":\"some payload to look at\"}\n\n");
                if (chunk.Length < 16 * 1024 && i < flood - 1) continue;
                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(chunk.ToString()));
                chunk.Clear();
            }
            ctx.Response.Close();
        });

        var root = Path.Combine(Path.GetTempPath(), "pf-sse-perf-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Sse");
            var store = new WorkspaceStore(root);
            var request = store.CreateRequest(store.CreateCollection(created, "C"), "Flood", RequestKind.Sse);
            (request.Url, request.Sse!.AutoReconnect) = ($"http://localhost:{port}/", false);
            store.Save(request);
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            ws.Open(ws.Workspace.AllItems().OfType<RequestItem>().Single());
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
            var window = new Window { Width = 1200, Height = 800, Content = ViewMap.Create(tab) };
            window.Show();
            await Settle(() => window.GetVisualDescendants().OfType<SseEventsView>().Any());

            var stalls = new System.Collections.Concurrent.ConcurrentQueue<double>();
            Perf.StartWatchdog(Avalonia.Threading.Dispatcher.UIThread, stalls.Enqueue, 0, 2);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            tab.ExecutePrimaryCommand.Execute(null);
            while (tab.IsSseConnected || tab.SseConnectCommand.IsRunning || tab.SseEvents.Count == 0)
            {
                await Avalonia.Threading.Dispatcher.Yield(Avalonia.Threading.DispatcherPriority.ApplicationIdle);
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                await Task.Delay(1);
                Assert.True(sw.Elapsed < TimeSpan.FromMinutes(1));
            }
            await server;
            var line = $"UIPERF sse flood {flood} events: {sw.Elapsed.TotalMilliseconds:0} ms ({flood / sw.Elapsed.TotalSeconds:0} events/s), " +
                $"{tab.SseEvents.Count} rows kept, worst UI step {(stalls.IsEmpty ? 0 : stalls.Max()):0} ms";
            TestContext.Current.TestOutputHelper?.WriteLine(line);
            Console.WriteLine(line);
            Assert.InRange(tab.SseEvents.Count, 10_000, 11_000);
            window.Close();
            await ws.FlushOnExit();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    static async Task Settle(Func<bool> done, Func<string>? state = null)
    {
        for (var i = 0; i < 500 && !done(); i++) await Sta.Idle(10);
        Assert.True(done(), state?.Invoke());
    }
}
