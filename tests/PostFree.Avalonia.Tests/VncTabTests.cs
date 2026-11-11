using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Storage;
using PostFree.Core.Vnc;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

[CollectionDefinition(nameof(VncTabTests), DisableParallelization = true)]
public sealed class VncTabTestsCollection;

/// <summary>
/// A VNC tab against a scripted server on loopback: the picture lands in the view's bitmap, keys go out as QEMU scancodes and
/// clicks as pointer events at framebuffer coordinates, a dropped connection shows the overlay, Reconnect asks the factory for a
/// fresh target, closing the tab closes the connection.
/// </summary>
[Collection(nameof(VncTabTests))] // the static AppSettings.Current and main windows
public sealed class VncTabTests
{
    const int Width = 64, Height = 48;
    const uint Teal = 0xFF008080, Orange = 0xFFFF8000;

    static async Task Settle(int frames = 3)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    static async Task Until(Func<bool> done, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!done())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("Waited for " + what);
            await Settle(1);
            await Task.Delay(5);
        }
    }

    /// <summary>The server side of one connection: RFB 3.8, no security, up to the client's first update request.</summary>
    sealed class FakeServer(NetworkStream stream) : IDisposable
    {
        public async Task<byte[]> Read(int n)
        {
            var b = new byte[n];
            await stream.ReadExactlyAsync(b).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            return b;
        }

        public Task Write(byte[] b) => stream.WriteAsync(b).AsTask();

        public async Task Handshake()
        {
            await Write("RFB 003.008\n"u8.ToArray());
            await Read(12);
            await Write([1, 1]); // one security type: none
            await Read(1);
            await Write([0, 0, 0, 0]); // SecurityResult: OK
            await Read(1); // ClientInit
            var init = new byte[24 + 4];
            BinaryPrimitives.WriteUInt16BigEndian(init, Width);
            BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2), Height);
            BinaryPrimitives.WriteUInt32BigEndian(init.AsSpan(20), 4);
            "fake"u8.CopyTo(init.AsSpan(24));
            await Write(init);
            await Read(20); // SetPixelFormat
            var encodings = await Read(4);
            await Read(BinaryPrimitives.ReadUInt16BigEndian(encodings.AsSpan(2)) * 4);
            await Read(10); // the first update request
        }

        /// <summary>QEMU extended keys, then the left half <paramref name="left"/> and the right half <paramref name="right"/> as raw pixels.</summary>
        public Task Screen(uint left, uint right)
        {
            var m = new List<byte> { 0, 0, 0, 2 };
            m.AddRange(Rect(0, 0, 0, 0, -258));
            m.AddRange(Rect(0, 0, Width, Height, 0));
            for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
                m.AddRange(BitConverter.GetBytes(x < Width / 2 ? left : right));
            return Write([.. m]);
        }

        static byte[] Rect(int x, int y, int w, int h, int encoding)
        {
            var r = new byte[12];
            BinaryPrimitives.WriteUInt16BigEndian(r, (ushort)x);
            BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(2), (ushort)y);
            BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(4), (ushort)w);
            BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(6), (ushort)h);
            BinaryPrimitives.WriteInt32BigEndian(r.AsSpan(8), encoding);
            return r;
        }

        public void Dispose() => stream.Dispose();
    }

    static uint PixelAt(VncView view, int x, int y)
    {
        using var pixels = view.Bitmap!.Lock();
        return (uint)Marshal.ReadInt32(pixels.Address + y * pixels.RowBytes + x * 4);
    }

    [Fact]
    public Task Vnc_tab_shows_the_screen_sends_input_and_reconnects() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-vnc-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Vnc");
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1200, Height = 800 };
        window.Show();
        await Settle();
        await main.OpenRecentCommand.ExecuteAsync(root);
        await Settle(4);
        var ws = main.Workspace!;

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var targets = 0;
        FakeServer? server = null;
        async Task<FakeServer> Accept()
        {
            var s = new FakeServer((await listener.AcceptTcpClientAsync()).GetStream());
            await s.Handshake();
            return s;
        }

        var accepting = Task.Run(Accept);
        var tab = ws.OpenVnc("Fake VM", _ =>
        {
            targets++;
            return Task.FromResult(VncTarget.Tcp("127.0.0.1", port));
        }, key: "vm:1");
        server = await accepting;
        await Until(() => tab.IsConnected, "the connection");
        Assert.Equal(1, targets);
        Assert.Same(tab, ws.OpenVnc("Fake VM", _ => throw new InvalidOperationException(), key: "vm:1")); // the open tab for the same key

        var view = window.GetVisualDescendants().OfType<VncView>().Single();
        await server.Screen(Teal, Orange);
        await Until(() => view.Bitmap is not null && PixelAt(view, Width - 1, Height - 1) == Orange, "the screen in the bitmap");
        Assert.Equal(Teal, PixelAt(view, 0, 0));
        Assert.Equal(new PixelSize(Width, Height), view.Bitmap!.PixelSize);
        Assert.True(view.Bounds.Width > Width, "fitted to the tab");
        Assert.Equal(new byte[] { 3, 1 }, (await server.Read(10))[..2]); // the next incremental request

        // A key: its scancode (QEMU extended key event), down then up.
        view.Focus();
        window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.A, RawInputModifiers.None);
        Assert.Equal(new byte[] { 255, 0, 0, 1, 0, 0, 0, (byte)'a', 0, 0, 0, 0x1E }, await server.Read(12));
        Assert.Equal(new byte[] { 255, 0, 0, 0, 0, 0, 0, (byte)'a', 0, 0, 0, 0x1E }, await server.Read(12));

        // A click in the middle of the fitted picture is the middle of the framebuffer.
        var middle = view.TranslatePoint(new Point(view.Bounds.Width / 2, view.Bounds.Height / 2), window)!.Value;
        window.MouseDown(middle, MouseButton.Left);
        window.MouseUp(middle, MouseButton.Left);
        var events = new List<byte[]>();
        while (!(events.Count > 1 && events[^1][1] == 0 && events[^2][1] == 1)) events.Add(await server.Read(6)); // a move may come first
        var down = events[^2];
        Assert.Equal(5, down[0]);
        Assert.InRange(BinaryPrimitives.ReadUInt16BigEndian(down.AsSpan(2)), Width / 2 - 1, Width / 2);
        Assert.InRange(BinaryPrimitives.ReadUInt16BigEndian(down.AsSpan(4)), Height / 2 - 1, Height / 2);

        // The server drops the connection: the overlay with Reconnect, the last picture kept.
        server.Dispose();
        await Until(() => tab.State == VncState.Disconnected, "the drop");
        Assert.True(tab.CanReconnect);
        Assert.NotNull(view.Bitmap);

        accepting = Task.Run(Accept);
        var reconnect = tab.ReconnectCommand.ExecuteAsync(null);
        server = await accepting;
        await reconnect;
        Assert.True(tab.IsConnected);
        Assert.Equal(2, targets); // a fresh target (ticket) per connection

        await tab.CloseCommand.ExecuteAsync(null);
        Assert.DoesNotContain(tab, ws.Tabs);
        await Assert.ThrowsAnyAsync<IOException>(async () => // the client closed its end
        {
            while (true) await server.Read(1);
        });
        server.Dispose();
        listener.Stop();
        window.Close();
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    });
}
