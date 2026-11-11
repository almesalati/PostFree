namespace PostFree.Core.Vnc;

/// <summary>A rectangle of the remote screen, in framebuffer pixels.</summary>
public readonly record struct VncRect(int X, int Y, int Width, int Height)
{
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>
/// The remote screen: 32-bit pixels, BGRA in memory (the pixel format the client asks for), so rows copy straight into a
/// Bgra8888 bitmap. The alpha byte is whatever the server sends: draw it as opaque. The session's reader thread writes it a
/// rectangle at a time under <see cref="Sync"/> (decoding happens before, outside the lock); the UI takes the lock, copies
/// <see cref="TakeDirty"/> and releases it.
/// </summary>
public sealed class VncFramebuffer
{
    public Lock Sync { get; } = new();
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>Row-major, <see cref="Width"/> per row. Replaced (not resized) when the desktop size changes.</summary>
    public uint[] Pixels { get; private set; } = [];

    int _x0 = int.MaxValue, _y0 = int.MaxValue, _x1, _y1;

    /// <summary>The area changed since the last call (empty when nothing did), and resets it. Under <see cref="Sync"/>.</summary>
    public VncRect TakeDirty()
    {
        var r = _x1 > _x0 && _y1 > _y0 ? new VncRect(_x0, _y0, _x1 - _x0, _y1 - _y0) : default;
        (_x0, _y0, _x1, _y1) = (int.MaxValue, int.MaxValue, 0, 0);
        return r;
    }

    internal void Resize(int width, int height)
    {
        lock (Sync)
        {
            if (width == Width && height == Height) return;
            (Width, Height) = (width, height);
            Pixels = new uint[width * height];
            Dirty(0, 0, width, height);
        }
    }

    /// <summary>Clips a rectangle to the screen; false when nothing is left.</summary>
    bool Clip(ref int x, ref int y, ref int w, ref int h, out int sx, out int sy)
    {
        (sx, sy) = (x < 0 ? -x : 0, y < 0 ? -y : 0);
        x += sx;
        y += sy;
        w = Math.Min(w - sx, Width - x);
        h = Math.Min(h - sy, Height - y);
        return w > 0 && h > 0;
    }

    void Dirty(int x, int y, int w, int h)
    {
        _x0 = Math.Min(_x0, x);
        _y0 = Math.Min(_y0, y);
        _x1 = Math.Max(_x1, x + w);
        _y1 = Math.Max(_y1, y + h);
    }

    /// <summary>Copies <paramref name="w"/>×<paramref name="h"/> pixels (rows of <paramref name="w"/>) to (x, y).</summary>
    internal void Blit(int x, int y, int w, int h, ReadOnlySpan<uint> source)
    {
        var stride = w;
        lock (Sync)
        {
            if (!Clip(ref x, ref y, ref w, ref h, out var sx, out var sy)) return;
            for (var row = 0; row < h; row++)
                source.Slice((sy + row) * stride + sx, w).CopyTo(Pixels.AsSpan((y + row) * Width + x, w));
            Dirty(x, y, w, h);
        }
    }

    /// <summary>CopyRect: the screen area at (sx, sy) moves to (x, y); the two may overlap.</summary>
    internal void Copy(int sx, int sy, int x, int y, int w, int h)
    {
        lock (Sync)
        {
            if (sx < 0 || sy < 0 || x < 0 || y < 0) return;
            w = Math.Min(w, Math.Min(Width - sx, Width - x));
            h = Math.Min(h, Math.Min(Height - sy, Height - y));
            if (w <= 0 || h <= 0) return;
            var pixels = Pixels.AsSpan();
            // Moving down: bottom row first, so a source row is read before it is overwritten (Span.CopyTo handles overlap within a row).
            for (var i = 0; i < h; i++)
            {
                var row = y > sy ? h - 1 - i : i;
                pixels.Slice((sy + row) * Width + sx, w).CopyTo(pixels.Slice((y + row) * Width + x, w));
            }
            Dirty(x, y, w, h);
        }
    }
}
