using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PostFree.Core.Tools;

/// <summary>
/// MessagePack to JSON and back, hand-written over the spec: every format, bin as base64, ext as <c>{"$ext": type, "data": base64}</c>
/// except the timestamp extension (-1), which becomes an ISO 8601 string. Non-string map keys become their JSON text.
/// </summary>
internal static class MessagePackCodec
{
    const int MaxDepth = 256;

    /// <summary>Each top-level value as indented JSON; several concatenated values come out one after another.</summary>
    public static string ToJson(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) throw new FormatException("No MessagePack data.");
        var sb = new StringBuilder();
        var pos = 0;
        var bytes = data.ToArray();
        while (pos < bytes.Length)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(BinaryJson.Write(w => Read(bytes, ref pos, w, 0)));
        }
        return sb.ToString();
    }

    static void Read(byte[] d, ref int pos, Utf8JsonWriter w, int depth)
    {
        if (depth > MaxDepth) throw new FormatException("MessagePack nesting is too deep.");
        var b = Take(d, ref pos, 1)[0];
        switch (b)
        {
            case <= 0x7f: w.WriteNumberValue(b); return;
            case <= 0x8f: Map(d, ref pos, w, b & 0x0f, depth); return;
            case <= 0x9f: Array(d, ref pos, w, b & 0x0f, depth); return;
            case <= 0xbf: w.WriteStringValue(Str(d, ref pos, b & 0x1f)); return;
            case >= 0xe0: w.WriteNumberValue((sbyte)b); return;
        }
        switch (b)
        {
            case 0xc0: w.WriteNullValue(); break;
            case 0xc2: w.WriteBooleanValue(false); break;
            case 0xc3: w.WriteBooleanValue(true); break;
            case 0xc4 or 0xc5 or 0xc6: w.WriteBase64StringValue(Take(d, ref pos, Length(d, ref pos, b - 0xc4))); break;
            case 0xc7 or 0xc8 or 0xc9:
                var extLength = Length(d, ref pos, b - 0xc7);
                Ext(w, (sbyte)Take(d, ref pos, 1)[0], Take(d, ref pos, extLength));
                break;
            case 0xca: Float(w, BinaryPrimitives.ReadSingleBigEndian(Take(d, ref pos, 4))); break;
            case 0xcb: Float(w, BinaryPrimitives.ReadDoubleBigEndian(Take(d, ref pos, 8))); break;
            case 0xcc: w.WriteNumberValue(Take(d, ref pos, 1)[0]); break;
            case 0xcd: w.WriteNumberValue(BinaryPrimitives.ReadUInt16BigEndian(Take(d, ref pos, 2))); break;
            case 0xce: w.WriteNumberValue(BinaryPrimitives.ReadUInt32BigEndian(Take(d, ref pos, 4))); break;
            case 0xcf: w.WriteNumberValue(BinaryPrimitives.ReadUInt64BigEndian(Take(d, ref pos, 8))); break;
            case 0xd0: w.WriteNumberValue((sbyte)Take(d, ref pos, 1)[0]); break;
            case 0xd1: w.WriteNumberValue(BinaryPrimitives.ReadInt16BigEndian(Take(d, ref pos, 2))); break;
            case 0xd2: w.WriteNumberValue(BinaryPrimitives.ReadInt32BigEndian(Take(d, ref pos, 4))); break;
            case 0xd3: w.WriteNumberValue(BinaryPrimitives.ReadInt64BigEndian(Take(d, ref pos, 8))); break;
            case >= 0xd4 and <= 0xd8:
                var type = (sbyte)Take(d, ref pos, 1)[0];
                Ext(w, type, Take(d, ref pos, 1 << (b - 0xd4)));
                break;
            case 0xd9 or 0xda or 0xdb: w.WriteStringValue(Str(d, ref pos, Length(d, ref pos, b - 0xd9))); break;
            case 0xdc or 0xdd: Array(d, ref pos, w, Length(d, ref pos, b - 0xdc + 1), depth); break;
            case 0xde or 0xdf: Map(d, ref pos, w, Length(d, ref pos, b - 0xde + 1), depth); break;
            default: throw new FormatException($"Byte 0x{b:x2} at offset {pos - 1} is not a MessagePack format (0xc1 is never used).");
        }
    }

    /// <summary>A big-endian length of 1, 2 or 4 bytes (<paramref name="size"/> 0, 1, 2).</summary>
    static int Length(byte[] d, ref int pos, int size)
    {
        var s = Take(d, ref pos, 1 << size);
        var n = size switch { 0 => s[0], 1 => BinaryPrimitives.ReadUInt16BigEndian(s), _ => BinaryPrimitives.ReadUInt32BigEndian(s) };
        if (n > (uint)(d.Length - pos)) throw new FormatException($"Length {n} at offset {pos - s.Length} runs past the end of the data.");
        return (int)n;
    }

    static ReadOnlySpan<byte> Take(byte[] d, ref int pos, int n)
    {
        if (n > d.Length - pos) throw new FormatException($"Unexpected end of MessagePack data at offset {pos}.");
        pos += n;
        return d.AsSpan(pos - n, n);
    }

    static string Str(byte[] d, ref int pos, int n) => Encoding.UTF8.GetString(Take(d, ref pos, n));

    static void Array(byte[] d, ref int pos, Utf8JsonWriter w, int count, int depth)
    {
        w.WriteStartArray();
        for (var i = 0; i < count; i++) Read(d, ref pos, w, depth + 1);
        w.WriteEndArray();
    }

    static void Map(byte[] d, ref int pos, Utf8JsonWriter w, int count, int depth)
    {
        w.WriteStartObject();
        for (var i = 0; i < count; i++)
        {
            var b = pos < d.Length ? d[pos] : (byte)0;
            if (b is >= 0xa0 and <= 0xbf or 0xd9 or 0xda or 0xdb)
            {
                pos++;
                w.WritePropertyName(Str(d, ref pos, b <= 0xbf ? b & 0x1f : Length(d, ref pos, b - 0xd9)));
            }
            else
            {
                var start = pos;
                var key = BinaryJson.Write(k => Read(d, ref start, k, depth + 1), indented: false);
                pos = start;
                w.WritePropertyName(key);
            }
            Read(d, ref pos, w, depth + 1);
        }
        w.WriteEndObject();
    }

    static void Float(Utf8JsonWriter w, double v)
    {
        if (double.IsFinite(v)) w.WriteNumberValue(v);
        else w.WriteStringValue(v.ToString(CultureInfo.InvariantCulture));
    }

    static void Ext(Utf8JsonWriter w, sbyte type, ReadOnlySpan<byte> data)
    {
        if (type == -1 && data.Length is 4 or 8 or 12)
        {
            long seconds; uint nanos;
            if (data.Length == 4) { seconds = BinaryPrimitives.ReadUInt32BigEndian(data); nanos = 0; }
            else if (data.Length == 8)
            {
                var v = BinaryPrimitives.ReadUInt64BigEndian(data);
                nanos = (uint)(v >> 34);
                seconds = (long)(v & 0x3_ffff_ffffUL);
            }
            else { nanos = BinaryPrimitives.ReadUInt32BigEndian(data); seconds = BinaryPrimitives.ReadInt64BigEndian(data[4..]); }
            w.WriteStringValue(Timestamp(seconds, nanos));
            return;
        }
        w.WriteStartObject();
        w.WriteNumber("$ext", type);
        w.WriteBase64String("data", data);
        w.WriteEndObject();
    }

    /// <summary>ISO 8601 UTC with as many fraction digits as the nanoseconds need; out of DateTime's range as raw seconds.</summary>
    static string Timestamp(long seconds, uint nanos)
    {
        if (seconds is < -62135596800 or > 253402300799 || nanos > 999_999_999) return $"timestamp({seconds}s, {nanos}ns)";
        var t = DateTime.UnixEpoch.AddSeconds(seconds).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        return nanos == 0 ? t + "Z" : $"{t}.{nanos.ToString("D9", CultureInfo.InvariantCulture).TrimEnd('0')}Z";
    }

    // NOTE: JSON to MessagePack writes JSON's types only (no bin, ext or timestamp: those decode to strings/objects); add a
    // "$ext"/"$bin" convention here if recipes need byte-exact round trips of those.
    public static byte[] FromJson(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var buffer = new ArrayBufferWriter<byte>();
        Write(buffer, doc.RootElement);
        return buffer.WrittenSpan.ToArray();
    }

    static void Write(ArrayBufferWriter<byte> o, JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Null: Byte(o, 0xc0); break;
            case JsonValueKind.False: Byte(o, 0xc2); break;
            case JsonValueKind.True: Byte(o, 0xc3); break;
            case JsonValueKind.String: WriteString(o, e.GetString()!); break;
            case JsonValueKind.Number:
                if (e.TryGetInt64(out var l)) WriteInt(o, l);
                else if (e.TryGetUInt64(out var u)) { Byte(o, 0xcf); BinaryPrimitives.WriteUInt64BigEndian(o.GetSpan(8), u); o.Advance(8); }
                else { Byte(o, 0xcb); BinaryPrimitives.WriteDoubleBigEndian(o.GetSpan(8), e.GetDouble()); o.Advance(8); }
                break;
            case JsonValueKind.Array:
                Header(o, e.GetArrayLength(), 0x90, 0xdc);
                foreach (var item in e.EnumerateArray()) Write(o, item);
                break;
            case JsonValueKind.Object:
                var count = 0;
                foreach (var _ in e.EnumerateObject()) count++;
                Header(o, count, 0x80, 0xde);
                foreach (var p in e.EnumerateObject()) { WriteString(o, p.Name); Write(o, p.Value); }
                break;
        }
    }

    static void Byte(ArrayBufferWriter<byte> o, byte b) { o.GetSpan(1)[0] = b; o.Advance(1); }

    static void Big16(ArrayBufferWriter<byte> o, int n) { BinaryPrimitives.WriteUInt16BigEndian(o.GetSpan(2), (ushort)n); o.Advance(2); }

    static void Big32(ArrayBufferWriter<byte> o, uint n) { BinaryPrimitives.WriteUInt32BigEndian(o.GetSpan(4), n); o.Advance(4); }

    /// <summary>fixarray/fixmap up to 15 entries, else the 16- or 32-bit form (<paramref name="code16"/> and the next byte).</summary>
    static void Header(ArrayBufferWriter<byte> o, int count, byte fix, byte code16)
    {
        if (count < 16) Byte(o, (byte)(fix | count));
        else if (count <= ushort.MaxValue) { Byte(o, code16); Big16(o, count); }
        else { Byte(o, (byte)(code16 + 1)); Big32(o, (uint)count); }
    }

    static void WriteString(ArrayBufferWriter<byte> o, string s)
    {
        var n = Encoding.UTF8.GetByteCount(s);
        if (n < 32) Byte(o, (byte)(0xa0 | n));
        else if (n <= byte.MaxValue) { Byte(o, 0xd9); Byte(o, (byte)n); }
        else if (n <= ushort.MaxValue) { Byte(o, 0xda); Big16(o, n); }
        else { Byte(o, 0xdb); Big32(o, (uint)n); }
        o.Advance(Encoding.UTF8.GetBytes(s, o.GetSpan(n)));
    }

    /// <summary>The smallest integer format that holds <paramref name="v"/>.</summary>
    static void WriteInt(ArrayBufferWriter<byte> o, long v)
    {
        switch (v)
        {
            case >= 0 and <= 0x7f: Byte(o, (byte)v); break;
            case >= -32 and < 0: Byte(o, (byte)(sbyte)v); break;
            case >= 0 and <= byte.MaxValue: Byte(o, 0xcc); Byte(o, (byte)v); break;
            case >= 0 and <= ushort.MaxValue: Byte(o, 0xcd); Big16(o, (int)v); break;
            case >= 0 and <= uint.MaxValue: Byte(o, 0xce); Big32(o, (uint)v); break;
            case >= 0: Byte(o, 0xcf); BinaryPrimitives.WriteUInt64BigEndian(o.GetSpan(8), (ulong)v); o.Advance(8); break;
            case >= sbyte.MinValue: Byte(o, 0xd0); Byte(o, (byte)(sbyte)v); break;
            case >= short.MinValue: Byte(o, 0xd1); Big16(o, (ushort)(short)v); break;
            case >= int.MinValue: Byte(o, 0xd2); Big32(o, (uint)(int)v); break;
            default: Byte(o, 0xd3); BinaryPrimitives.WriteInt64BigEndian(o.GetSpan(8), v); o.Advance(8); break;
        }
    }
}
