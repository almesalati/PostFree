using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Socket.IO tab: the composer and listeners save with the request, a fast event stream reaches the log in a few
/// batches with only the listened-to events, Ctrl+Enter emits once connected and the server's ack and disconnect show; the
/// view builds headless.</summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class SocketIoTabTests
{
    const int Count = 2000;

    [Fact]
    public Task Events_land_in_batches_filtered_by_the_listeners_and_the_composer_emits() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-sio-" + Guid.NewGuid().ToString("N"));
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        using var listener = new HttpListener { Prefixes = { $"http://localhost:{port}/" } };
        listener.Start();
        var server = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
            Task Send(string text) => ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);
            await Send("""0{"sid":"e","upgrades":[],"pingInterval":25000,"pingTimeout":20000}""");
            Assert.Equal("40", await Receive(ws));
            await Send("""40{"sid":"s"}""");
            for (var i = 0; i < Count; i++)
            {
                await Send($$"""42["tick",{"n":{{i}}}]""");
                if (i % 100 == 0) await Send($"""42["noise",{i}]"""); // not listened to
            }
            Assert.Equal("""420["say","hi",{"a":1}]""", await Receive(ws));
            await Send("""430["ok"]""");
            await Send("41"); // the server disconnects the client
            try { await Receive(ws); }
            catch (WebSocketException) { }
        });
        try
        {
            var created = WorkspaceStore.Create(root, "Sio");
            var store = new WorkspaceStore(root);
            var request = store.CreateRequest(store.CreateCollection(created, "C"), "Chat", RequestKind.SocketIo);
            request.Url = $"http://localhost:{port}";
            store.Save(request);
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var vm = new MainViewModel(settings, new ServerSession(settings));
            await vm.OpenRecentCommand.ExecuteAsync(root);
            var ws = vm.Workspace!;
            ws.Open(ws.Workspace.AllItems().OfType<RequestItem>().Single());
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
            Assert.Equal("SIO", CommandPaletteViewModel.Badge(tab.Kind, tab.Method));

            var window = new Window { Width = 1000, Height = 700, Content = ViewMap.Create(tab) };
            window.Show();
            await Settle(() => window.GetVisualDescendants().OfType<SseEventsView>().Any());
            Assert.Single(window.GetVisualDescendants().OfType<SocketIoView>());

            // Composer and listeners, saved with the request.
            tab.SioEvent = "say";
            tab.AddSioArgCommand.Execute(null);
            tab.SioArgs[0].Json = false;
            tab.SioArgs[0].Value = "hi";
            tab.AddSioArgCommand.Execute(null);
            tab.SioArgs[1].Value = """{"a":1}""";
            tab.SioAck = true;
            tab.SioAllEvents = false;
            tab.SioNewListener = "tick";
            tab.AddSioListenerCommand.Execute(null);
            Assert.Equal("Events (1)", tab.SioEventsHeader);
            Assert.True(tab.IsDirty);
            tab.Save();
            var saved = File.ReadAllText(request.Path);
            Assert.Contains("\"socketIo\": {", saved);
            Assert.Contains("\"event\": \"tick\"", saved);
            Assert.Contains("\"ack\": true", saved);

            var changes = 0;
            tab.SseEvents.CollectionChanged += (_, _) => changes++;
            tab.ExecutePrimaryCommand.Execute(null); // Ctrl+Enter connects
            await Settle(() => tab.SseEvents.Count == Count + 1 && tab.IsSioConnected, // + "Connected"
                () => $"{tab.SseEvents.Count} rows, {tab.SioState}, last: {(tab.SseEvents.Count > 0 ? tab.SseEvents[^1].Data : "")}");
            Assert.InRange(changes, 1, Count / 20); // batched, not one list change per event
            Assert.DoesNotContain(tab.SseEvents, e => e.Type == "noise");
            Assert.Equal(("tick", "[{\"n\":1999}]", false), (tab.SseEvents[^1].Type, tab.SseEvents[^1].Data, tab.SseEvents[^1].IsSent));

            tab.ExecutePrimaryCommand.Execute(null); // connected: Ctrl+Enter emits
            await Settle(() => tab.SseEvents.Count == Count + 4 && !tab.IsSioConnected, // + emit, ack, closing note
                () => $"{tab.SseEvents.Count} rows, {tab.SioState}, last: {(tab.SseEvents.Count > 0 ? tab.SseEvents[^1].Data : "")}");
            await server;
            var (emit, ack, closed) = (tab.SseEvents[^3], tab.SseEvents[^2], tab.SseEvents[^1]);
            Assert.Equal(("say", "0", "[\"hi\",{\"a\":1}]", true), (emit.Type, emit.Id, emit.Data, emit.IsSent));
            Assert.Equal(("ack", "0", "[\"ok\"]", true), (ack.Type, ack.Id, ack.Data, ack.IsReceived));
            Assert.Equal(("The server disconnected the client", true), (closed.Data, closed.IsNote));
            Assert.Equal("Disconnected", tab.SioState);

            tab.SelectedSseEntry = emit;
            Assert.Equal(("[\n  \"hi\",\n  {\n    \"a\": 1\n  }\n]", "Json"), (tab.SseDetail.ReplaceLineEndings("\n"), tab.SseDetailSyntax));
            tab.SseFilter = "\"n\":199";
            Assert.Equal(11, tab.SseEvents.Count); // 199 and 1990-1999
            tab.ClearSseCommand.Execute(null);
            Assert.Empty(tab.SseEvents);

            window.Close();
            await ws.FlushOnExit();
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    static async Task<string?> Receive(WebSocket ws)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buffer, CancellationToken.None);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, r.Count);
            if (r.EndOfMessage) return Encoding.UTF8.GetString(message.ToArray());
        }
    }

    static async Task Settle(Func<bool> done, Func<string>? state = null)
    {
        for (var i = 0; i < 500 && !done(); i++) await Sta.Idle(10);
        Assert.True(done(), state?.Invoke());
    }
}
