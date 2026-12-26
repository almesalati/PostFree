using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using FluentIcons.Common;
using PostFree.Core.Brokers;
using PostFree.Core.Http;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;
using Testcontainers.RabbitMq;

namespace PostFree.Desktop.Tests;

[CollectionDefinition(nameof(BrokersTests), DisableParallelization = true)]
public sealed class BrokersTestsCollection;

/// <summary>A RabbitMQ 4 broker with the management, shovel and federation plugins for the class; null target without Docker.</summary>
public sealed class BrokersRabbit : IAsyncLifetime
{
    const string Plugins = "[rabbitmq_management,rabbitmq_shovel,rabbitmq_shovel_management,rabbitmq_federation,rabbitmq_federation_management].\n";

    readonly RabbitMqContainer _container = new RabbitMqBuilder("rabbitmq:4-management")
        .WithPortBinding(15672, true)
        .WithResourceMapping(Encoding.UTF8.GetBytes(Plugins), "/etc/rabbitmq/enabled_plugins")
        .WithResourceMapping(Encoding.UTF8.GetBytes("collect_statistics_interval = 1000\n"), "/etc/rabbitmq/conf.d/90-tests.conf")
        .Build();

    public string? Unavailable { get; private set; }
    public BrokerTarget Target { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        try
        {
            await _container.StartAsync();
            var amqp = new Uri(_container.GetConnectionString());
            Target = new BrokerTarget(new Uri($"http://{_container.Hostname}:{_container.GetMappedPublicPort(15672)}/api/"),
                new Uri($"amqp://{amqp.Host}:{amqp.Port}"), "rabbitmq", "rabbitmq", false, null);
            using var api = new RabbitApi(Target);
            for (var i = 0; ; i++)
            {
                try { using var _ = await api.GetAsync("overview", CancellationToken.None); break; }
                catch (HttpRequestException) when (i < 60) { await Task.Delay(500); }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Unavailable = $"RabbitMQ container unavailable (Docker needed): {ex.GetType().Name}: {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    /// <summary>Declares (or deletes) durable classic queues "prefix0000"… over one AMQP channel, without waiting for each.</summary>
    public async Task DeclareQueuesAsync(string prefix, int count, bool delete = false)
    {
        var factory = new RabbitMQ.Client.ConnectionFactory { Uri = Target.AmqpUrl, UserName = Target.Username!, Password = Target.Password!, ContinuationTimeout = TimeSpan.FromMinutes(2) }; // the broker can take over the default 20 s for 5,000 deletes
        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        for (var i = 0; i < count; i++)
        {
            var name = $"{prefix}{i:D4}";
            if (delete) await channel.QueueDeleteAsync(name, false, false, noWait: true);
            else await channel.QueueDeclareAsync(name, true, false, false, null, passive: false, noWait: true);
        }
        await channel.QueueDeclareAsync("", false, true, true);
    }
}

/// <summary>
/// The message brokers end to end: the pane and the broker form (password in local state only), a tab against an unreachable broker
/// (backs off), and against a real RabbitMQ 4: overview, plugin pages, 5,000 queues paged without stalling the UI thread, a queue's
/// page (charts, details, get messages, publish with confirms), admin, the firehose (turned off when the tab closes).
/// </summary>
/// <remarks>Runs alone: it sets the static AppSettings.Current, Ui overrides and shows main windows.</remarks>
[Collection(nameof(BrokersTests))]
public sealed class BrokersTests(BrokersRabbit mq) : IClassFixture<BrokersRabbit>
{
    static async Task Settle(int frames = 3)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    static async Task Until(Func<bool> done, string what, int seconds = 30)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, $"Timed out waiting for {what}");
            await Settle(1);
            await Task.Delay(20);
        }
        await Settle();
    }

    static string Workspace(BrokerModel? broker = null, string? password = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-mq-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Brokers");
        if (broker is null) return root;
        new WorkspaceStore(root).Save(broker);
        var state = LocalState.Load(root);
        state.Set(broker.Id, "password", password!, secret: true);
        state.Save();
        return root;
    }

    static async Task<(MainWindow Window, MainViewModel Main, WorkspaceViewModel Ws)> Open(string root)
    {
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1400, Height = 900 };
        window.Show();
        await Settle();
        await main.OpenRecentCommand.ExecuteAsync(root);
        await main.Workspace!.Brokers.WhenIdle;
        await Settle(4);
        return (window, main, main.Workspace!);
    }

    static void Close(Window window, string root)
    {
        Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false);
        Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
        try { window.Close(); }
        finally { (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null); }
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Answers the next broker form: sets the fields, then presses its primary button.</summary>
    static void Answer(Dictionary<string, string> values) => Ui.ShowDialogOverride = async window =>
    {
        var form = Assert.IsType<BrokerFormViewModel>(window.DataContext);
        window.Show();
        await Settle();
        Assert.NotEmpty(window.GetVisualDescendants().OfType<TextBox>()); // the form renders its fields
        foreach (var (label, value) in values) form[label].Value = value;
        window.Close();
        return form.TryAccept() ? true : throw new InvalidOperationException(form.Error);
    };

    [Fact]
    public Task Pane_and_form_save_a_broker_without_its_password_and_an_unreachable_one_backs_off() => Sta.Run(async () =>
    {
        var root = Workspace();
        var (window, main, ws) = await Open(root);
        try
        {
            main.TogglePanelCommand.Execute(MainViewModel.BrokersPanel);
            await Settle(6);
            Assert.Single(window.GetVisualDescendants().OfType<BrokersPaneView>(), v => v.IsEffectivelyVisible);
            Assert.True(ws.Brokers.IsEmpty);

            Answer(new() { ["Name"] = "local", ["Management API URL"] = "http://127.0.0.1:9/", ["Password"] = "s3cret-mq" });
            await ws.Brokers.NewCommand.ExecuteAsync(null);
            Ui.ShowDialogOverride = null;
            var broker = Assert.Single(ws.Brokers.Brokers);
            Assert.Equal("local", broker.Name);
            Assert.DoesNotContain("s3cret-mq", File.ReadAllText(broker.Path));
            Assert.Equal("s3cret-mq", ws.Brokers.Password(broker));

            // New opens the broker's tab; it can't reach the broker, says so and waits longer each time.
            var tab = Assert.IsType<BrokerTabViewModel>(ws.SelectedTab);
            await Settle(4);
            Assert.Single(window.GetVisualDescendants().OfType<BrokerView>(), v => v.IsEffectivelyVisible);
            await Until(() => tab.IsUnreachable, "the unreachable broker");
            Assert.NotNull(tab.Job.Error);
            Assert.StartsWith("Retrying in", tab.Status);
            Assert.Contains(ws.CaptureSession().Tabs, t => t.Kind == "broker" && t.ParentId == broker.Id);

            foreach (var t in new[] { tab.Queues, tab.Exchanges, tab.Connections, tab.Shovels, tab.Upstreams }.Concat(tab.AdminSections))
                foreach (var a in t.Actions.Concat(t.Menu).Concat(t.FilterActions))
                    Assert.True(Enum.TryParse<Symbol>(a.Icon, out _), $"{a.Title}: no icon {a.Icon}");
            foreach (var node in new[] { new TopologyNode("q", true, "classic", "", 0, 1, 0), new TopologyNode("x", false, "topic", "", 0, 0, 0) })
                foreach (var a in tab.TopologyMenu(node))
                    Assert.True(Enum.TryParse<Symbol>(a.Icon, out _), $"{a.Title}: no icon {a.Icon}");
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Live_broker_pages_actions_firehose_and_five_thousand_queues() => Sta.Run(async () =>
    {
        Assert.SkipWhen(mq.Unavailable is not null, mq.Unavailable ?? "");
        var broker = new BrokerModel { Name = "test-mq", ApiUrl = mq.Target.ApiUrl.ToString(), AmqpUrl = mq.Target.AmqpUrl.ToString(), Username = "rabbitmq" };
        var root = Workspace(broker, "rabbitmq");
        var (window, _, ws) = await Open(root);
        Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary); // confirms: yes
        using var api = new RabbitApi(mq.Target);
        try
        {
            var tab = ws.OpenBroker(ws.Brokers.Brokers.Single());
            await Settle(4);
            await Until(() => tab.Totals.Count > 0 && tab.Nodes.RowCount == 1, "the overview");
            Assert.True(tab.HasShovel && tab.HasFederation); // plugin pages shown
            Assert.Contains(tab.Totals, f => f.Label == "Queues");
            Assert.Contains(tab.Listeners.Rows, r => r.Values[0] is "amqp");
            await Until(() => tab.Health.Count > 0, "the health panel");
            Assert.DoesNotContain(tab.Health, h => h.IsCritical);
            Assert.NotEqual("Unknown", tab.HealthSummary);

            // 5,000 queues: the broker pages and sorts; the UI thread only diffs a page and repaints what is in view.
            await mq.DeclareQueuesAsync("load.", 5000);
            tab.Queues.PageSize = 500;
            tab.SubTab = (int)BrokerPage.Queues;
            await Until(() => tab.Queues.RowCount == 500 && tab.Queues.Summary.Contains("of 5,0", StringComparison.Ordinal), "a page of 500 of the 5,000 queues", 90);
            await Settle(4);
            var grid = window.GetVisualDescendants().OfType<SqlGrid>().Single(g => g.IsEffectivelyVisible);
            Assert.Same(tab.Queues, grid.Source);
            var page = await api.ListAsync(RabbitTables.Queues, null, new RabbitListQuery(PageSize: 500, Sort: "name"), CancellationToken.None);
            var ready = RabbitTables.Queues.Columns.ToList().FindIndex(c => c.Header == "Ready");
            var busy = page with { Rows = [.. page.Rows.Select((r, i) => r with { Values = [.. r.Values.Select((v, c) => c == ready ? (object)(long)i : v)] })] };
            var fresh = busy with { Rows = [.. busy.Rows.Select(r => r with { Values = [.. r.Values] })] };
            var t = Stopwatch.StartNew();
            tab.Queues.Apply(busy); // every row's count changed
            var changed = t.Elapsed.TotalMilliseconds;
            t.Restart();
            tab.Queues.Apply(fresh); // same content, new objects: nothing repaints
            var unchanged = t.Elapsed.TotalMilliseconds;
            t.Restart();
            await Settle(2); // layout and the repaint of the rows in view
            var paint = t.Elapsed.TotalMilliseconds;
            t.Restart();
            await tab.Refresh();
            var refresh = t.Elapsed.TotalMilliseconds;

            // Live: polling every second for a few seconds; the stall watchdog reports any UI-thread step over 50 ms.
            List<double> stalls = [];
            Perf.StartWatchdog(Dispatcher.UIThread, ms => { lock (stalls) stalls.Add(ms); }, thresholdMs: 50, intervalMs: 20);
            tab.Interval = BrokerInterval.All.Single(i => i.Seconds == 1);
            for (var end = DateTime.UtcNow.AddSeconds(6); DateTime.UtcNow < end;) await Task.Delay(50);
            Console.WriteLine($"[perf] 5,000 queues, page of 500: apply {changed:0.00} ms (changed), {unchanged:0.00} ms (unchanged), repaint {paint:0} ms; "
                + $"refresh incl. HTTP {refresh:0} ms; 6 s of 1 s polling: {stalls.Count} UI stalls over 50 ms{(stalls.Count > 0 ? $" (worst {stalls.Max():0} ms)" : "")}");
            Assert.True(changed < 50 && unchanged < 50, $"apply took {changed:0.0} / {unchanged:0.0} ms on the UI thread");
            lock (stalls) Assert.Empty(stalls);

            // Cues and the row menu: a running queue's state dot; Delete, Purge and Copy name on right-click.
            var state = RabbitTables.Queues.Columns.ToList().FindIndex(c => c.Header == "State");
            Assert.Equal(new SqlCellCue(SqlTone.Good, Dot: true), tab.Queues.Cue(0, state));
            Assert.Contains(tab.Queues.MenuItems, m => m.Header == "Purge…");
            Assert.Contains(tab.Queues.MenuItems, m => m.Header == "Copy name");
            Assert.Equal("Delete…", tab.Queues.ActionFor("Delete")?.Title);

            // Bulk: the filter's matches on every page, after a confirm.
            tab.Interval = BrokerInterval.All.Single(i => i.Seconds == 0);
            for (var i = 0; i < 3; i++) await api.DeclareQueueAsync("/", $"bulk.{i}", "classic", true, false, null, CancellationToken.None);
            Assert.False(tab.Queues.HasFilterActions);
            tab.Queues.Filter = "bulk.";
            Assert.True(tab.Queues.HasFilterActions);
            await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)tab.Queues.FilterActions.Single(a => a.Title == "Delete all matching…").Command).ExecuteAsync(null);
            Assert.Equal("Delete: 3 queues matching “bulk.”.", tab.Notice);
            Assert.Equal(0, (await api.ListAsync(RabbitTables.Queues, "/", new RabbitListQuery("bulk."), CancellationToken.None)).Filtered);
            tab.Queues.Filter = "";

            // A health line's link: the list it is about, sorted to put it first.
            tab.SubTab = (int)BrokerPage.Overview;
            tab.ShowHealthCommand.Execute(new BrokerHealthLine(new(RabbitSeverity.Warning, "t", "d", RabbitHealthLink.Queues)));
            Assert.Equal((int)BrokerPage.Queues, tab.SubTab);
            Assert.Equal((RabbitTables.Queues.Columns.ToList().FindIndex(c => c.Header == "Total"), true), (tab.Queues.SortColumn, tab.Queues.SortDescending));

            // A queue's page: charts and details, get messages (requeued), publish with confirms through the form.
            await api.DeclareQueueAsync("/", "orders", "classic", true, false, null, CancellationToken.None);
            await api.PublishAsync("/", "", "orders", "{\"id\": 1}", false, [], CancellationToken.None);
            var queue = ws.OpenBrokerObject(broker, BrokerObjectKind.Queue, "/", "orders");
            await Settle(4);
            Assert.Single(window.GetVisualDescendants().OfType<BrokerObjectView>(), v => v.IsEffectivelyVisible);
            await Until(() => queue.Facts.Any(f => f.Label == "Name" && f.Value == "orders") && queue.Charts.Count > 0, "the queue's page");
            await queue.GetMessagesCommand.ExecuteAsync(null);
            Assert.Equal("{\"id\": 1}", Assert.Single(queue.Messages.Messages).Payload);
            Answer(new() { ["Payload"] = "second" });
            await queue.PublishCommand.ExecuteAsync(null);
            Ui.ShowDialogOverride = null;
            Assert.Equal("Published and confirmed by the broker.", queue.Notice);
            Assert.Contains(ws.CaptureSession().Tabs, s => s.Kind == "broker-object" && s.Draft == "Queue\u001f/\u001forders");

            // A node's page: where its memory goes.
            var node = ws.OpenBrokerObject(broker, BrokerObjectKind.Node, null, tab.Nodes.Rows.Single().Key);
            await Until(() => node.Memory.Parts.Count > 0, "the node's memory breakdown");
            Assert.Contains(node.Memory.Parts, p => p.Title == "Code and atoms");
            ws.Tabs.Remove(node);

            // Node gauges on the overview; the topology map of 5,000 queues: cut to what it draws, without stalling the UI thread.
            Assert.Contains(tab.NodeCards, n => n.Running && n.Gauges.Any(g => g.Title == "Memory" && g.Fraction > 0));
            await api.BindAsync("/", "amq.topic", "load.0001", true, "load.#", null, CancellationToken.None);
            ws.SelectedTab = tab;
            int before;
            lock (stalls) before = stalls.Count;
            tab.SubTab = (int)BrokerPage.Topology;
            await Until(() => tab.Topology.Nodes.Any(n => n.Name == "amq.topic"), "the topology");
            await Settle(4);
            Assert.Equal(RabbitTopology.MaxNodes, tab.Topology.Nodes.Count);
            Assert.True(tab.Topology.Cut > 0 && tab.Topology.Hidden > 0, tab.TopologySummary);
            Assert.Contains(tab.Topology.Edges, e => tab.Topology.Nodes[e.From].Name == "amq.topic" && e.Keys == "load.#");
            Assert.Single(window.GetVisualDescendants().OfType<BrokerTopologyMap>(), m => m.IsEffectivelyVisible && m.Bounds.Height > 1000);
            lock (stalls) Assert.True(before == stalls.Count, $"UI stalls while the topology showed: {string.Join(", ", stalls.Skip(before).Select(ms => $"{ms:0} ms"))}");

            // The map as an editor: drag a node, its place is kept (local state) across refreshes; Reset layout undoes it.
            var map = window.GetVisualDescendants().OfType<BrokerTopologyMap>().Single(m => m.IsEffectivelyVisible);
            var topic = tab.Topology.Nodes.First(n => n.Name == "amq.topic");
            var grab = map.TranslatePoint(new Avalonia.Point(16 + topic.Column * 390 + 100, 16 + topic.Y * 64 + 25), window)!.Value;
            window.MouseMove(grab);
            window.MouseDown(grab, Avalonia.Input.MouseButton.Left);
            window.MouseMove(grab + new Avalonia.Vector(20, 40));
            window.MouseMove(grab + new Avalonia.Vector(203, 81));
            window.MouseUp(grab + new Avalonia.Vector(203, 81), Avalonia.Input.MouseButton.Left);
            await Settle();
            Assert.True(tab.TopologyPositions.TryGetValue(topic.Key, out var moved), "the moved node's place");
            Assert.Equal((16 + topic.Column * 390 + 200d, 16 + topic.Y * 64 + 80d), moved); // snapped to the 8 px grid
            Assert.True(tab.HasTopologyLayout);
            Assert.Contains("amq.topic", ws.State.CurrentValues(broker.Id).GetValueOrDefault("topology-layout /") ?? "");
            await tab.Refresh();
            Assert.True(tab.TopologyPositions.ContainsKey(topic.Key)); // a refresh keeps it
            tab.ResetTopologyLayoutCommand.Execute(null);
            Assert.Empty(tab.TopologyPositions);
            Assert.Null(ws.State.CurrentValues(broker.Id).GetValueOrDefault("topology-layout /"));

            // Admin: the users list; the firehose turns tracing on, shows traffic, and off again when the tab closes.
            ws.SelectedTab = tab;
            tab.SubTab = (int)BrokerPage.Admin;
            tab.SelectedAdmin = tab.AdminSections.Single(s => s.Spec == RabbitTables.Users);
            await Until(() => tab.SelectedAdmin.Rows.Any(r => r.Key == "rabbitmq"), "the users");
            tab.SubTab = (int)BrokerPage.Firehose;
            tab.FirehoseVhost = "/";
            await tab.StartFirehoseCommand.ExecuteAsync(null);
            Assert.True(tab.Firehose.IsRunning, tab.Firehose.Error);
            await api.PublishAsync("/", "amq.topic", "traced.key", "hello", false, [], CancellationToken.None);
            await Until(() => tab.Firehose.Messages.Any(m => m.RoutingKey == "traced.key"), "the traced message");
            ws.Tabs.Remove(tab);
            async Task<bool> Tracing() { using var v = await api.GetAsync("vhosts/%2F", CancellationToken.None); return v.RootElement.GetProperty("tracing").GetBoolean(); }
            var until = DateTime.UtcNow.AddSeconds(15);
            while (await Tracing()) { Assert.True(DateTime.UtcNow < until, "tracing still on"); await Task.Delay(100); }
        }
        finally
        {
            Close(window, root);
            await mq.DeclareQueuesAsync("load.", 5000, delete: true);
            // Cleanup must not hide the test's own failure: the queue is missing when the test stopped before declaring it.
            try { await api.DeleteQueueAsync("/", "orders", CancellationToken.None); }
            catch (RabbitApiException) { }
        }
    });
}
