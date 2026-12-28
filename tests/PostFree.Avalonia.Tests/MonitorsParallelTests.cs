using System.Net;
using System.Net.Sockets;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>Due monitors run side by side: one that hangs doesn't hold up the others.</summary>
public sealed class MonitorsParallelTests
{
    [Fact]
    public Task A_slow_monitor_does_not_delay_the_rest() => Sta.Run(async () =>
    {
        var root = Directory.CreateTempSubdirectory("pf-mon-").FullName;
        using var server = new HttpListener();
        using var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var url = $"http://localhost:{((IPEndPoint)free.LocalEndpoint).Port}/";
        free.Stop();
        server.Prefixes.Add(url);
        server.Start();
        var release = new TaskCompletionSource();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var c = await server.GetContextAsync();
                    _ = Task.Run(async () =>
                    {
                        if (c.Request.RawUrl == "/slow") await release.Task;
                        c.Response.Close();
                    });
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
        });
        try
        {
            var created = WorkspaceStore.Create(root, "Monitors");
            var store = new WorkspaceStore(root);
            string[] names = ["slow", "a", "b", "c", "d", "e"]; // more than run at once
            foreach (var name in names)
            {
                var collection = store.CreateCollection(created, name);
                var request = store.CreateRequest(collection, name);
                request.Url = url + name;
                store.Save(request);
                var monitor = store.CreateMonitor(created, name, collection.Id);
                monitor.Enabled = true;
                store.Save(monitor);
            }
            var ws = new WorkspaceViewModel(await Task.Run(() => WorkspaceViewModel.Load(root)));
            using var scheduler = MonitorScheduler.Start(ws, null, () => null);
            var ids = ws.Workspace.Monitors.ToDictionary(m => m.Name, m => m.Id);
            async Task Until(Func<bool> done)
            {
                for (var i = 0; i < 1000 && !done(); i++) await Task.Delay(10);
                Assert.True(done());
            }
            await Until(() => names.Skip(1).All(n => scheduler.LastRun(ids[n]) is not null));
            Assert.True(scheduler.IsRunning(ids["slow"]));
            Assert.Null(scheduler.LastRun(ids["slow"]));
            release.SetResult();
            await Until(() => scheduler.LastRun(ids["slow"]) is not null && !scheduler.IsRunning(ids["slow"]));
            Assert.All(ids.Values, id => Assert.Equal(0, scheduler.LastRun(id)!.Errors));
            var saved = await File.ReadAllTextAsync(Path.Combine(root, WorkspaceStore.LocalDir, "monitor-runs.json"));
            Assert.All(ids.Values, id => Assert.Contains(id.ToString(), saved)); // none lost to another's write
            await ws.FlushOnExit();
        }
        finally
        {
            release.TrySetResult();
            Directory.Delete(root, recursive: true);
        }
    });
}
