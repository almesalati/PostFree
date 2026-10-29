using System.Formats.Cbor;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace PostFree.Core.Tools;

/// <summary>
/// CBOR (RFC 8949) to JSON, to diagnostic notation (§8), and JSON to CBOR (preferred serialization: shortest ints and floats,
/// bignums for integers past 64 bits). In JSON, byte strings are base64, bignums decimal strings, other tags
/// <c>{"tag": n, "value": …}</c>.
/// </summary>
internal static class CborText
{
    const int MaxDepth = 256;

    public static string ToJson(byte[] data) => Each(data, r => BinaryJson.Write(w => Json(r, w, 0)));

    public static string ToDiagnostic(byte[] data) => Each(data, r =>
    {
        var sb = new StringBuilder();
        Diag(r, sb, 0);
        return sb.ToString();
    });

    static string Each(byte[] data, Func<CborReader, string> item)
    {
        if (data.Length == 0) throw new FormatException("No CBOR data.");
        var reader = new CborReader(data, CborConformanceMode.Lax, allowMultipleRootLevelValues: true);
        var sb = new StringBuilder();
        try
        {
            while (reader.PeekState() != CborReaderState.Finished)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(item(reader));
            }
        }
        catch (CborContentException ex) { throw new FormatException($"Invalid CBOR at byte {data.Length - reader.BytesRemaining}: {ex.Message}", ex); }
        return sb.ToString();
    }

    static void Json(CborReader r, Utf8JsonWriter w, int depth)
    {
        if (depth > MaxDepth) throw new FormatException("CBOR nesting is too deep.");
        switch (r.PeekState())
        {
            case CborReaderState.UnsignedInteger: w.WriteNumberValue(r.ReadUInt64()); break;
            case CborReaderState.NegativeInteger:
                var n = r.ReadCborNegativeIntegerRepresentation(); // the value is -1 - n
                if (n <= long.MaxValue) w.WriteNumberValue(-1 - (long)n);
                else w.WriteRawValue((-1 - (BigInteger)n).ToString(CultureInfo.InvariantCulture));
                break;
            case CborReaderState.ByteString or CborReaderState.StartIndefiniteLengthByteString: w.WriteBase64StringValue(Bytes(r)); break;
            case CborReaderState.TextString or CborReaderState.StartIndefiniteLengthTextString: w.WriteStringValue(r.ReadTextString()); break;
            case CborReaderState.StartArray:
                r.ReadStartArray();
                w.WriteStartArray();
                while (r.PeekState() != CborReaderState.EndArray) Json(r, w, depth + 1);
                r.ReadEndArray();
                w.WriteEndArray();
                break;
            case CborReaderState.StartMap:
                r.ReadStartMap();
                w.WriteStartObject();
                while (r.PeekState() != CborReaderState.EndMap)
                {
                    if (r.PeekState() is CborReaderState.TextString) w.WritePropertyName(r.ReadTextString());
                    else
                    {
                        var key = new StringBuilder();
                        Diag(r, key, depth + 1);
                        w.WritePropertyName(key.ToString());
                    }
                    Json(r, w, depth + 1);
                }
                r.ReadEndMap();
                w.WriteEndObject();
                break;
            case CborReaderState.Tag:
                var tag = r.PeekTag();
                if (tag is CborTag.UnsignedBigNum or CborTag.NegativeBigNum) { w.WriteStringValue(r.ReadBigInteger().ToString(CultureInfo.InvariantCulture)); break; }
                r.ReadTag();
                w.WriteStartObject();
                w.WriteNumber("tag", (ulong)tag);
                w.WritePropertyName("value");
                Json(r, w, depth + 1);
                w.WriteEndObject();
                break;
            case CborReaderState.Null: r.ReadNull(); w.WriteNullValue(); break;
            case CborReaderState.Boolean: w.WriteBooleanValue(r.ReadBoolean()); break;
            case CborReaderState.SimpleValue: w.WriteStringValue(Simple(r.ReadSimpleValue())); break;
            case CborReaderState.HalfPrecisionFloat: Float(w, (double)r.ReadHalf()); break;
            case CborReaderState.SinglePrecisionFloat: Float(w, r.ReadSingle()); break;
            case CborReaderState.DoublePrecisionFloat: Float(w, r.ReadDouble()); break;
            case var state: throw new FormatException($"Unexpected CBOR item ({state}).");
        }
    }

    static string Simple(CborSimpleValue v) => v == CborSimpleValue.Undefined ? "undefined" : $"simple({(int)v})";

    static void Float(Utf8JsonWriter w, double v)
    {
        if (double.IsFinite(v)) w.WriteNumberValue(v);
        else w.WriteStringValue(v.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>A byte string, the chunks of an indefinite-length one concatenated.</summary>
    static byte[] Bytes(CborReader r)
    {
        if (r.PeekState() != CborReaderState.StartIndefiniteLengthByteString) return r.ReadByteString();
        r.ReadStartIndefiniteLengthByteString();
        using var ms = new MemoryStream();
        while (r.PeekState() != CborReaderState.EndIndefiniteLengthByteString) ms.Write(r.ReadByteString());
        r.ReadEndIndefiniteLengthByteString();
        return ms.ToArray();
    }

    static void Diag(CborReader r, StringBuilder sb, int depth)
    {
        if (depth > MaxDepth) throw new FormatException("CBOR nesting is too deep.");
        var inv = CultureInfo.InvariantCulture;
        switch (r.PeekState())
        {
            case CborReaderState.UnsignedInteger: sb.Append(r.ReadUInt64().ToString(inv)); break;
            case CborReaderState.NegativeInteger: sb.Append((-1 - (BigInteger)r.ReadCborNegativeIntegerRepresentation()).ToString(inv)); break;
            case CborReaderState.ByteString: sb.Append("h'").Append(Convert.ToHexStringLower(r.ReadByteString())).Append('\''); break;
            case CborReaderState.TextString: sb.Append(BinaryJson.Quote(r.ReadTextString())); break;
            case CborReaderState.StartIndefiniteLengthByteString:
                r.ReadStartIndefiniteLengthByteString();
                Chunks(r, sb, CborReaderState.EndIndefiniteLengthByteString, depth);
                r.ReadEndIndefiniteLengthByteString();
                break;
            case CborReaderState.StartIndefiniteLengthTextString:
                r.ReadStartIndefiniteLengthTextString();
                Chunks(r, sb, CborReaderState.EndIndefiniteLengthTextString, depth);
                r.ReadEndIndefiniteLengthTextString();
                break;
            case CborReaderState.StartArray:
                sb.Append(r.ReadStartArray() is null ? "[_ " : "[");
                for (var first = true; r.PeekState() != CborReaderState.EndArray; first = false)
                {
                    if (!first) sb.Append(", ");
                    Diag(r, sb, depth + 1);
                }
                r.ReadEndArray();
                sb.Append(']');
                break;
            case CborReaderState.StartMap:
                sb.Append(r.ReadStartMap() is null ? "{_ " : "{");
                for (var first = true; r.PeekState() != CborReaderState.EndMap; first = false)
                {
                    if (!first) sb.Append(", ");
                    Diag(r, sb, depth + 1);
                    sb.Append(": ");
                    Diag(r, sb, depth + 1);
                }
                r.ReadEndMap();
                sb.Append('}');
                break;
            case CborReaderState.Tag:
                sb.Append(((ulong)r.ReadTag()).ToString(inv)).Append('(');
                Diag(r, sb, depth + 1);
                sb.Append(')');
                break;
            case CborReaderState.Null: r.ReadNull(); sb.Append("null"); break;
            case CborReaderState.Boolean: sb.Append(r.ReadBoolean() ? "true" : "false"); break;
            case CborReaderState.SimpleValue: sb.Append(Simple(r.ReadSimpleValue())); break;
            case CborReaderState.HalfPrecisionFloat: sb.Append(DiagFloat((double)r.ReadHalf())); break;
            case CborReaderState.SinglePrecisionFloat: sb.Append(DiagFloat(r.ReadSingle())); break;
            case CborReaderState.DoublePrecisionFloat: sb.Append(DiagFloat(r.ReadDouble())); break;
            case var state: throw new FormatException($"Unexpected CBOR item ({state}).");
        }
    }

    /// <summary>Indefinite-length string chunks: <c>(_ h'01', h'02')</c>.</summary>
    static void Chunks(CborReader r, StringBuilder sb, CborReaderState end, int depth)
    {
        sb.Append("(_ ");
        for (var first = true; r.PeekState() != end; first = false)
        {
            if (!first) sb.Append(", ");
            Diag(r, sb, depth + 1);
        }
        sb.Append(')');
    }

    /// <summary>Diagnostic floats always show a fraction or exponent ("1.0", "1.0e+300"), and Infinity/NaN by name.</summary>
    static string DiagFloat(double v)
    {
        if (double.IsNaN(v)) return "NaN";
        if (double.IsInfinity(v)) return v > 0 ? "Infinity" : "-Infinity";
        var s = v.ToString("R", CultureInfo.InvariantCulture);
        if (s.Contains('E', StringComparison.Ordinal))
        {
            var e = s.IndexOf('E', StringComparison.Ordinal);
            return (s[..e].Contains('.', StringComparison.Ordinal) ? s[..e] : s[..e] + ".0") + "e" + s[(e + 1)..];
        }
        return s.Contains('.', StringComparison.Ordinal) ? s : s + ".0";
    }

    public static byte[] FromJson(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var w = new CborWriter(CborConformanceMode.Lax);
        Write(w, doc.RootElement);
        return w.Encode();
    }

    static void Write(CborWriter w, JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Null: w.WriteNull(); break;
            case JsonValueKind.True: w.WriteBoolean(true); break;
            case JsonValueKind.False: w.WriteBoolean(false); break;
            case JsonValueKind.String: w.WriteTextString(e.GetString()!); break;
            case JsonValueKind.Number:
                if (e.TryGetInt64(out var l)) w.WriteInt64(l);
                else if (e.TryGetUInt64(out var u)) w.WriteUInt64(u);
                else if (BigInteger.TryParse(e.GetRawText(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var big)) w.WriteBigInteger(big);
                else
                {
                    var d = e.GetDouble();
                    if ((double)(Half)d == d || double.IsNaN(d)) w.WriteHalf((Half)d);
                    else if ((double)(float)d == d) w.WriteSingle((float)d);
                    else w.WriteDouble(d);
                }
                break;
            case JsonValueKind.Array:
                w.WriteStartArray(e.GetArrayLength());
                foreach (var item in e.EnumerateArray()) Write(w, item);
                w.WriteEndArray();
                break;
            case JsonValueKind.Object:
                var count = 0;
                foreach (var _ in e.EnumerateObject()) count++;
                w.WriteStartMap(count);
                foreach (var p in e.EnumerateObject()) { w.WriteTextString(p.Name); Write(w, p.Value); }
                w.WriteEndMap();
                break;
        }
    }
}
