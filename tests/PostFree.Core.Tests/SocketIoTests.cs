using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using PostFree.Core.Http;
using PostFree.Core.Model;

namespace PostFree.Core.Tests;

public sealed class SocketIoTests
{
    const string Open = """0{"sid":"e1","upgrades":[],"pingInterval":25000,"pingTimeout":20000,"maxPayload":1000000}""";

    [Fact]
    public void Packets_encode_and_decode()
    {
        Assert.Equal("40", new SocketIoPacket(SocketIoPacketType.Connect).Encode());
        Assert.Equal("""40/chat,{"token":"x"}""", new SocketIoPacket(SocketIoPacketType.Connect, "/chat", null, """{"token":"x"}""").Encode());
        Assert.Equal("""42/chat,12["a",1]""", new SocketIoPacket(SocketIoPacketType.Event, "/chat", 12, """["a",1]""").Encode());
        Assert.Equal("43/chat,7[]", new SocketIoPacket(SocketIoPacketType.Ack, "/chat", 7, "[]").Encode());
        Assert.Equal("41", new SocketIoPacket(SocketIoPacketType.Disconnect).Encode());

        Assert.True(SocketIoPacket.TryDecode("""2/admin,13["chat","hi"]""", out var p));
        Assert.Equal(new SocketIoPacket(SocketIoPacketType.Event, "/admin", 13, """["chat","hi"]"""), p);
        Assert.True(SocketIoPacket.TryDecode("""2["x"]""", out p));
        Assert.Equal(("/", (int?)null, """["x"]"""), (p.Namespace, p.Id, p.Data));
        Assert.True(SocketIoPacket.TryDecode("1/admin,", out p));
        Assert.Equal((SocketIoPacketType.Disconnect, "/admin", (string?)null), (p.Type, p.Namespace, p.Data));
        Assert.True(SocketIoPacket.TryDecode("""52-/up,9["file",{"_placeholder":true,"num":0},{"_placeholder":true,"num":1}]""", out p));
        Assert.Equal((SocketIoPacketType.BinaryEvent, 2, "/up", (int?)9), (p.Type, p.Attachments, p.Namespace, p.Id));
        Assert.False(SocketIoPacket.TryDecode("9", out _));
        Assert.False(SocketIoPacket.TryDecode("5x-[]", out _));

        Assert.Equal("""["say","text",{"a":1},2]""",
            SocketIoPacket.EventData("say", [new() { Value = "text", Json = false }, new() { Value = """ {"a":1} """ }, new() { Value = "2" }]));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => SocketIoPacket.EventData("say", [new() { Value = "not json" }]));
        Assert.True(SocketIoPacket.TrySplitEvent("""["say","text",{"a":1}]""", out var name, out var args));
        Assert.Equal(("say", """["text",{"a":1}]"""), (name, args));
        Assert.True(SocketIoPacket.TrySplitEvent("""["ping"]""", out name, out args));
        Assert.Equal(("ping", "[]"), (name, args));
        Assert.False(SocketIoPacket.TrySplitEvent("""[1]""", out _, out _));

        Assert.Equal("""["f",{"x":"[binary 3 bytes] AQID"}]""",
            SocketIoPacket.FillAttachments("""["f",{"x":{"_placeholder":true,"num":0}}]""", [[1, 2, 3]]));
        Assert.Equal("Not authorized", SocketIoPacket.ErrorMessage("""{"message":"Not authorized"}"""));
        Assert.Equal("Invalid namespace", SocketIoPacket.ErrorMessage("\"Invalid namespace\""));

        Assert.Equal("wss://h/socket.io/?v=1&EIO=4&transport=websocket", HttpEngine.SocketIoUri("https://h/chat?v=1", "", 4).AbsoluteUri);
        Assert.Equal("ws://h:3000/io/?EIO=3&transport=websocket", HttpEngine.SocketIoUri("h:3000", "/io/", 3).AbsoluteUri);
        Assert.Equal("/chat", SocketIoSession.NamespaceOf("http://h/chat/", ""));
        Assert.Equal("/admin", SocketIoSession.NamespaceOf("http://h/chat", "admin"));
        Assert.Equal("/", SocketIoSession.NamespaceOf("ws://h:3000", null));
    }

    [Fact]
    public void Backoff_doubles_with_jitter_up_to_the_max()
    {
        var s = new SocketIoSession(new HttpEngine(new CookieContainer())) { ReconnectDelay = TimeSpan.FromSeconds(1), ReconnectDelayMax = TimeSpan.FromSeconds(5) };
        for (var i = 0; i < 50; i++)
        {
            Assert.InRange(s.Backoff(0).TotalMilliseconds, 500, 1500);
            Assert.InRange(s.Backoff(1).TotalMilliseconds, 1000, 3000);
            Assert.InRange(s.Backoff(10).TotalMilliseconds, 2500, 5000);
        }
    }

    [Fact]
    public async Task Session_handshakes_pings_emits_acks_and_reconnects()
    {
        var ct = TestContext.Current.CancellationToken;
        using var server = new Server();
        var dropped = new TaskCompletionSource();
        var cookies = new CookieContainer();
        cookies.Add(new Cookie("session", "c1", "/", "localhost"));
        var serverTask = Task.Run(async () =>
        {
            var peer = await server.AcceptAsync("4", ct);
            Assert.Equal("Bearer tok-1", peer.Request.Headers["Authorization"]);
            Assert.Equal("1", peer.Request.QueryString["v"]); // the URL's query is kept
            Assert.Equal("session=c1", peer.Request.Headers["Cookie"]); // the engine's cookie jar
            await peer.SendAsync(Open, ct);
            Assert.Equal("""40/chat,{"token":"tok-1"}""", await peer.ReceiveAsync(ct));
            await peer.SendAsync("""40/chat,{"sid":"s1"}""", ct);
            await peer.SendAsync("2", ct);
            Assert.Equal("3", await peer.ReceiveAsync(ct)); // pong
            await peer.SendAsync("""42/other,["elsewhere"]""", ct); // another namespace: not ours
            await peer.SendAsync("""42/chat,["hello",{"n":1}]""", ct);
            await peer.SendAsync("""42/chat,7["ask"]""", ct);
            Assert.Equal("43/chat,7[]", await peer.ReceiveAsync(ct)); // the requested ack, empty
            Assert.Equal("""42/chat,0["chat","hi",5]""", await peer.ReceiveAsync(ct)); // the client's emit with ack
            await peer.SendAsync("""43/chat,0["ok"]""", ct);
            await peer.SendAsync("""451-/chat,["file",{"_placeholder":true,"num":0}]""", ct);
            await peer.SendBinaryAsync([1, 2, 3], ct);
            await dropped.Task.WaitAsync(ct);
            peer.Abort(); // the network drops: the client reconnects

            var again = await server.AcceptAsync("4", ct);
            await again.SendAsync(Open, ct);
            Assert.Equal("""40/chat,{"token":"tok-1"}""", await again.ReceiveAsync(ct));
            await again.SendAsync("""40/chat,{"sid":"s2"}""", ct);
            await again.SendAsync("41/chat,", ct); // the server disconnects the client: no reconnect
            try { await again.ReceiveAsync(ct); }
            catch (WebSocketException) { }
        }, ct);

        List<SocketIoMessage> log = [];
        await using var session = new SocketIoSession(new HttpEngine(cookies))
        {
            Reconnect = true, ReconnectDelay = TimeSpan.FromMilliseconds(20), ReconnectDelayMax = TimeSpan.FromMilliseconds(100),
        };
        session.Message += m => { lock (log) log.Add(m); };
        var vars = new VariableContext { Environment = { ["tok"] = "tok-1" } };
        var request = new RequestItem
        {
            Kind = RequestKind.SocketIo, Url = $"http://localhost:{server.Port}/chat?v=1",
            Auth = new AuthConfig { Type = AuthType.Bearer, Values = { [AuthKeys.Token] = "{{tok}}" } },
            SocketIo = new() { Auth = """{"token":"{{tok}}"}""" },
        };
        await session.ConnectAsync(request, vars, ct);
        Assert.Equal("/chat", session.Namespace);
        await WaitFor(log, l => l.Any(m => m is { Kind: SocketIoMessageKind.Ack, Direction: SocketIoDirection.Sent }));
        await session.EmitAsync("chat", [new() { Value = "hi", Json = false }, new() { Value = "5" }], withAck: true, ct);
        await WaitFor(log, l => l.Any(m => m.Event == "file"));
        dropped.SetResult();
        await WaitFor(log, l => l[^1].Status == SseStatus.Closed);
        await serverTask;

        lock (log)
        {
            Assert.Equal(
            [
                (SocketIoDirection.Received, SocketIoMessageKind.Event, "hello", """[{"n":1}]""", (int?)null),
                (SocketIoDirection.Received, SocketIoMessageKind.Event, "ask", "[]", 7),
                (SocketIoDirection.Sent, SocketIoMessageKind.Ack, "ask", "[]", 7),
                (SocketIoDirection.Sent, SocketIoMessageKind.Event, "chat", """["hi",5]""", 0),
                (SocketIoDirection.Received, SocketIoMessageKind.Ack, "", """["ok"]""", 0),
                (SocketIoDirection.Received, SocketIoMessageKind.Event, "file", """["[binary 3 bytes] AQID"]""", null),
            ], log.Where(m => m.Kind != SocketIoMessageKind.Note).Select(m => (m.Direction, m.Kind, m.Event, m.Args, m.AckId)));
            var notes = log.Where(m => m.Kind == SocketIoMessageKind.Note).ToList();
            Assert.Equal([SseStatus.Open, SseStatus.Reconnecting, SseStatus.Open, SseStatus.Closed], notes.Select(n => n.Status!.Value));
            Assert.Equal(("Connected to /chat (sid s1)", "Reconnected to /chat (sid s2)", "The server disconnected the client"), (notes[0].Args, notes[2].Args, notes[3].Args));
        }
    }

    [Fact]
    public async Task Connect_error_fails_the_connect()
    {
        var ct = TestContext.Current.CancellationToken;
        using var server = new Server();
        var serverTask = Task.Run(async () =>
        {
            var peer = await server.AcceptAsync("4", ct);
            await peer.SendAsync(Open, ct);
            Assert.Equal("40", await peer.ReceiveAsync(ct));
            await peer.SendAsync("""44{"message":"Not authorized"}""", ct);
            try { await peer.ReceiveAsync(ct); }
            catch (WebSocketException) { }
        }, ct);
        await using var session = new SocketIoSession(new HttpEngine(new CookieContainer())) { Reconnect = true };
        var request = new RequestItem { Kind = RequestKind.SocketIo, Url = $"ws://localhost:{server.Port}", SocketIo = new() };
        var ex = await Assert.ThrowsAsync<SocketIoException>(() => session.ConnectAsync(request, new VariableContext(), ct));
        Assert.Equal("Not authorized", ex.Message);
        await serverTask;
    }

    [Fact]
    public async Task Engine_io_3_client_sends_the_pings()
    {
        var ct = TestContext.Current.CancellationToken;
        using var server = new Server();
        var serverTask = Task.Run(async () =>
        {
            var peer = await server.AcceptAsync("3", ct);
            await peer.SendAsync("""0{"sid":"v2","upgrades":[],"pingInterval":50,"pingTimeout":5000}""", ct);
            await peer.SendAsync("40", ct); // a v2 server joins "/" by itself
            Assert.Equal("2", await peer.ReceiveAsync(ct));
            await peer.SendAsync("3", ct);
            await peer.SendAsync("""42["news",{"v":2}]""", ct);
            Assert.Equal("2", await peer.ReceiveAsync(ct)); // and again
            await peer.SendAsync("3", ct);
            string? text;
            while ((text = await peer.ReceiveAsync(ct)) == "2") await peer.SendAsync("3", ct);
            Assert.Equal("41", text); // the client leaves the namespace on disconnect
        }, ct);
        List<SocketIoMessage> log = [];
        await using var session = new SocketIoSession(new HttpEngine(new CookieContainer()));
        session.Message += m => { lock (log) log.Add(m); };
        var request = new RequestItem
        {
            Kind = RequestKind.SocketIo, Url = $"http://localhost:{server.Port}/", SocketIo = new() { EngineIo = 3, Auth = """{"ignored":true}""" },
        };
        await session.ConnectAsync(request, new VariableContext(), ct);
        await WaitFor(log, l => l.Any(m => m.Event == "news"));
        await Task.Delay(150, ct); // a few heartbeats
        await session.DisconnectAsync();
        await serverTask;
        lock (log)
        {
            Assert.Equal("""[{"v":2}]""", log.Single(m => m.Event == "news").Args);
            Assert.Equal(("Disconnected", SseStatus.Closed), (log[^1].Args, log[^1].Status));
        }
    }

    static async Task WaitFor(List<SocketIoMessage> log, Func<List<SocketIoMessage>, bool> done)
    {
        for (var i = 0; i < 500; i++)
        {
            lock (log)
                if (log.Count > 0 && done(log)) return;
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        lock (log) Assert.Fail("Timed out; log: " + string.Join(" | ", log.Select(m => $"{m.Kind} {m.Event} {m.Args}")));
    }

    /// <summary>A minimal Socket.IO-speaking server: an <see cref="HttpListener"/> WebSocket the test scripts frame by frame.</summary>
    sealed class Server : IDisposable
    {
        readonly HttpListener _listener;

        public Server()
        {
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            Port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            _listener = new HttpListener { Prefixes = { $"http://localhost:{Port}/" } };
            _listener.Start();
        }

        public int Port { get; }

        public async Task<Peer> AcceptAsync(string engineIo, CancellationToken ct)
        {
            var ctx = await _listener.GetContextAsync().WaitAsync(ct);
            Assert.Equal("/socket.io/", ctx.Request.Url!.AbsolutePath);
            Assert.Equal((engineIo, "websocket"), (ctx.Request.QueryString["EIO"], ctx.Request.QueryString["transport"]));
            return new Peer((await ctx.AcceptWebSocketAsync(null)).WebSocket, ctx.Request);
        }

        public void Dispose() => _listener.Close();
    }

    sealed class Peer(WebSocket ws, HttpListenerRequest request)
    {
        public HttpListenerRequest Request => request;

        public Task SendAsync(string text, CancellationToken ct) => ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);
        public Task SendBinaryAsync(byte[] bytes, CancellationToken ct) => ws.SendAsync(bytes, WebSocketMessageType.Binary, true, ct);
        public void Abort() => ws.Abort();

        /// <summary>The next text message; null when the client closed.</summary>
        public async Task<string?> ReceiveAsync(CancellationToken ct)
        {
            var buffer = new byte[4096];
            using var message = new MemoryStream();
            while (true)
            {
                var r = await ws.ReceiveAsync(buffer, ct);
                if (r.MessageType == WebSocketMessageType.Close) return null;
                message.Write(buffer, 0, r.Count);
                if (r.EndOfMessage) return Encoding.UTF8.GetString(message.ToArray());
            }
        }
    }
}
