using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Brokers;
using PostFree.Core.Http;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The message brokers' screens rendered headlessly to PNGs (light and dark) against a RabbitMQ container, for reviewing a visual
/// change. Run on demand:
/// dotnet test --project tests/PostFree.Avalonia.Tests --filter-class "*BrokerScreenshots" -- --explicit only
/// Images go to the temp folder's pf-mq-shots.
/// </summary>
[Collection(nameof(BrokersTests))]
public sealed class BrokerScreenshots(BrokersRabbit mq) : IClassFixture<BrokersRabbit>
{
    static readonly string Out = Path.Combine(Path.GetTempPath(), "pf-mq-shots");

    static async Task Settle(int frames = 6)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    static async Task Until(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!done() && DateTime.UtcNow < until)
        {
            await Settle(1);
            await Task.Delay(50);
        }
        await Settle();
    }

    static void Save(TopLevel top, string file)
    {
        using var frame = top.CaptureRenderedFrame()!;
        frame.Save(Path.Combine(Out, file), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    /// <summary>Closes an open context menu (the headless platform draws popups into the window, so a capture shows them).</summary>
    static void CloseMenus(Window window)
    {
        foreach (var menu in window.GetVisualDescendants().OfType<ContextMenu>().Where(m => m.IsOpen).ToList()) menu.Close();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Moves the pointer over <paramref name="control"/>, <paramref name="across"/> of its width in, halfway down.</summary>
    static void Hover(Window window, Control control, double across) =>
        window.MouseMove(control.TranslatePoint(new Point(control.Bounds.Width * across, control.Bounds.Height / 2), window)!.Value);

    [Fact(Explicit = true)]
    public Task Capture() => Sta.Run(async () =>
    {
        Assert.SkipWhen(mq.Unavailable is not null, mq.Unavailable ?? "");
        Directory.CreateDirectory(Out);
        var root = Path.Combine(Path.GetTempPath(), "pf-mq-shots-ws-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Shop");
        var broker = new BrokerModel { Name = "shop-bus", ApiUrl = mq.Target.ApiUrl.ToString(), AmqpUrl = mq.Target.AmqpUrl.ToString(), Username = "rabbitmq" };
        new WorkspaceStore(root).Save(broker);
        var state = LocalState.Load(root);
        state.Set(broker.Id, "password", "rabbitmq", secret: true);
        state.Save();
        using var api = new RabbitApi(mq.Target);
        var ct = CancellationToken.None;
        // A shop's routing: orders (topic) to its queues and, through an exchange-to-exchange binding, notifications (fanout).
        await api.DeclareExchangeAsync("/", "orders", "topic", true, false, false, null, ct);
        await api.DeclareExchangeAsync("/", "notifications", "fanout", true, false, false, null, ct);
        await api.DeclareExchangeAsync("/", "payments", "direct", true, false, false, null, ct);
        await api.BindAsync("/", "orders", "notifications", false, "orders.shipped", null, ct);
        foreach (var (q, type, from, key) in new[]
        {
            ("orders.created", "quorum", "orders", "orders.created"), ("orders.shipped", "classic", "orders", "orders.shipped"), ("audit", "stream", "orders", "#"),
            ("email", "classic", "notifications", ""), ("sms", "classic", "notifications", ""), ("payments.capture", "quorum", "payments", "capture"),
            ("payments.refund", "quorum", "payments", "refund"),
        })
        {
            await api.DeclareQueueAsync("/", q, type, true, false, null, ct);
            await api.BindAsync("/", from, q, true, key, null, ct);
        }
        await api.BindAsync("/", "payments", "audit", true, "capture", null, ct);
        await api.DeclareQueueAsync("/", "dead-letters", "classic", true, false, null, ct);

        // Traffic for the charts: publishes and gets (deliveries and acks) for the whole capture
        using var traffic = new CancellationTokenSource();
        var load = Task.Run(async () =>
        {
            var n = 0;
            while (!traffic.IsCancellationRequested)
            {
                try
                {
                    var key = (n % 3) switch { 0 => "orders.created", 1 => "orders.shipped", _ => "orders.cancelled" };
                    await api.PublishAsync("/", "orders", key, $"{{\"order\": {n}}}", false, [], CancellationToken.None);
                    if (n % 4 == 0) await api.PublishAsync("/", "payments", n % 8 == 0 ? "capture" : "refund", "{}", false, [], CancellationToken.None);
                    if (n % 5 == 0) await api.GetMessagesAsync("/", "orders.shipped", 2, "ack_requeue_false", false, 1000, CancellationToken.None);
                    if (n % 7 == 0) await api.GetMessagesAsync("/", "email", 3, "ack_requeue_false", false, 1000, CancellationToken.None);
                    n++;
                    await Task.Delay(40 + (int)(30 * Math.Sin(n / 25.0) + 30), traffic.Token);
                }
                catch (OperationCanceledException) { }
            }
        });

        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1440, Height = 960 };
        window.Show();
        try
        {
            await Settle();
            await main.OpenRecentCommand.ExecuteAsync(root);
            await main.Workspace!.Brokers.WhenIdle;
            main.TogglePanelCommand.Execute(MainViewModel.BrokersPanel);
            var ws = main.Workspace!;
            var tab = ws.OpenBroker(ws.Brokers.Brokers.Single());
            await Until(() => tab.Totals.Count > 0 && tab.Charts.Count > 0);
            await Task.Delay(TimeSpan.FromSeconds(75)); // samples every 10 s: a few minutes would fill the charts, this shows a trend
            await tab.Refresh();
            var queue = ws.OpenBrokerObject(broker, BrokerObjectKind.Queue, "/", "orders.shipped");
            var exchange = ws.OpenBrokerObject(broker, BrokerObjectKind.Exchange, "/", "orders");
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                Application.Current!.RequestedThemeVariant = theme;
                var t = theme == ThemeVariant.Dark ? "dark" : "light";
                ws.SelectedTab = tab;
                tab.SubTab = (int)BrokerPage.Overview;
                await tab.Refresh();
                await Until(() => tab.Nodes.RowCount == 1 && tab.NodeCards.Count == 1);
                var overview = window.GetVisualDescendants().OfType<ScrollViewer>().First(v => v.IsEffectivelyVisible && v.Extent.Height > v.Viewport.Height);
                overview.ScrollToHome();
                await Settle();
                Save(window, $"overview-{t}.png");
                Hover(window, window.GetVisualDescendants().OfType<BrokerTimeChart>().First(c => c.IsEffectivelyVisible), 0.82);
                await Settle();
                Save(window, $"overview-hover-{t}.png");
                overview.ScrollToEnd();
                await Settle();
                Save(window, $"overview-nodes-{t}.png");
                tab.SubTab = (int)BrokerPage.Topology;
                await Until(() => tab.Topology.Nodes.Count >= 10);
                var map = window.GetVisualDescendants().OfType<BrokerTopologyMap>().First(m => m.IsEffectivelyVisible);
                Save(window, $"topology-{t}.png");
                var node = tab.Topology.Nodes.First(n => n.Name == "orders");
                window.MouseMove(map.TranslatePoint(new Point(16 + node.Column * 390 + 100, 16 + node.Y * 64 + 25), window)!.Value);
                await Settle();
                Save(window, $"topology-hover-{t}.png");
                tab.SubTab = (int)BrokerPage.Queues;
                await Until(() => tab.Queues.RowCount >= 8);
                Save(window, $"queues-{t}.png");
                ws.SelectedTab = queue;
                await queue.Refresh();
                await Until(() => queue.Facts.Count > 0 && queue.Charts.Count > 0);
                Save(window, $"queue-{t}.png");
                ws.SelectedTab = exchange;
                await exchange.Refresh();
                await Until(() => exchange.Charts.Count > 0);
                Save(window, $"exchange-{t}.png");

                // The row menu, the bulk actions of a filter, the map's menu, a node's memory, a policy preset.
                ws.SelectedTab = tab;
                tab.SubTab = (int)BrokerPage.Queues;
                await Until(() => tab.Queues.RowCount >= 8);
                var grid = window.GetVisualDescendants().OfType<SqlGrid>().First(g => g.IsEffectivelyVisible);
                var row = grid.TranslatePoint(new Point(160, 38 + 22 * 4 + 11), window)!.Value;
                window.MouseDown(row, MouseButton.Right);
                window.MouseUp(row, MouseButton.Right);
                await Settle();
                Save(window, $"queues-menu-{t}.png");
                CloseMenus(window);
                tab.Queues.Filter = "orders";
                await Until(() => tab.Queues.RowCount == 2);
                Save(window, $"queues-filter-{t}.png");
                tab.Queues.Filter = "";
                tab.SubTab = (int)BrokerPage.Topology;
                await Until(() => tab.Topology.Nodes.Count >= 10);
                map = window.GetVisualDescendants().OfType<BrokerTopologyMap>().First(m => m.IsEffectivelyVisible);
                node = tab.Topology.Nodes.First(n => n.Name == "orders.created");
                var at = map.TranslatePoint(new Point(16 + node.Column * 390 + 100, 16 + node.Y * 64 + 25), window)!.Value;
                window.MouseMove(at);
                await Settle();
                window.MouseDown(at, MouseButton.Right);
                window.MouseUp(at, MouseButton.Right);
                await Settle();
                Save(window, $"topology-menu-{t}.png");
                CloseMenus(window);
                // The map as an editor: payments dragged down, the refund queue dragged left of its exchange.
                async Task Drag(string name, Vector by)
                {
                    var n = tab.Topology.Nodes.First(x => x.Name == name);
                    var from = map.TranslatePoint(tab.TopologyPositions.TryGetValue(n.Key, out var p) ? new Point(p.X + 100, p.Y + 25) : new Point(16 + n.Column * 390 + 100, 16 + n.Y * 64 + 25), window)!.Value;
                    window.MouseMove(from);
                    await Settle(1);
                    window.MouseDown(from, MouseButton.Left);
                    window.MouseMove(from + by / 2);
                    window.MouseMove(from + by);
                    window.MouseUp(from + by, MouseButton.Left);
                    await Settle();
                }
                await Drag("payments", new Vector(0, 330));
                await Drag("payments.refund", new Vector(-1100, 60));
                window.MouseMove(new Point(5, 5));
                await Settle();
                Save(window, $"topology-edited-{t}.png");
                tab.ResetTopologyLayoutCommand.Execute(null);
                var nodeTab = ws.OpenBrokerObject(broker, BrokerObjectKind.Node, null, tab.Nodes.Rows.Single().Key);
                await nodeTab.Refresh();
                await Until(() => nodeTab.Memory.Parts.Count > 0 && nodeTab.Charts.Count > 0);
                Save(window, $"node-{t}.png");
                ws.SelectedTab = tab;
                tab.SubTab = (int)BrokerPage.Admin;
                tab.SelectedAdmin = tab.AdminSections.Single(s => s.Spec == RabbitTables.Policies);
                await Settle();
                Ui.ShowDialogOverride = async dialog =>
                {
                    var form = (BrokerFormViewModel)dialog.DataContext!;
                    form["Name"].Value = "orders-cap";
                    form["Pattern"].Value = "^orders\\.";
                    form["Start from"].Value = "Max length, drop the oldest";
                    dialog.Show();
                    await Settle();
                    Save(dialog, $"policy-preset-{t}.png");
                    dialog.Close();
                    return false;
                };
                await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)tab.SelectedAdmin.Actions[0].Command).ExecuteAsync(null);
                Ui.ShowDialogOverride = null;
                ws.Tabs.Remove(nodeTab);
            }
            Console.WriteLine($"Screenshots in {Out}");
        }
        finally
        {
            await traffic.CancelAsync();
            await load;
            Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false);
            try { window.Close(); }
            finally { Ui.ShowDialogOverride = null; }
        }
    });
}
