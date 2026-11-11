using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace PostFree.Core.Vnc;

/// <summary>Buffered big-endian reads over the connection, for the session's reader thread (blocking: it has its own thread).</summary>
sealed class RfbReader(Stream stream)
{
    readonly byte[] _buffer = new byte[64 * 1024];
    int _pos, _end;

    public Stream Stream { get; set; } = stream;

    /// <summary>Nothing read ahead: the stream can be swapped (TLS starts).</summary>
    public bool IsDrained => _pos == _end;

    void Fill(int need)
    {
        if (_end - _pos >= need) return;
        if (_pos > 0)
        {
            Buffer.BlockCopy(_buffer, _pos, _buffer, 0, _end - _pos);
            _end -= _pos;
            _pos = 0;
        }
        while (_end < need)
        {
            var n = Stream.Read(_buffer, _end, _buffer.Length - _end);
            if (n <= 0) throw new EndOfStreamException("The server closed the connection.");
            _end += n;
        }
    }

    public byte U8()
    {
        Fill(1);
        return _buffer[_pos++];
    }

    public ushort U16()
    {
        Fill(2);
        var v = BinaryPrimitives.ReadUInt16BigEndian(_buffer.AsSpan(_pos));
        _pos += 2;
        return v;
    }

    public uint U32()
    {
        Fill(4);
        var v = BinaryPrimitives.ReadUInt32BigEndian(_buffer.AsSpan(_pos));
        _pos += 4;
        return v;
    }

    /// <summary>One pixel in the format the client set: 32-bit little-endian BGRX.</summary>
    public uint Pixel()
    {
        Fill(4);
        var v = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(_pos));
        _pos += 4;
        return v;
    }

    public void Read(Span<byte> destination)
    {
        var have = Math.Min(_end - _pos, destination.Length);
        _buffer.AsSpan(_pos, have).CopyTo(destination);
        _pos += have;
        if (have < destination.Length) Stream.ReadExactly(destination[have..]); // large reads skip the buffer
    }

    /// <summary>Pixels straight into place (the format is the machine's: little-endian BGRX).</summary>
    public void ReadPixels(Span<uint> destination) => Read(MemoryMarshal.AsBytes(destination));

    public void Skip(long count)
    {
        while (count > 0)
        {
            Fill(1);
            var n = (int)Math.Min(count, _end - _pos);
            _pos += n;
            count -= n;
        }
    }

    /// <summary>A Latin-1 string of <paramref name="length"/> bytes (names, reasons, cut text).</summary>
    public string Text(uint length)
    {
        if (length > 16 * 1024 * 1024) throw new InvalidDataException($"A {length}-byte text from the server is too long.");
        var bytes = new byte[length];
        Read(bytes);
        return Encoding.Latin1.GetString(bytes);
    }
}
