using System.Net;
using System.Net.Sockets;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

public sealed class MonitorSchedulerTests
{
    [Fact]
    public Task Run_UsesSnapshot_WhileTheLiveModelIsMutated() => Sta.Run(async () =>
    {
        using var temp = new TempWorkspace();
        using var server = SlowServer(out var url);
        var store = new WorkspaceStore(temp.Root);
        foreach (var r in store.Load().AllItems().OfType<RequestItem>())
        {
            r.Url = url;
            store.Save(r);
        }
        var ws = temp.Open();
        var collection = ws.Workspace.Collections.Single();
        var folder = collection.Folders.Single();
        using var scheduler = MonitorScheduler.Start(ws, null, () => null);
        var monitor = ws.Store.CreateMonitor(ws.Workspace, "M", collection.Id);

        var running = scheduler.RunNowAsync(monitor);
        while (!running.IsCompleted)
        {
            // In-memory churn on the UI thread, as edits and remote changes do; a run reading these lists would throw or miss the collection.
            folder.Requests.Add(new RequestItem { Name = "Live only", Url = url, Parent = folder });
            folder.Requests.RemoveAt(folder.Requests.Count - 1);
            ws.Workspace.Collections.Clear();
            ws.Workspace.Collections.Add(collection);
            await Task.Delay(1);
        }
        var run = await running;

        Assert.NotNull(run);
        Assert.Equal(0, run.Errors);
        Assert.Equal(["A", "B"], run.Results.Select(r => r.Name).Order());
        Assert.All(run.Results, r => Assert.Equal(200, r.Status));
    });

    /// <summary>Answers every request after 150 ms, so the run is in flight while the test mutates the model.</summary>
    static HttpListener SlowServer(out string url)
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        url = $"http://127.0.0.1:{port}/";
        var listener = new HttpListener();
        listener.Prefixes.Add(url);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                _ = Task.Run(async () =>
                {
                    await Task.Delay(150);
                    try { ctx.Response.Close("{}"u8.ToArray(), willBlock: false); }
                    catch (HttpListenerException) { /* closed */ }
                });
            }
        });
        return listener;
    }
}
