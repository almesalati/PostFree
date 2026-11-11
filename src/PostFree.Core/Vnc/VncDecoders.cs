using System.IO.Compression;

namespace PostFree.Core.Vnc;

/// <summary>
/// The rectangle encodings, each decoding into a <c>w × h</c> pixel buffer (rows of <c>w</c>) that the session then copies into the
/// framebuffer in one locked step. Pixels are 32-bit BGRX (the client's pixel format); ZRLE's 3-byte CPIXELs get an opaque alpha.
/// </summary>
static class VncDecoders
{
    /// <summary>Hextile: 16×16 tiles, each raw or a background with filled subrectangles. Background and foreground carry over between tiles.</summary>
    public static void Hextile(RfbReader r, Span<uint> rect, int w, int h)
    {
        uint bg = 0, fg = 0;
        for (var ty = 0; ty < h; ty += 16)
        for (var tx = 0; tx < w; tx += 16)
        {
            int tw = Math.Min(16, w - tx), th = Math.Min(16, h - ty);
            var tile = rect[(ty * w + tx)..];
            var mask = r.U8();
            if ((mask & 1) != 0) // raw
            {
                for (var y = 0; y < th; y++) r.ReadPixels(tile.Slice(y * w, tw));
                continue;
            }
            if ((mask & 2) != 0) bg = r.Pixel();
            Fill(tile, w, 0, 0, tw, th, bg);
            if ((mask & 4) != 0) fg = r.Pixel();
            if ((mask & 8) == 0) continue;
            var count = r.U8();
            for (var i = 0; i < count; i++)
            {
                var color = (mask & 16) != 0 ? r.Pixel() : fg;
                int xy = r.U8(), wh = r.U8();
                int sx = xy >> 4, sy = xy & 15;
                Fill(tile, w, sx, sy, Math.Min((wh >> 4) + 1, tw - sx), Math.Min((wh & 15) + 1, th - sy), color);
            }
        }
    }

    static void Fill(Span<uint> tile, int stride, int x, int y, int w, int h, uint color)
    {
        if (w <= 0) return;
        for (var row = y; row < y + h; row++) tile.Slice(row * stride + x, w).Fill(color);
    }

    /// <summary>ZRLE (already inflated): 64×64 tiles, each raw, solid, packed palette, plain RLE or palette RLE, of 3-byte CPIXELs.</summary>
    public static void Zrle(ReadOnlySpan<byte> data, Span<uint> rect, int w, int h)
    {
        Span<uint> palette = stackalloc uint[128];
        var p = 0;
        for (var ty = 0; ty < h; ty += 64)
        for (var tx = 0; tx < w; tx += 64)
        {
            int tw = Math.Min(64, w - tx), th = Math.Min(64, h - ty), total = tw * th;
            var tile = rect[(ty * w + tx)..];
            int sub = data[p++];
            if (sub == 0)
            {
                for (var y = 0; y < th; y++)
                {
                    var row = tile.Slice(y * w, tw);
                    for (var x = 0; x < tw; x++, p += 3) row[x] = CPixel(data, p);
                }
            }
            else if (sub == 1)
            {
                Fill(tile, w, 0, 0, tw, th, CPixel(data, p));
                p += 3;
            }
            else if (sub <= 16)
            {
                for (var i = 0; i < sub; i++, p += 3) palette[i] = CPixel(data, p);
                var bits = sub == 2 ? 1 : sub <= 4 ? 2 : 4;
                var mask = (1 << bits) - 1;
                for (var y = 0; y < th; y++) // each row starts on a byte
                {
                    var row = tile.Slice(y * w, tw);
                    int shift = 0, b = 0;
                    for (var x = 0; x < tw; x++)
                    {
                        if (shift == 0) (b, shift) = (data[p++], 8);
                        shift -= bits;
                        row[x] = palette[(b >> shift) & mask];
                    }
                }
            }
            else if (sub == 128)
            {
                for (var i = 0; i < total;)
                {
                    var color = CPixel(data, p);
                    p += 3;
                    Run(tile, w, tw, ref i, Math.Min(RunLength(data, ref p), total - i), color);
                }
            }
            else if (sub >= 130)
            {
                var size = sub - 128;
                for (var i = 0; i < size; i++, p += 3) palette[i] = CPixel(data, p);
                for (var i = 0; i < total;)
                {
                    int index = data[p++], length = 1;
                    if ((index & 128) != 0)
                    {
                        index &= 127;
                        length = RunLength(data, ref p);
                    }
                    Run(tile, w, tw, ref i, Math.Min(length, total - i), palette[index]);
                }
            }
            else throw new InvalidDataException($"ZRLE subencoding {sub} is not defined.");
        }
    }

    static uint CPixel(ReadOnlySpan<byte> d, int p) => d[p] | (uint)d[p + 1] << 8 | (uint)d[p + 2] << 16 | 0xFF000000;

    static int RunLength(ReadOnlySpan<byte> d, ref int p)
    {
        var length = 1;
        byte b;
        do length += b = d[p++];
        while (b == 255);
        return length;
    }

    /// <summary>Fills <paramref name="length"/> pixels from tile index <paramref name="i"/> on (row-wrapped), a row segment at a time.</summary>
    static void Run(Span<uint> tile, int stride, int tw, ref int i, int length, uint color)
    {
        while (length > 0)
        {
            int y = i / tw, x = i - y * tw, n = Math.Min(length, tw - x);
            tile.Slice(y * stride + x, n).Fill(color);
            i += n;
            length -= n;
        }
    }

    /// <summary>The Cursor pseudo-encoding: pixels, then a 1-bit mask (rows padded to a byte) → premultiplied BGRA, transparent where masked.</summary>
    public static uint[] Cursor(ReadOnlySpan<uint> pixels, ReadOnlySpan<byte> mask, int w, int h)
    {
        var result = new uint[w * h];
        var rowBytes = (w + 7) / 8;
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
            if ((mask[y * rowBytes + x / 8] & (0x80 >> (x % 8))) != 0)
                result[y * w + x] = pixels[y * w + x] | 0xFF000000;
        return result;
    }
}

/// <summary>
/// ZRLE's zlib stream: one per connection, fed a rectangle's compressed bytes at a time (the server flushes at the end of each),
/// inflated until it has nothing more to give.
/// </summary>
sealed class ZrleInflater : IDisposable
{
    readonly Feed _input = new();
    readonly ZLibStream _zlib;
    byte[] _output = new byte[64 * 1024];

    public ZrleInflater() => _zlib = new ZLibStream(_input, CompressionMode.Decompress);

    /// <summary>Everything <paramref name="compressed"/> inflates to (valid until the next call).</summary>
    public ReadOnlySpan<byte> Inflate(byte[] compressed, int length)
    {
        _input.Set(compressed, length);
        var total = 0;
        while (true)
        {
            if (total == _output.Length) Array.Resize(ref _output, _output.Length * 2);
            var n = _zlib.Read(_output, total, _output.Length - total);
            if (n == 0) break; // input used up (DeflateStream returns 0 and resumes when fed again)
            total += n;
        }
        return _output.AsSpan(0, total);
    }

    public void Dispose() => _zlib.Dispose();

    /// <summary>A read-only stream over the current rectangle's bytes; empty once read.</summary>
    sealed class Feed : Stream
    {
        byte[] _data = [];
        int _pos, _end;

        public void Set(byte[] data, int length) => (_data, _pos, _end) = (data, 0, length);

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = Math.Min(count, _end - _pos);
            Buffer.BlockCopy(_data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
