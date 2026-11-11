using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PostFree.Core.Vnc;

namespace PostFree.Core.Tests;

/// <summary>
/// The VNC client: the DES password response, addresses, and the handshake and every encoding against a scripted server over TCP
/// and over a WebSocket; then live servers: x11vnc in Docker (TCP and websockify) and, when asked, a throwaway Proxmox VM.
/// </summary>
public sealed class VncTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Auth_response_is_the_challenge_des_encrypted_with_the_bit_reversed_password()
    {
        var challenge = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        // openssl enc -des-ecb -K 0E86CECEEEF64E26 -nopad ("password", each byte's bits reversed)
        Assert.Equal(Convert.FromHexString("b866924125c8eebb9debc1db61c538e2"), VncClient.AuthResponse(challenge, "password"));
        // Only the first 8 characters count.
        Assert.Equal(VncClient.AuthResponse(challenge, "password"), VncClient.AuthResponse(challenge, "password-and-more"));
        Assert.Throws<VncAuthenticationException>(() => VncClient.AuthResponse(challenge, ""));
    }

    [Theory]
    [InlineData("host", "host", 5900)]
    [InlineData("host:1", "host", 5901)]
    [InlineData("host:5905", "host", 5905)]
    [InlineData("host::42", "host", 42)]
    [InlineData("10.0.0.5:0", "10.0.0.5", 5900)]
    [InlineData("[fe80::1]:5901", "fe80::1", 5901)]
    [InlineData("[fe80::1]", "fe80::1", 5900)]
    public void Addresses_parse_to_tcp_targets(string text, string host, int port)
    {
        var target = VncTarget.Parse(text, "pw")!;
        Assert.Equal((host, port, "pw"), (target.Host, target.Port, target.Password));
        Assert.Null(target.WebSocketUri);
    }

    [Fact]
    public void WebSocket_urls_parse_and_print_without_their_ticket()
    {
        var target = VncTarget.Parse("wss://pve:8006/api2/json/vncwebsocket?port=5900&vncticket=SECRET")!;
        Assert.Equal("pve", target.WebSocketUri!.Host);
        Assert.DoesNotContain("SECRET", target.ToString(), StringComparison.Ordinal);
        Assert.Null(VncTarget.Parse(""));
        Assert.Null(VncTarget.Parse("host:99999"));
    }

    // ---- A scripted server ----

    /// <summary>Big-endian message building, pixels little-endian BGRX as the client asks for.</summary>
    sealed class Bytes
    {
        readonly List<byte> _b = [];
        public Bytes U8(params int[] v) { foreach (var x in v) _b.Add((byte)x); return this; }
        public Bytes U16(int v) => U8(v >> 8, v);
        public Bytes U32(long v) => U8((int)(v >> 24), (int)(v >> 16), (int)(v >> 8), (int)v);
        public Bytes Pixel(uint p) => U8((int)p, (int)(p >> 8), (int)(p >> 16), (int)(p >> 24));
        public Bytes CPixel(uint p) => U8((int)p, (int)(p >> 8), (int)(p >> 16));
        public Bytes Raw(byte[] data) { _b.AddRange(data); return this; }
        public Bytes Text(string s) => U32(s.Length).Raw(Encoding.Latin1.GetBytes(s));
        public Bytes Rect(int x, int y, int w, int h, int encoding) => U16(x).U16(y).U16(w).U16(h).U32((uint)encoding);
        public byte[] ToArray() => [.. _b];
        public int Count => _b.Count;
    }

    /// <summary>One connection from the client, with exact reads.</summary>
    sealed class Peer(Stream stream) : IAsyncDisposable
    {
        public async Task<byte[]> Read(int n)
        {
            var b = new byte[n];
            await stream.ReadExactlyAsync(b, Ct);
            return b;
        }

        public async Task Write(Bytes b) => await stream.WriteAsync(b.ToArray(), Ct);
        public ValueTask DisposeAsync() => stream.DisposeAsync();

        /// <summary>The server side of RFB 3.8 with <paramref name="security"/>, up to the client's first update request.</summary>
        public async Task Handshake(int security, int width, int height, string? password = null, string version = "RFB 003.008\n")
        {
            await Write(new Bytes().Raw(Encoding.ASCII.GetBytes(version)));
            var reply = Encoding.ASCII.GetString(await Read(12));
            var v33 = reply == "RFB 003.003\n";
            if (v33) await Write(new Bytes().U32(security));
            else
            {
                await Write(new Bytes().U8(1, security));
                Assert.Equal(security, (await Read(1))[0]);
            }
            if (security == 2)
            {
                var challenge = Enumerable.Range(100, 16).Select(i => (byte)i).ToArray();
                await Write(new Bytes().Raw(challenge));
                var answer = await Read(16);
                var ok = answer.AsSpan().SequenceEqual(VncClient.AuthResponse(challenge, password!));
                await Write(ok ? new Bytes().U32(0) : new Bytes().U32(1).Text("Authentication failed"));
                if (!ok) return;
            }
            else if (!v33) await Write(new Bytes().U32(0));
            Assert.Equal(1, (await Read(1))[0]); // shared
            await Write(new Bytes().U16(width).U16(height).Raw(new byte[16]).Text("fake desktop"));
            var format = await Read(20);
            Assert.Equal(new byte[] { 0, 0, 0, 0, 32, 24, 0, 1 }, format[..8]);
            var encodings = await Read(4);
            await Read(BinaryPrimitives.ReadUInt16BigEndian(encodings.AsSpan(2)) * 4);
            var request = await Read(10);
            Assert.Equal((3, 0), (request[0], request[1])); // a full (non-incremental) update first
        }
    }

    static async Task<(VncClient Client, Peer Server, TcpListener Listener)> Connect(int security, int width, int height, string? password = null, string version = "RFB 003.008\n")
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var client = new VncClient();
        var connecting = client.ConnectAsync(VncTarget.Tcp("127.0.0.1", port, password), Ct);
        var server = new Peer((await listener.AcceptTcpClientAsync(Ct)).GetStream());
        await server.Handshake(security, width, height, password, version);
        await connecting;
        return (client, server, listener);
    }

    static Task<T> Next<T>(Action<Action<T>> subscribe)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscribe(v => tcs.TrySetResult(v));
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    static uint At(VncFramebuffer fb, int x, int y)
    {
        lock (fb.Sync) return fb.Pixels[y * fb.Width + x];
    }

    const uint Red = 0xFFFF0000, Green = 0xFF00FF00, Blue = 0xFF0000FF, White = 0xFFFFFFFF, Black = 0xFF000000, Grey = 0xFF808080;

    [Fact]
    public async Task Every_encoding_lands_in_the_framebuffer_and_input_goes_out()
    {
        var (client, server, listener) = await Connect(security: 2, width: 100, height: 40, password: "secret");
        await using var _ = server;
        using var __ = client;
        Assert.Equal("fake desktop", client.DesktopName);
        Assert.Equal((100, 40), (client.Framebuffer.Width, client.Framebuffer.Height));

        var update = new Bytes().U8(0, 0).U16(0xFFFF); // as many rectangles as follow, up to LastRect
        update.Rect(0, 0, 0, 0, -258); // QEMU extended key events

        // Raw 4×2 at (0, 0).
        update.Rect(0, 0, 4, 2, 0);
        foreach (var p in new[] { Red, Green, Blue, White, Black, Grey, Red, Green }) update.Pixel(p);

        // Hextile 20×18 at (10, 0): tiles 16×16, 4×16, 16×2, 4×2.
        update.Rect(10, 0, 20, 18, 5);
        update.U8(2 | 4 | 8).Pixel(Blue).Pixel(Red).U8(1).U8(0x11).U8(0x10); // blue tile, a red 2×1 at (1, 1)
        update.U8(1); // raw 4×16
        for (var i = 0; i < 64; i++) update.Pixel(Green);
        update.U8(8 | 16).U8(1).Pixel(White).U8(0x00).U8(0x00); // background carries over (blue); a white pixel at (0, 0)
        update.U8(0); // blue again

        // ZRLE 70×10 at (0, 20), then a second rectangle on the same zlib stream.
        var zbuffer = new MemoryStream();
        var zlib = new ZLibStream(zbuffer, CompressionLevel.Fastest);
        byte[] Compress(Bytes tiles)
        {
            var start = zbuffer.Length;
            zlib.Write(tiles.ToArray());
            zlib.Flush(); // a sync flush per rectangle, as servers do
            return zbuffer.ToArray()[(int)start..];
        }
        var tiles = new Bytes();
        // Tile 64×10: palette RLE (2 colours): 600 red then 40 green.
        tiles.U8(128 + 2).CPixel(Red).CPixel(Green);
        tiles.U8(0x80 | 0).U8(255, 255, 89); // a run of 1 + 255 + 255 + 89 = 600
        tiles.U8(0x80 | 1).U8(39); // 40 green
        // Tile 6×10: packed palette, 2 colours, 1 bit per pixel, rows byte-aligned: 101010 per row.
        tiles.U8(2).CPixel(White).CPixel(Black);
        for (var row = 0; row < 10; row++) tiles.U8(0b0101_0100);
        var zrle1 = Compress(tiles);
        update.Rect(0, 20, 70, 10, 16).U32(zrle1.Length).Raw(zrle1);

        var tiles2 = new Bytes();
        // 10×4 at (80, 0): plain RLE: 20 grey, 20 blue.
        tiles2.U8(128).CPixel(Grey).U8(19).CPixel(Blue).U8(19);
        var zrle2 = Compress(tiles2);
        update.Rect(80, 0, 10, 4, 16).U32(zrle2.Length).Raw(zrle2);

        // CopyRect: the raw 4×2 to (40, 0).
        update.Rect(40, 0, 4, 2, 1).U16(0).U16(0);
        // A 2×2 cursor, hotspot (1, 0), top row shown.
        update.Rect(1, 0, 2, 2, -239).Pixel(Red).Pixel(Green).Pixel(Blue).Pixel(White).U8(0b1100_0000).U8(0);
        update.Rect(0, 0, 0, 0, -224); // LastRect

        var frame = Next<bool>(a => client.FrameUpdated += () => a(true));
        var cursor = Next<VncCursor>(a => client.CursorChanged += a);
        await server.Write(update);
        await frame;
        var fb = client.Framebuffer;

        Assert.Equal((Red, Green, White, Grey), (At(fb, 0, 0), At(fb, 1, 0), At(fb, 3, 0), At(fb, 1, 1))); // raw
        Assert.Equal((Blue, Red, Red, Blue), (At(fb, 10, 0), At(fb, 11, 1), At(fb, 12, 1), At(fb, 13, 1))); // hextile tile 1
        Assert.Equal((Green, Green), (At(fb, 26, 0), At(fb, 29, 15))); // raw tile
        Assert.Equal((White, Blue, Blue), (At(fb, 10, 16), At(fb, 11, 16), At(fb, 27, 17))); // carried-over background
        Assert.Equal((Red, Red, Green, Green), (At(fb, 0, 20), At(fb, 63, 28), At(fb, 24, 29), At(fb, 63, 29))); // palette RLE
        Assert.Equal((Red, Green), (At(fb, 23, 29), At(fb, 24, 29)));
        Assert.Equal((White, Black, White, Black), (At(fb, 64, 20), At(fb, 65, 20), At(fb, 66, 25), At(fb, 69, 29))); // packed palette
        Assert.Equal((Grey, Grey, Blue, Blue), (At(fb, 80, 0), At(fb, 89, 1), At(fb, 80, 2), At(fb, 89, 3))); // second ZRLE
        Assert.Equal((Red, Green, Black, Grey), (At(fb, 40, 0), At(fb, 41, 0), At(fb, 40, 1), At(fb, 41, 1))); // copied
        var shape = await cursor;
        Assert.Equal((2, 2, 1, 0), (shape.Width, shape.Height, shape.HotX, shape.HotY));
        Assert.Equal(new[] { Red, Green, 0u, 0u }, shape.Pixels);
        Assert.True(client.SupportsExtendedKeys);

        // The next request is incremental.
        var request = await server.Read(10);
        Assert.Equal((3, 1, 100, 40), (request[0], request[1], BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(6)), BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(8))));

        // Keys go as QEMU scancodes (E0-prefixed in the high bit), pointer and clipboard as usual.
        client.SendKey(0xFFFF, 0xE053, down: true);
        Assert.Equal(new byte[] { 255, 0, 0, 1, 0, 0, 0xFF, 0xFF, 0, 0, 0, 0xD3 }, await server.Read(12));
        client.SendPointer(5, 7, 1);
        Assert.Equal(new byte[] { 5, 1, 0, 5, 0, 7 }, await server.Read(6));
        client.SendClipboard("hé\r\nx");
        Assert.Equal(new byte[] { 6, 0, 0, 0, 0, 0, 0, 4, (byte)'h', 0xE9, (byte)'\n', (byte)'x' }, await server.Read(12));

        // Server text and a desktop resize.
        var text = Next<string>(a => client.ClipboardReceived += a);
        await server.Write(new Bytes().U8(3, 0, 0, 0).Text("from the server"));
        Assert.Equal("from the server", await text);
        frame = Next<bool>(a => client.FrameUpdated += () => a(true));
        await server.Write(new Bytes().U8(0, 0).U16(1).Rect(0, 0, 320, 200, -308).U8(1, 0, 0, 0).Raw(new byte[16]));
        await frame;
        Assert.Equal((320, 200), (fb.Width, fb.Height));
        Assert.Equal(new VncRect(0, 0, 320, 200), fb.TakeDirty());

        // The server goes away: one Disconnected with why.
        var ended = Next<Exception>(a => client.Disconnected += a);
        await server.DisposeAsync();
        Assert.IsAssignableFrom<IOException>(await ended); // end of stream, or reset (the client had sent more)
        listener.Stop();
    }

    [Fact]
    public async Task A_wrong_password_fails_with_the_server_s_reason()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new VncClient();
        var connecting = client.ConnectAsync(VncTarget.Tcp("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, "wrong"), Ct);
        await using var server = new Peer((await listener.AcceptTcpClientAsync(Ct)).GetStream());
        await server.Handshake(security: 2, 10, 10, password: "right");
        var e = await Assert.ThrowsAsync<VncAuthenticationException>(() => connecting);
        Assert.Contains("Authentication failed", e.Message, StringComparison.Ordinal);
        listener.Stop();
    }

    [Fact]
    public async Task An_rfb_3_3_server_without_security_works()
    {
        var (client, server, listener) = await Connect(security: 1, 8, 8, version: "RFB 003.003\n");
        await using var _ = server;
        using var __ = client;
        var frame = Next<bool>(a => client.FrameUpdated += () => a(true));
        await server.Write(new Bytes().U8(0, 0).U16(1).Rect(2, 2, 1, 1, 0).Pixel(Blue));
        await frame;
        Assert.Equal(Blue, At(client.Framebuffer, 2, 2));
        Assert.False(client.SupportsExtendedKeys);
        client.SendKey('a', 0x1E, down: true); // no QEMU extension: the keysym
        Assert.Equal(new byte[] { 3, 1 }, (await server.Read(10))[..2]);
        Assert.Equal(new byte[] { 4, 1, 0, 0, 0, 0, 0, (byte)'a' }, await server.Read(8));
        listener.Stop();
    }

    [Fact]
    public async Task A_server_that_never_answers_times_out_and_cancelling_stops_the_connect()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new VncClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var connecting = client.ConnectAsync(VncTarget.Tcp("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port), cts.Token);
        using var accepted = await listener.AcceptTcpClientAsync(Ct); // and says nothing
        cts.CancelAfter(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        listener.Stop();
    }

    [Fact]
    public async Task WebSocket_transport_sends_the_headers_and_the_binary_subprotocol()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.UseWebSockets();
        string? cookie = null, protocol = null;
        app.Map("/vnc", async (HttpContext http) =>
        {
            cookie = http.Request.Headers.Cookie;
            protocol = http.WebSockets.WebSocketRequestedProtocols.FirstOrDefault();
            using var ws = await http.WebSockets.AcceptWebSocketAsync("binary");
            await using var stream = System.Net.WebSockets.WebSocketStream.Create(ws, System.Net.WebSockets.WebSocketMessageType.Binary, ownsWebSocket: false);
            var peer = new Peer(stream);
            await peer.Handshake(security: 2, 16, 16, password: "ticket");
            await peer.Write(new Bytes().U8(0, 0).U16(1).Rect(0, 0, 1, 1, 0).Pixel(Green));
            await peer.Read(10);
        });
        await app.StartAsync(Ct);
        var url = app.Urls.First().Replace("http://", "ws://", StringComparison.Ordinal) + "/vnc?vncticket=x";

        using var client = new VncClient();
        var frame = Next<bool>(a => client.FrameUpdated += () => a(true));
        await client.ConnectAsync(VncTarget.WebSocket(new Uri(url), "ticket", [new("Cookie", "PVEAuthCookie=abc")]), Ct);
        await frame;
        Assert.Equal(Green, At(client.Framebuffer, 0, 0));
        Assert.Equal(("PVEAuthCookie=abc", "binary"), (cookie, protocol));
    }

    /// <summary>Benchmark: inflating and decoding a full-HD ZRLE frame (raw, solid, palette-RLE and packed tiles) on the reader thread.</summary>
    [Fact(Explicit = true)]
    public void Zrle_full_hd_frame_decode_time()
    {
        const int w = 1920, h = 1080;
        var tiles = new Bytes();
        var n = 0;
        for (var ty = 0; ty < h; ty += 64)
        for (var tx = 0; tx < w; tx += 64, n++)
        {
            int tw = Math.Min(64, w - tx), th = Math.Min(64, h - ty);
            switch (n % 4)
            {
                case 0: tiles.U8(0); for (var i = 0; i < tw * th; i++) tiles.CPixel((uint)(i * 2654435761)); break;
                case 1: tiles.U8(1).CPixel(Grey); break;
                case 2: tiles.U8(130).CPixel(Red).CPixel(Blue); for (var i = 0; i < tw * th; i += 100) tiles.U8(0x80 | (i / 100 % 2)).U8(Math.Min(99, tw * th - i - 1)); break;
                default: tiles.U8(4).CPixel(Red).CPixel(Green).CPixel(Blue).CPixel(White); for (var i = 0; i < th * ((tw * 2 + 7) / 8); i++) tiles.U8(0b00011011); break;
            }
        }
        var zbuffer = new MemoryStream();
        using (var zlib = new ZLibStream(zbuffer, CompressionLevel.Fastest, leaveOpen: true)) { zlib.Write(tiles.ToArray()); zlib.Flush(); }
        var compressed = zbuffer.ToArray();
        var pixels = new uint[w * h];
        const int runs = 30;
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < runs; i++)
        {
            using var inflater = new ZrleInflater();
            VncDecoders.Zrle(inflater.Inflate(compressed, compressed.Length), pixels, w, h);
        }
        var line = $"ZRLE 1920x1080 ({compressed.Length / 1024} KB compressed, {tiles.Count / 1024} KB raw): {clock.Elapsed.TotalMilliseconds / runs:0.00} ms per frame, {(GC.GetAllocatedBytesForCurrentThread() - allocated) / runs / 1024} KB allocated per frame (a new inflater each)";
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        Console.WriteLine(line);
    }

    // ---- Live: x11vnc in Docker ----

    [Fact]
    public async Task Live_x11vnc_over_tcp_and_websockify_shows_its_desktop()
    {
        IFutureDockerImage image;
        IContainer container;
        try
        {
            image = new ImageFromDockerfileBuilder()
                .WithDockerfileDirectory(CommonDirectoryPath.GetCallerFileDirectory(), "../../docker/vnc")
                .WithName("postfree-vnc-test:1")
                .WithImageBuildPolicy(PullPolicy.Missing) // built once and kept: bump the tag when the Dockerfile changes
                .WithCleanUp(false)
                .Build();
            await image.CreateAsync(Ct);
            container = new ContainerBuilder(image)
                .WithPortBinding(5900, true)
                .WithPortBinding(6080, true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(5900).UntilInternalTcpPortIsAvailable(6080))
                .Build();
            await container.StartAsync(Ct);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            Assert.Skip($"VNC container unavailable (Docker needed): {ex.GetType().Name}: {ex.Message}");
            return;
        }
        await using var _ = container;
        VncTarget[] targets =
        [
            VncTarget.Tcp(container.Hostname, container.GetMappedPublicPort(5900), "postfree"),
            VncTarget.WebSocket(new Uri($"ws://{container.Hostname}:{container.GetMappedPublicPort(6080)}/"), "postfree"),
        ];
        foreach (var target in targets)
        {
            using var client = new VncClient();
            await client.ConnectAsync(target, Ct);
            Assert.Equal((800, 600), (client.Framebuffer.Width, client.Framebuffer.Height));
            for (var i = 0; i < 100 && (At(client.Framebuffer, 400, 300) & 0xFFFFFF) != 0x3366CC; i++) await Task.Delay(50, Ct); // the first update may be the cursor only
            Assert.Equal(0x3366CCu, At(client.Framebuffer, 400, 300) & 0xFFFFFF); // xsetroot -solid '#3366cc'
            client.SendPointer(10, 10, 0);
            client.SendKey(0xFFE1, 0x2A, down: true); // Shift: accepted, no answer expected
            client.SendKey(0xFFE1, 0x2A, down: false);
        }

        using var refused = new VncClient();
        await Assert.ThrowsAsync<VncAuthenticationException>(() => refused.ConnectAsync(targets[0] with { Password = "nope" }, Ct));
    }

    // ---- Live: a throwaway Proxmox VM ----

    /// <summary>
    /// Opt-in (PF_PVE_URL, PF_PVE_USER, PF_PVE_PASSWORD and PF_PVE_MUTATE=1): creates a diskless VM with a vmid in 9950-9999 named
    /// pf-test-vnc, starts it, opens its console through vncproxy + vncwebsocket, expects the BIOS screen, then stops and deletes
    /// it. It never acts on a VM whose name doesn't start with pf-test-.
    /// </summary>
    [Fact]
    public async Task Live_proxmox_vm_console_over_vncwebsocket()
    {
        var url = Environment.GetEnvironmentVariable("PF_PVE_URL");
        var user = Environment.GetEnvironmentVariable("PF_PVE_USER");
        var password = Environment.GetEnvironmentVariable("PF_PVE_PASSWORD");
        Assert.SkipWhen(string.IsNullOrEmpty(url) || string.IsNullOrEmpty(user) || string.IsNullOrEmpty(password) || Environment.GetEnvironmentVariable("PF_PVE_MUTATE") != "1",
            "Set PF_PVE_URL, PF_PVE_USER, PF_PVE_PASSWORD and PF_PVE_MUTATE=1 to run against a Proxmox server.");
        const string node = "server", name = "pf-test-vnc";
        var baseUri = new Uri(new Uri(url!), "/api2/json/");
        // The lab's self-signed certificate: accepted for this host only.
        using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true, UseCookies = false };
        using var http = new HttpClient(handler) { BaseAddress = baseUri };

        using var login = await http.PostAsync("access/ticket", new FormUrlEncodedContent([new("username", user!), new("password", password!)]), Ct);
        login.EnsureSuccessStatusCode();
        var auth = (await login.Content.ReadFromJsonAsync<JsonObject>(Ct))!["data"]!;
        var cookie = "PVEAuthCookie=" + Uri.EscapeDataString((string)auth["ticket"]!);
        http.DefaultRequestHeaders.Add("Cookie", cookie);
        http.DefaultRequestHeaders.Add("CSRFPreventionToken", (string)auth["CSRFPreventionToken"]!);

        async Task<JsonNode?> Call(HttpMethod method, string path, params KeyValuePair<string, string>[] form)
        {
            using var request = new HttpRequestMessage(method, path) { Content = method == HttpMethod.Get || method == HttpMethod.Delete ? null : new FormUrlEncodedContent(form) };
            using var response = await http.SendAsync(request, Ct);
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {(int)response.StatusCode} {body}");
            return JsonNode.Parse(body)?["data"];
        }
        async Task Wait(JsonNode? upid)
        {
            for (var i = 0; i < 120; i++)
            {
                var status = await Call(HttpMethod.Get, $"nodes/{node}/tasks/{Uri.EscapeDataString((string)upid!)}/status");
                if ((string?)status?["status"] == "stopped")
                {
                    Assert.Equal("OK", (string?)status["exitstatus"]);
                    return;
                }
                await Task.Delay(500, Ct);
            }
            throw new TimeoutException("Proxmox task " + upid);
        }
        async Task<bool> IsOurs(int id) =>
            (await Call(HttpMethod.Get, $"nodes/{node}/qemu"))!.AsArray().FirstOrDefault(v => (int?)v?["vmid"] == id) is { } vm
            && ((string?)vm["name"])?.StartsWith("pf-test-", StringComparison.Ordinal) == true;

        var used = (await Call(HttpMethod.Get, "cluster/resources?type=vm"))!.AsArray().Select(v => (int?)v?["vmid"] ?? 0).ToHashSet();
        var vmid = Enumerable.Range(9950, 50).First(id => !used.Contains(id));
        Assert.InRange(vmid, 9950, 9999);
        try
        {
            await Wait(await Call(HttpMethod.Post, $"nodes/{node}/qemu", new("vmid", $"{vmid}"), new("name", name), new("memory", "64"), new("cores", "1")));
            Assert.True(await IsOurs(vmid));
            await Wait(await Call(HttpMethod.Post, $"nodes/{node}/qemu/{vmid}/status/start"));
            var proxy = (await Call(HttpMethod.Post, $"nodes/{node}/qemu/{vmid}/vncproxy", new("websocket", "1"), new("generate-password", "1")))!;
            var socket = new Uri(baseUri, $"nodes/{node}/qemu/{vmid}/vncwebsocket?port={proxy["port"]}&vncticket={Uri.EscapeDataString((string)proxy["ticket"]!)}");
            var wss = new UriBuilder(socket) { Scheme = "wss" }.Uri;

            using var client = new VncClient();
            var frame = Next<bool>(a => client.FrameUpdated += () => a(true));
            await client.ConnectAsync(VncTarget.WebSocket(wss, (string)proxy["password"]!, [new("Cookie", cookie)], _ => true), Ct);
            await frame;
            Assert.True(client.Framebuffer.Width >= 640);
            // The BIOS draws text within a few seconds: some pixel stops being black.
            var drawn = false;
            for (var i = 0; i < 40 && !drawn; i++)
            {
                lock (client.Framebuffer.Sync) drawn = client.Framebuffer.Pixels.Any(p => (p & 0xFFFFFF) != 0);
                if (!drawn) await Task.Delay(250, Ct);
            }
            Assert.True(drawn, "The console stayed black.");
            Assert.True(client.SupportsExtendedKeys); // QEMU
        }
        finally
        {
            if (await IsOurs(vmid))
            {
                try { await Wait(await Call(HttpMethod.Post, $"nodes/{node}/qemu/{vmid}/status/stop")); }
                catch (Xunit.Sdk.XunitException) { } // already stopped
                await Wait(await Call(HttpMethod.Delete, $"nodes/{node}/qemu/{vmid}?purge=1"));
            }
        }
    }
}
