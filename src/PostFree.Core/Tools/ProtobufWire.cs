using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PostFree.Core.Tools;

/// <summary>
/// Protobuf wire format without a schema, like <c>protoc --decode_raw</c>: field numbers and wire types, every reading of a
/// scalar (varint as unsigned, int64 and zigzag; fixed32/64 as unsigned, signed and float/double), and length-delimited
/// fields as a nested message when they parse as one, else a string when printable UTF-8, else bytes.
/// </summary>
internal static class ProtobufWire
{
    const int MaxDepth = 64;

    /// <summary>One decoded field. <see cref="Raw"/> holds a length-delimited payload; <see cref="Message"/> its parse, if any.</summary>
    internal sealed record Field(int Number, int WireType, ulong Value, byte[]? Raw, List<Field>? Message);

    /// <summary>Parses a whole message; throws <see cref="FormatException"/> when the bytes aren't one.</summary>
    public static List<Field> Decode(ReadOnlySpan<byte> data) =>
        TryParse(data, 0) ?? throw new FormatException("Not a valid protobuf message (bad tag, wire type or length).");

    static List<Field>? TryParse(ReadOnlySpan<byte> data, int depth)
    {
        if (depth > MaxDepth) return null;
        var fields = new List<Field>();
        var pos = 0;
        return Parse(data, ref pos, depth, endGroup: 0, fields) ? fields : null;
    }

    static bool Parse(ReadOnlySpan<byte> data, ref int pos, int depth, int endGroup, List<Field> fields)
    {
        while (pos < data.Length)
        {
            if (!ReadVarint(data, ref pos, out var tag)) return false;
            var number = tag >> 3;
            var wire = (int)(tag & 7);
            if (number is 0 or > 0x1fffffff) return false;
            switch (wire)
            {
                case 0:
                    if (!ReadVarint(data, ref pos, out var v)) return false;
                    fields.Add(new((int)number, 0, v, null, null));
                    break;
                case 1:
                    if (data.Length - pos < 8) return false;
                    fields.Add(new((int)number, 1, BinaryPrimitives.ReadUInt64LittleEndian(data[pos..]), null, null));
                    pos += 8;
                    break;
                case 5:
                    if (data.Length - pos < 4) return false;
                    fields.Add(new((int)number, 5, BinaryPrimitives.ReadUInt32LittleEndian(data[pos..]), null, null));
                    pos += 4;
                    break;
                case 2:
                    if (!ReadVarint(data, ref pos, out var len) || len > (ulong)(data.Length - pos)) return false;
                    var payload = data.Slice(pos, (int)len);
                    pos += (int)len;
                    var nested = payload.IsEmpty || IsPrintable(payload) ? null : TryParse(payload, depth + 1);
                    fields.Add(new((int)number, 2, len, payload.ToArray(), nested));
                    break;
                case 3:
                    if (depth >= MaxDepth) return false;
                    var group = new List<Field>();
                    if (!Parse(data, ref pos, depth + 1, (int)number, group)) return false;
                    fields.Add(new((int)number, 3, 0, null, group));
                    break;
                case 4:
                    return (int)number == endGroup;
                default:
                    return false;
            }
        }
        return endGroup == 0;
    }

    static bool ReadVarint(ReadOnlySpan<byte> data, ref int pos, out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 70 && pos < data.Length; shift += 7)
        {
            var b = data[pos++];
            value |= (ulong)(b & 0x7f) << shift;
            if (b < 0x80) return true;
        }
        return false;
    }

    // NOTE: printable UTF-8 is shown as a string even if it would also parse as a message (protoc prefers the message);
    // nested messages nearly always hold control-range tag or length bytes, so the guess is right for real payloads.
    static bool IsPrintable(ReadOnlySpan<byte> b)
    {
        foreach (var c in b)
            if (c < 0x20 && c is not (byte)'\n' and not (byte)'\r' and not (byte)'\t' || c == 0x7f) return false;
        return System.Text.Unicode.Utf8.IsValid(b);
    }

    static long ZigZag(ulong v) => (long)(v >> 1) ^ -(long)(v & 1);

    static List<ulong>? PackedVarints(byte[] raw)
    {
        var list = new List<ulong>();
        var pos = 0;
        while (pos < raw.Length)
            if (ReadVarint(raw, ref pos, out var v)) list.Add(v);
            else return null;
        return list;
    }

    /// <summary>The indented text tree, with the alternative readings of each scalar as a trailing comment.</summary>
    public static string ToTree(List<Field> fields)
    {
        var sb = new StringBuilder();
        WriteTree(sb, fields, 0);
        return sb.ToString();
    }

    static void WriteTree(StringBuilder sb, List<Field> fields, int depth)
    {
        var inv = CultureInfo.InvariantCulture;
        foreach (var f in fields)
        {
            sb.Append(' ', depth * 2).Append(f.Number);
            if (f.Message is { } m)
            {
                sb.Append(" {\n");
                WriteTree(sb, m, depth + 1);
                sb.Append(' ', depth * 2).Append("}\n");
                continue;
            }
            sb.Append(": ");
            switch (f.WireType)
            {
                case 0:
                    sb.Append(f.Value.ToString(inv)).Append("  // varint");
                    if (ZigZag(f.Value) != (long)f.Value) sb.Append(", sint ").Append(ZigZag(f.Value).ToString(inv));
                    if ((long)f.Value < 0) sb.Append(", int64 ").Append(((long)f.Value).ToString(inv));
                    if (f.Value is 0 or 1) sb.Append(", bool ").Append(f.Value == 1 ? "true" : "false");
                    break;
                case 5:
                    var u32 = (uint)f.Value;
                    sb.Append(inv, $"0x{u32:x8}  // fixed32 {u32}, sfixed32 {(int)u32}, float {Num(BitConverter.UInt32BitsToSingle(u32))}");
                    break;
                case 1:
                    sb.Append(inv, $"0x{f.Value:x16}  // fixed64 {f.Value}, sfixed64 {(long)f.Value}, double {Num(BitConverter.UInt64BitsToDouble(f.Value))}");
                    break;
                default:
                    var raw = f.Raw!;
                    if (raw.Length > 0 && IsPrintable(raw)) sb.Append(BinaryJson.Quote(Encoding.UTF8.GetString(raw)));
                    else
                    {
                        sb.Append('<').Append(Convert.ToHexStringLower(raw)).Append('>');
                        sb.Append(inv, $"  // {raw.Length} bytes");
                        if (raw.Length > 0 && PackedVarints(raw) is { } packed) sb.Append(", packed varint [").AppendJoin(", ", packed).Append(']');
                    }
                    break;
            }
            sb.Append('\n');
        }
    }

    static string Num(double d) => d.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>JSON: an object per message keyed by field number, repeated fields as arrays, bytes as hex strings.</summary>
    public static string ToJson(List<Field> fields)
    {
        return BinaryJson.Write(w => WriteJson(w, fields));
    }

    static void WriteJson(Utf8JsonWriter w, List<Field> fields)
    {
        w.WriteStartObject();
        foreach (var group in fields.GroupBy(f => f.Number))
        {
            w.WritePropertyName(group.Key.ToString(CultureInfo.InvariantCulture));
            var many = group.Count() > 1;
            if (many) w.WriteStartArray();
            foreach (var f in group) WriteJsonValue(w, f);
            if (many) w.WriteEndArray();
        }
        w.WriteEndObject();
    }

    static void WriteJsonValue(Utf8JsonWriter w, Field f)
    {
        if (f.Message is { } m) { WriteJson(w, m); return; }
        switch (f.WireType)
        {
            case 0 or 1: w.WriteNumberValue(f.Value); break;
            case 5: w.WriteNumberValue((uint)f.Value); break;
            default:
                var raw = f.Raw!;
                if (raw.Length > 0 && IsPrintable(raw)) w.WriteStringValue(Encoding.UTF8.GetString(raw));
                else w.WriteStringValue(Convert.ToHexStringLower(raw));
                break;
        }
    }

    /// <summary>
    /// Splits gRPC length-prefixed messages (1 byte compressed flag, 4 bytes big-endian length, payload); a compressed payload
    /// is gunzipped (the default grpc-encoding).
    /// </summary>
    public static List<byte[]> GrpcFrames(byte[] data)
    {
        var frames = new List<byte[]>();
        var pos = 0;
        while (pos < data.Length)
        {
            if (data.Length - pos < 5) throw new FormatException($"Truncated gRPC frame header at byte {pos}.");
            var compressed = data[pos] != 0;
            var length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + 1));
            if (length > (uint)(data.Length - pos - 5)) throw new FormatException($"gRPC frame at byte {pos} says {length} bytes; only {data.Length - pos - 5} follow.");
            var payload = data.AsSpan(pos + 5, (int)length).ToArray();
            frames.Add(compressed ? Compression.Decompress(payload, "Auto").Data : payload);
            pos += 5 + (int)length;
        }
        return frames;
    }
}

/// <summary>JSON writer options shared by the binary tools.</summary>
internal static class BinaryJson
{
    public static readonly JsonWriterOptions Indented = new() { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A JSON string literal (quoted, escaped; non-ASCII kept).</summary>
    public static string Quote(string s) => $"\"{JsonEncodedText.Encode(s, Indented.Encoder)}\"";

    public static readonly JsonWriterOptions Compact = Indented with { Indented = false };

    public static string Write(Action<Utf8JsonWriter> write, bool indented = true)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer, indented ? Indented : Compact)) write(w);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
