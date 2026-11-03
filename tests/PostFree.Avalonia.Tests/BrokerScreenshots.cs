using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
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
        await api.DeclareExchangeAsync("/", "orders", "topic", true, false, false, null, CancellationToken.None);
        foreach (var (q, type) in new[] { ("orders.created", "quorum"), ("orders.shipped", "classic"), ("audit", "stream") })
        {
            await api.DeclareQueueAsync("/", q, type, true, false, null, CancellationToken.None);
            await api.BindAsync("/", "orders", q, true, q, null, CancellationToken.None);
        }
        for (var i = 0; i < 40; i++) await api.PublishAsync("/", "orders", i % 2 == 0 ? "orders.created" : "orders.shipped", $"{{\"order\": {i}}}", false, [], CancellationToken.None);

        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1400, Height = 900 };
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
            await Task.Delay(2500); // a few samples for the charts
            await tab.Refresh();
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                Application.Current!.RequestedThemeVariant = theme;
                var t = theme == ThemeVariant.Dark ? "dark" : "light";
                ws.SelectedTab = tab;
                tab.SubTab = (int)BrokerPage.Overview;
                await Until(() => tab.Nodes.RowCount == 1);
                Save(window, $"overview-{t}.png");
                tab.SubTab = (int)BrokerPage.Queues;
                await Until(() => tab.Queues.RowCount >= 3);
                Save(window, $"queues-{t}.png");
                tab.SubTab = (int)BrokerPage.Admin;
                await Until(() => tab.SelectedAdmin.RowCount > 0);
                Save(window, $"admin-{t}.png");
                var queue = ws.OpenBrokerObject(broker, BrokerObjectKind.Queue, "/", "orders.shipped");
                await Until(() => queue.Facts.Count > 0);
                await queue.GetMessagesCommand.ExecuteAsync(null);
                Save(window, $"queue-{t}.png");
            }
            Console.WriteLine($"Screenshots in {Out}");
        }
        finally
        {
            Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false);
            try { window.Close(); }
            finally { Ui.ShowDialogOverride = null; }
        }
    });
}
