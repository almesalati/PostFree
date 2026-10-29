using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.VisualTree;
using MQTTnet.Server;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>MQTT tab against an in-process broker: subscriptions and composer save with the request, Ctrl+Enter connects then
/// publishes, a burst lands in a few batches, and the log filters, pretty-prints and clears; the view builds headless.</summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class MqttTabTests
{
    const int Burst = 1000;

    [Fact]
    public Task Connect_publish_and_a_burst_land_in_batches() => Sta.Run(async () =>
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var factory = new MqttServerFactory();
        using var broker = factory.CreateMqttServer(factory.CreateServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointPort(port).Build());
        await broker.StartAsync();
        var root = Path.Combine(Path.GetTempPath(), "pf-mqtt-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Mqtt");
            var store = new WorkspaceStore(root);
            var request = store.CreateRequest(store.CreateCollection(created, "C"), "Broker", RequestKind.Mqtt);
            request.Url = $"mqtt://localhost:{port}";
            store.Save(request);
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            ws.Open(ws.Workspace.AllItems().OfType<RequestItem>().Single());
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
            Assert.Equal("MQTT", CommandPaletteViewModel.Badge(tab.Kind, tab.Method));

            var window = new Window { Width = 1000, Height = 700, Content = ViewMap.Create(tab) };
            window.Show();
            await Settle(() => window.GetVisualDescendants().OfType<MqttView>().Any());

            tab.MqttTopic = "home/kitchen";
            tab.AddMqttSubscriptionCommand.Execute(null); // prefilled with the composer's topic
            tab.MqttSubscriptions.Add(new MqttSubscriptionViewModel { Topic = "home/#", Qos = 1 });
            tab.MqttSubscriptions[0].Enabled = false;
            (tab.MqttPayload, tab.MqttQos, tab.MqttContentType) = ("""{"t":21}""", 1, "application/json");
            Assert.True(tab.IsDirty);
            tab.Save();
            var saved = WorkspaceStore.ReadFile<RequestItem>(request.Path)!.Mqtt!;
            Assert.Equal([("home/kitchen", false), ("home/#", true)], saved.Subscriptions.Select(s => (s.Topic, s.Enabled)));
            Assert.Equal(("home/kitchen", 1, "application/json"), (saved.Publish.Topic, saved.Publish.Qos, saved.Publish.ContentType));

            tab.ExecutePrimaryCommand.Execute(null); // Ctrl+Enter connects
            await Settle(() => tab.IsMqttConnected && tab.MqttMessages.Any(m => m.Preview.StartsWith("Subscribed", StringComparison.Ordinal)),
                () => $"{tab.MqttState}: {string.Join(" | ", tab.MqttMessages.Select(m => m.Preview))}");

            tab.ExecutePrimaryCommand.Execute(null); // then publishes the composer
            await Settle(() => tab.MqttMessages.Any(m => !m.IsNote && !m.IsSent));
            var echo = tab.MqttMessages.First(m => !m.IsNote && !m.IsSent);
            Assert.Contains(tab.MqttMessages, m => m.IsSent && m.Topic == "home/kitchen");
            Assert.Equal(("home/kitchen", 1, "Content-Type: application/json"), (echo.Topic, echo.Qos, echo.Properties));
            tab.SelectedMqttEntry = echo;
            Assert.Equal(("{\n  \"t\": 21\n}", "Json"), (tab.MqttDetail.ReplaceLineEndings("\n"), tab.MqttDetailSyntax));

            var changes = 0;
            tab.MqttMessages.CollectionChanged += (_, _) => changes++;
            var before = tab.MqttMessages.Count;
            await Task.Run(async () =>
            {
                await using var other = new MqttSession();
                await other.ConnectAsync(new RequestItem { Kind = RequestKind.Mqtt, Url = $"mqtt://localhost:{port}", Mqtt = new() }, new VariableContext());
                for (var i = 0; i < Burst; i++) await other.PublishAsync(new MqttMessageSettings { Topic = $"home/n{i}", Payload = $"{i}" }, new VariableContext());
                await other.PublishAsync(new MqttMessageSettings { Topic = "home/bin", Payload = "\u0001\u0002" }, new VariableContext());
            });
            await Settle(() => tab.MqttMessages.Count >= before + Burst + 1, () => $"{tab.MqttMessages.Count - before} of {Burst + 1}");
            Assert.InRange(changes, 1, Burst / 10); // batched, not one list change per message
            var binary = tab.MqttMessages[^1];
            Assert.Equal((true, "01 02"), (binary.IsBinary, binary.Payload));

            tab.MqttFilter = "home/n99";
            Assert.Equal(11, tab.MqttMessages.Count); // n99 and n990-n999
            tab.MqttFilter = "";
            tab.ClearMqttCommand.Execute(null);
            Assert.False(tab.HasMqttEntries);

            await tab.MqttDisconnectCommand.ExecuteAsync(null);
            Assert.False(tab.IsMqttConnected);
            window.Close();
            await ws.FlushOnExit();
        }
        finally
        {
            await broker.StopAsync();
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
