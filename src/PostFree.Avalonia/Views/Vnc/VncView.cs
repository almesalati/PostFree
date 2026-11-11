using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using PostFree.Core.Vnc;

namespace PostFree.Desktop.Views;

/// <summary>
/// The remote screen of a <see cref="VncClient"/>: one <see cref="WriteableBitmap"/>, drawn fitted to the control (keeping the
/// aspect) or 1:1 in device pixels (inside a ScrollViewer). The client decodes on its reader thread into its framebuffer; this view
/// coalesces its updates into at most one copy per animation frame, of the changed rows only, so a busy screen costs one short UI
/// step per frame. Mouse and keyboard go to the remote machine (VncView.Keys.cs); the remote pointer shape becomes this control's
/// cursor. With no client (connecting, ended) the last picture stays.
/// </summary>
public sealed partial class VncView : Control
{
    public static readonly StyledProperty<VncClient?> ClientProperty = AvaloniaProperty.Register<VncView, VncClient?>(nameof(Client));
    public static readonly StyledProperty<bool> ScaleToFitProperty = AvaloniaProperty.Register<VncView, bool>(nameof(ScaleToFit), true);

    VncClient? _client;
    WriteableBitmap? _bitmap;
    int _framePending;
    bool _full = true;
    VncCursor? _cursorShape;

    static VncView()
    {
        AffectsMeasure<VncView>(ScaleToFitProperty);
        AffectsRender<VncView>(ScaleToFitProperty);
        FocusableProperty.OverrideDefaultValue<VncView>(true);
    }

    public VncView() => ClipToBounds = true;

    public VncClient? Client { get => GetValue(ClientProperty); set => SetValue(ClientProperty, value); }
    public bool ScaleToFit { get => GetValue(ScaleToFitProperty); set => SetValue(ScaleToFitProperty, value); }

    /// <summary>The picture as last copied (tests, screenshots).</summary>
    internal WriteableBitmap? Bitmap => _bitmap;

    internal int FramesApplied { get; private set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ClientProperty) Attach(change.GetNewValue<VncClient?>());
    }

    void Attach(VncClient? client)
    {
        if (_client is not null)
        {
            _client.FrameUpdated -= OnFrame;
            _client.CursorChanged -= OnCursor;
        }
        _pressed.Clear(); // the old connection is gone with whatever it had held
        (_client, _buttons, _lastX, _lastY) = (client, 0, -1, -1);
        if (client is null) return;
        client.FrameUpdated += OnFrame;
        client.CursorChanged += OnCursor;
        _full = true;
        RequestFrame();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _full = true; // frames were skipped while out of the tree
        RequestFrame();
    }

    // ---- Frames ----

    /// <summary>Reader thread: at most one frame request in flight.</summary>
    void OnFrame()
    {
        if (Interlocked.Exchange(ref _framePending, 1) == 0) Dispatcher.UIThread.Post(RequestFrame, DispatcherPriority.Render);
    }

    void RequestFrame()
    {
        Volatile.Write(ref _framePending, 1);
        if (TopLevel.GetTopLevel(this) is { } top) top.RequestAnimationFrame(_ => ApplyFrame());
        else Volatile.Write(ref _framePending, 0);
    }

    /// <summary>Copies what changed since the last frame (all of it after a resize) into the bitmap, under the framebuffer's lock.</summary>
    void ApplyFrame()
    {
        Volatile.Write(ref _framePending, 0);
        if (_client is not { } client) return;
        var start = Perf.Now;
        var fb = client.Framebuffer;
        var resized = false;
        lock (fb.Sync)
        {
            var dirty = fb.TakeDirty();
            if (fb.Width == 0 || fb.Height == 0) return;
            if (_bitmap is null || _bitmap.PixelSize.Width != fb.Width || _bitmap.PixelSize.Height != fb.Height)
            {
                _bitmap?.Dispose(); // the renderer holds its own reference to a frame in flight
                _bitmap = new WriteableBitmap(new PixelSize(fb.Width, fb.Height), new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Opaque);
                resized = _full = true;
            }
            if (_full) dirty = new VncRect(0, 0, fb.Width, fb.Height);
            _full = false;
            if (dirty.IsEmpty) return;
            using var target = _bitmap.Lock();
            var pixels = Unsafe.As<int[]>(fb.Pixels); // same layout; Marshal.Copy takes int[]
            if (dirty.X == 0 && dirty.Width == fb.Width && target.RowBytes == fb.Width * 4)
                Marshal.Copy(pixels, dirty.Y * fb.Width, target.Address + dirty.Y * target.RowBytes, dirty.Height * fb.Width);
            else
                for (var y = dirty.Y; y < dirty.Y + dirty.Height; y++)
                    Marshal.Copy(pixels, y * fb.Width + dirty.X, target.Address + y * target.RowBytes + dirty.X * 4, dirty.Width);
        }
        if (resized) InvalidateMeasure();
        InvalidateVisual();
        FramesApplied++;
        var ms = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (ms > 8) Perf.Log("vnc frame (copy)", ms);
    }

    // ---- Layout and drawing ----

    double Scaling => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!ScaleToFit && _bitmap is { } b) return new Size(b.PixelSize.Width / Scaling, b.PixelSize.Height / Scaling);
        return new Size(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);
    }

    /// <summary>Where the picture goes: fitted and centred, or 1:1 in device pixels at the top left.</summary>
    Rect Destination()
    {
        if (_bitmap is not { } b) return default;
        double w = b.PixelSize.Width, h = b.PixelSize.Height;
        if (!ScaleToFit) return new Rect(0, 0, w / Scaling, h / Scaling);
        var scale = Math.Min(Bounds.Width / w, Bounds.Height / h);
        if (!(scale > 0)) return default;
        return new Rect((Bounds.Width - w * scale) / 2, (Bounds.Height - h * scale) / 2, w * scale, h * scale);
    }

    public override void Render(DrawingContext context)
    {
        if (_bitmap is not { } b || Destination() is not { Width: > 0 } destination) return;
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = ScaleToFit ? BitmapInterpolationMode.MediumQuality : BitmapInterpolationMode.None }))
            context.DrawImage(b, new Rect(0, 0, b.PixelSize.Width, b.PixelSize.Height), destination);
    }

    // ---- Remote pointer shape ----

    void OnCursor(VncCursor shape)
    {
        if (Interlocked.Exchange(ref _cursorShape, shape) is null) Dispatcher.UIThread.Post(ApplyCursor);
    }

    void ApplyCursor()
    {
        if (Interlocked.Exchange(ref _cursorShape, null) is not { } shape) return;
        var old = Cursor;
        if (shape.Width == 0 || shape.Height == 0) Cursor = new Cursor(StandardCursorType.None);
        else
        {
            var handle = GCHandle.Alloc(shape.Pixels, GCHandleType.Pinned);
            try
            {
                var bitmap = new Bitmap(PixelFormats.Bgra8888, AlphaFormat.Premul, handle.AddrOfPinnedObject(), new PixelSize(shape.Width, shape.Height), new Vector(96, 96), shape.Width * 4);
                Cursor = new Cursor(bitmap, new PixelPoint(shape.HotX, shape.HotY));
            }
            finally { handle.Free(); }
        }
        old?.Dispose();
    }

    // ---- Mouse ----

    int _buttons, _lastX = -1, _lastY = -1;
    double _wheelX, _wheelY;

    /// <summary>A point of the control → framebuffer pixel (clamped), or null with nothing drawn yet.</summary>
    (int X, int Y)? ToRemote(Point p)
    {
        var d = Destination();
        if (_bitmap is not { } b || d.Width <= 0 || d.Height <= 0) return null;
        return (Math.Clamp((int)((p.X - d.X) * b.PixelSize.Width / d.Width), 0, b.PixelSize.Width - 1),
            Math.Clamp((int)((p.Y - d.Y) * b.PixelSize.Height / d.Height), 0, b.PixelSize.Height - 1));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        Pointer(e);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        Pointer(e);
        e.Handled = true; // no context menu: the right button is the remote machine's
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Pointer(e);
    }

    void Pointer(PointerEventArgs e)
    {
        if (_client is not { } client) return;
        var point = e.GetCurrentPoint(this);
        var p = point.Properties;
        var buttons = (p.IsLeftButtonPressed ? 1 : 0) | (p.IsMiddleButtonPressed ? 2 : 0) | (p.IsRightButtonPressed ? 4 : 0);
        if (ToRemote(point.Position) is not { } at || (at.X == _lastX && at.Y == _lastY && buttons == _buttons)) return;
        (_lastX, _lastY, _buttons) = (at.X, at.Y, buttons);
        client.SendPointer(at.X, at.Y, buttons);
    }

    /// <summary>Wheel steps are button 4 / 5 (vertical) and 6 / 7 (horizontal) clicks; a trackpad's fractions add up to whole steps.</summary>
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        e.Handled = true;
        if (_client is not { } client || ToRemote(e.GetPosition(this)) is not { } at) return;
        (_lastX, _lastY) = at;
        _wheelY += e.Delta.Y;
        _wheelX += e.Delta.X;
        for (; _wheelY >= 1; _wheelY--) Click(client, 8);
        for (; _wheelY <= -1; _wheelY++) Click(client, 16);
        for (; _wheelX >= 1; _wheelX--) Click(client, 32);
        for (; _wheelX <= -1; _wheelX++) Click(client, 64);
    }

    void Click(VncClient client, int button)
    {
        client.SendPointer(_lastX, _lastY, _buttons | button);
        client.SendPointer(_lastX, _lastY, _buttons);
    }
}
