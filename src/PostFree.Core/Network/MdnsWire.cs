using System.Buffers.Binary;
using System.Text;

namespace PostFree.Core.Network;

/// <summary>A minimal DNS message encoder/decoder for mDNS (RFC 1035 / 6762): PTR queries out; A, PTR, SRV and TXT records in.</summary>
static class MdnsWire
{
    public const ushort A = 1, Ptr = 12, Txt = 16, Srv = 33;

    /// <summary>One resource record. <see cref="Target"/>: the PTR or SRV target name; <see cref="Port"/>: the SRV port;
    /// <see cref="Address"/>: the A record's IPv4 address; <see cref="Text"/>: the TXT strings.</summary>
    public sealed record Record(string Name, ushort Type, string? Target, ushort Port, uint Address, IReadOnlyList<string> Text);

    /// <summary>A query message (id 0, no flags) with one question of <paramref name="type"/> (class IN) per name.</summary>
    public static byte[] EncodeQuery(IReadOnlyList<string> names, ushort type = Ptr)
    {
        List<byte> b = new(12 + names.Count * 40);
        Write16(b, 0); // id
        Write16(b, 0); // flags: standard query
        Write16(b, (ushort)names.Count);
        Write16(b, 0);
        Write16(b, 0);
        Write16(b, 0);
        foreach (var name in names)
        {
            foreach (var label in name.TrimEnd('.').Split('.'))
            {
                var bytes = Encoding.UTF8.GetBytes(label);
                if (bytes.Length is 0 or > 63) throw new ArgumentException($"'{name}' is not a valid DNS name.", nameof(names));
                b.Add((byte)bytes.Length);
                b.AddRange(bytes);
            }
            b.Add(0);
            Write16(b, type);
            Write16(b, 1); // IN
        }
        return [.. b];
    }

    static void Write16(List<byte> b, ushort v)
    {
        b.Add((byte)(v >> 8));
        b.Add((byte)v);
    }

    /// <summary>The answer, authority and additional records of a message; a malformed tail ends the list quietly.</summary>
    public static List<Record> Decode(ReadOnlySpan<byte> msg)
    {
        List<Record> records = [];
        if (msg.Length < 12) return records;
        int qd = U16(msg, 4), total = U16(msg, 6) + U16(msg, 8) + U16(msg, 10);
        var pos = 12;
        try
        {
            for (var i = 0; i < qd; i++)
            {
                ReadName(msg, ref pos);
                pos += 4;
            }
            for (var i = 0; i < total; i++)
            {
                var name = ReadName(msg, ref pos);
                if (pos + 10 > msg.Length) break;
                var type = U16(msg, pos);
                var length = U16(msg, pos + 8);
                pos += 10;
                if (pos + length > msg.Length) break;
                var start = pos;
                pos += length;
                switch (type)
                {
                    case A when length == 4:
                        records.Add(new(name, A, null, 0, BinaryPrimitives.ReadUInt32BigEndian(msg.Slice(start, 4)), []));
                        break;
                    case Ptr:
                        var p = start;
                        records.Add(new(name, Ptr, ReadName(msg, ref p), 0, 0, []));
                        break;
                    case Srv when length >= 7:
                        var s = start + 6;
                        records.Add(new(name, Srv, ReadName(msg, ref s), U16(msg, start + 4), 0, []));
                        break;
                    case Txt:
                        List<string> text = [];
                        for (var t = start; t < start + length;)
                        {
                            var n = msg[t++];
                            if (t + n > start + length) break;
                            if (n > 0) text.Add(Encoding.UTF8.GetString(msg.Slice(t, n)));
                            t += n;
                        }
                        records.Add(new(name, Txt, null, 0, 0, text));
                        break;
                }
            }
        }
        catch (FormatException) { }
        return records;
    }

    static ushort U16(ReadOnlySpan<byte> msg, int at) => at + 2 <= msg.Length ? BinaryPrimitives.ReadUInt16BigEndian(msg[at..]) : throw new FormatException();

    /// <summary>A (possibly compressed) name at <paramref name="pos"/>; advances past it.</summary>
    static string ReadName(ReadOnlySpan<byte> msg, ref int pos)
    {
        var sb = new StringBuilder(32);
        var p = pos;
        var jumped = false;
        for (var hops = 0; ;)
        {
            if (p >= msg.Length) throw new FormatException();
            var len = msg[p];
            if (len == 0)
            {
                p++;
                break;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (p + 1 >= msg.Length || ++hops > 32) throw new FormatException();
                if (!jumped) pos = p + 2;
                jumped = true;
                p = ((len & 0x3F) << 8) | msg[p + 1];
                continue;
            }
            if ((len & 0xC0) != 0 || p + 1 + len > msg.Length) throw new FormatException();
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.UTF8.GetString(msg.Slice(p + 1, len)));
            p += 1 + len;
        }
        if (!jumped) pos = p;
        return sb.ToString();
    }
}
