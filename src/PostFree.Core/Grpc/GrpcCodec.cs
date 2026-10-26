using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Google.Protobuf.WellKnownTypes;

namespace PostFree.Core.Grpc;

/// <summary>JSON ↔ protobuf wire format driven by a <see cref="MessageDescriptor"/>, following the proto3 JSON mapping.</summary>
internal static class GrpcCodec
{
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // Well-known types delegate to Google.Protobuf's generated classes and its JsonParser/JsonFormatter.
    // NOTE: Any is not special-cased; it maps as a plain message {"typeUrl", "value" (base64)}. Add a type-registry lookup if Any payloads matter.
    static readonly Dictionary<string, MessageDescriptor> WellKnown = new[]
    {
        Timestamp.Descriptor, Duration.Descriptor, Struct.Descriptor, Value.Descriptor, ListValue.Descriptor,
        Empty.Descriptor, FieldMask.Descriptor, DoubleValue.Descriptor, FloatValue.Descriptor, Int64Value.Descriptor,
        UInt64Value.Descriptor, Int32Value.Descriptor, UInt32Value.Descriptor, BoolValue.Descriptor,
        StringValue.Descriptor, BytesValue.Descriptor,
    }.ToDictionary(d => d.FullName);

    // ---------- JSON → bytes ----------

    public static byte[] Encode(MessageDescriptor md, string json)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json,
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return Encode(md, doc.RootElement);
    }

    static byte[] Encode(MessageDescriptor md, JsonElement json)
    {
        if (WellKnown.TryGetValue(md.FullName, out var wk))
            return JsonParser.Default.Parse(json.GetRawText(), wk).ToByteArray();
        if (json.ValueKind != JsonValueKind.Object)
            throw new FormatException($"Expected a JSON object for {md.FullName}, got {json.ValueKind}.");

        return Write(o =>
        {
            foreach (var prop in json.EnumerateObject())
            {
                var f = md.FindFieldByName(prop.Name)
                    ?? md.Fields.InDeclarationOrder().FirstOrDefault(x => x.JsonName == prop.Name)
                    ?? throw new FormatException($"Unknown field '{prop.Name}' in {md.FullName}.");
                var v = prop.Value;
                if (v.ValueKind == JsonValueKind.Null && f.MessageType?.FullName != Value.Descriptor.FullName) continue;

                if (f.IsMap)
                {
                    var (key, val) = (f.MessageType.FindFieldByNumber(1), f.MessageType.FindFieldByNumber(2));
                    foreach (var e in v.EnumerateObject())
                    {
                        o.WriteTag(f.FieldNumber, WireFormat.WireType.LengthDelimited);
                        o.WriteBytes(ByteString.CopyFrom(Write(eo =>
                        {
                            WriteField(eo, key, JsonSerializer.SerializeToElement(e.Name));
                            WriteField(eo, val, e.Value);
                        })));
                    }
                }
                else if (f.IsRepeated)
                {
                    if (v.ValueKind != JsonValueKind.Array) throw new FormatException($"Field '{f.Name}' expects an array.");
                    if (f.IsPacked && IsPackable(f.FieldType))
                    {
                        o.WriteTag(f.FieldNumber, WireFormat.WireType.LengthDelimited);
                        o.WriteBytes(ByteString.CopyFrom(Write(po => { foreach (var item in v.EnumerateArray()) WriteValue(po, f, item); })));
                    }
                    else foreach (var item in v.EnumerateArray()) WriteField(o, f, item);
                }
                else WriteField(o, f, v);
            }
        });
    }

    static byte[] Write(Action<CodedOutputStream> body)
    {
        using var ms = new MemoryStream();
        using (var o = new CodedOutputStream(ms, leaveOpen: true)) body(o);
        return ms.ToArray();
    }

    static void WriteField(CodedOutputStream o, FieldDescriptor f, JsonElement v)
    {
        o.WriteTag(f.FieldNumber, WireTypeOf(f.FieldType));
        WriteValue(o, f, v);
    }

    static void WriteValue(CodedOutputStream o, FieldDescriptor f, JsonElement v)
    {
        try
        {
            switch (f.FieldType)
            {
                case FieldType.Double: o.WriteDouble(Dbl(v)); break;
                case FieldType.Float: o.WriteFloat((float)Dbl(v)); break;
                case FieldType.Int64: o.WriteInt64(Long(v)); break;
                case FieldType.SInt64: o.WriteSInt64(Long(v)); break;
                case FieldType.SFixed64: o.WriteSFixed64(Long(v)); break;
                case FieldType.UInt64: o.WriteUInt64(ULong(v)); break;
                case FieldType.Fixed64: o.WriteFixed64(ULong(v)); break;
                case FieldType.Int32: o.WriteInt32(checked((int)Long(v))); break;
                case FieldType.SInt32: o.WriteSInt32(checked((int)Long(v))); break;
                case FieldType.SFixed32: o.WriteSFixed32(checked((int)Long(v))); break;
                case FieldType.UInt32: o.WriteUInt32(checked((uint)ULong(v))); break;
                case FieldType.Fixed32: o.WriteFixed32(checked((uint)ULong(v))); break;
                case FieldType.Bool: o.WriteBool(v.ValueKind == JsonValueKind.String ? bool.Parse(v.GetString()!) : v.GetBoolean()); break;
                case FieldType.String: o.WriteString(v.GetString()!); break;
                case FieldType.Bytes: o.WriteBytes(ByteString.FromBase64(Base64(v.GetString()!))); break;
                case FieldType.Enum: o.WriteEnum(EnumNumber(f.EnumType, v)); break;
                case FieldType.Message: o.WriteBytes(ByteString.CopyFrom(Encode(f.MessageType, v))); break;
                default: throw new NotSupportedException($"Field type {f.FieldType} is not supported.");
            }
        }
        catch (Exception e) when (f.FieldType != FieldType.Message && e is InvalidOperationException or OverflowException or FormatException)
        {
            throw new FormatException($"Invalid value for field '{f.Name}': {v.GetRawText()} ({e.Message})");
        }
    }

    static double Dbl(JsonElement v) => v.ValueKind == JsonValueKind.String ? double.Parse(v.GetString()!, Inv) : v.GetDouble();
    static long Long(JsonElement v) => v.ValueKind == JsonValueKind.String ? long.Parse(v.GetString()!, Inv) : v.GetInt64();
    static ulong ULong(JsonElement v) => v.ValueKind == JsonValueKind.String ? ulong.Parse(v.GetString()!, Inv) : v.GetUInt64();

    static string Base64(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
    }

    static int EnumNumber(EnumDescriptor e, JsonElement v) => v.ValueKind == JsonValueKind.Number
        ? v.GetInt32()
        : e.FindValueByName(v.GetString()!)?.Number ?? throw new FormatException($"Unknown {e.FullName} value '{v.GetString()}'.");

    static bool IsPackable(FieldType t) => t is not (FieldType.String or FieldType.Bytes or FieldType.Message or FieldType.Group);

    static WireFormat.WireType WireTypeOf(FieldType t) => t switch
    {
        FieldType.Double or FieldType.Fixed64 or FieldType.SFixed64 => WireFormat.WireType.Fixed64,
        FieldType.Float or FieldType.Fixed32 or FieldType.SFixed32 => WireFormat.WireType.Fixed32,
        FieldType.String or FieldType.Bytes or FieldType.Message => WireFormat.WireType.LengthDelimited,
        FieldType.Group => throw new NotSupportedException("Groups are not supported."),
        _ => WireFormat.WireType.Varint,
    };

    // ---------- bytes → JSON ----------

    public static string Decode(MessageDescriptor md, byte[] data) => Read(md, data)?.ToJsonString(Indented) ?? "null";

    static JsonNode? Read(MessageDescriptor md, byte[] data)
    {
        if (WellKnown.TryGetValue(md.FullName, out var wk))
            return JsonNode.Parse(JsonFormatter.Default.Format(wk.Parser.ParseFrom(data)));

        var obj = new JsonObject();
        var input = new CodedInputStream(data);
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            var f = md.FindFieldByNumber(WireFormat.GetTagFieldNumber(tag));
            if (f is null) { input.SkipLastField(); continue; }

            if (f.IsMap)
            {
                var entry = (JsonObject)Read(f.MessageType, input.ReadBytes().ToByteArray())!;
                var (key, val) = (f.MessageType.FindFieldByNumber(1), f.MessageType.FindFieldByNumber(2));
                var map = obj[f.JsonName] as JsonObject ?? (JsonObject)(obj[f.JsonName] = new JsonObject());
                map[(entry["key"] ?? Default(key))!.ToString()] = entry["value"]?.DeepClone()
                    ?? (val.FieldType == FieldType.Message ? new JsonObject() : Default(val));
            }
            else if (f.IsRepeated)
            {
                var arr = obj[f.JsonName] as JsonArray ?? (JsonArray)(obj[f.JsonName] = new JsonArray());
                if (WireFormat.GetTagWireType(tag) == WireFormat.WireType.LengthDelimited && IsPackable(f.FieldType))
                {
                    var packed = new CodedInputStream(input.ReadBytes().ToByteArray());
                    while (!packed.IsAtEnd) arr.Add(ReadValue(packed, f));
                }
                else arr.Add(ReadValue(input, f));
            }
            // NOTE: a repeated occurrence of a singular message replaces rather than merges (protobuf merge semantics); servers don't emit that in practice.
            else obj[f.JsonName] = ReadValue(input, f);
        }
        return obj;
    }

    static JsonNode? ReadValue(CodedInputStream i, FieldDescriptor f) => f.FieldType switch
    {
        FieldType.Double => Num(i.ReadDouble()),
        FieldType.Float => i.ReadFloat() is var x && float.IsFinite(x) ? JsonValue.Create(x) : Num(x),
        FieldType.Int64 => i.ReadInt64().ToString(Inv),
        FieldType.SInt64 => i.ReadSInt64().ToString(Inv),
        FieldType.SFixed64 => i.ReadSFixed64().ToString(Inv),
        FieldType.UInt64 => i.ReadUInt64().ToString(Inv),
        FieldType.Fixed64 => i.ReadFixed64().ToString(Inv),
        FieldType.Int32 => i.ReadInt32(),
        FieldType.SInt32 => i.ReadSInt32(),
        FieldType.SFixed32 => i.ReadSFixed32(),
        FieldType.UInt32 => i.ReadUInt32(),
        FieldType.Fixed32 => i.ReadFixed32(),
        FieldType.Bool => i.ReadBool(),
        FieldType.String => i.ReadString(),
        FieldType.Bytes => i.ReadBytes().ToBase64(),
        FieldType.Enum => i.ReadEnum() is var n && f.EnumType.FindValueByNumber(n) is { } ev ? ev.Name : n,
        FieldType.Message => Read(f.MessageType, i.ReadBytes().ToByteArray()),
        _ => throw new NotSupportedException($"Field type {f.FieldType} is not supported."),
    };

    static JsonNode Num(double d) => double.IsFinite(d) ? JsonValue.Create(d) : d.ToString(Inv);

    // ---------- templates ----------

    /// <summary>JSON skeleton with every field at its default (first member of each oneof only).</summary>
    public static string Template(MessageDescriptor md) => TemplateNode(md, 0)?.ToJsonString(Indented) ?? "null";

    static JsonNode? TemplateNode(MessageDescriptor md, int depth)
    {
        if (WellKnown.ContainsKey(md.FullName))
            return md.FullName switch
            {
                "google.protobuf.Timestamp" => "1970-01-01T00:00:00Z",
                "google.protobuf.Duration" => "0s",
                "google.protobuf.FieldMask" => "",
                "google.protobuf.Struct" or "google.protobuf.Empty" => new JsonObject(),
                "google.protobuf.ListValue" => new JsonArray(),
                _ => null, // Value and wrappers
            };
        var obj = new JsonObject();
        if (depth > 8) return obj; // recursive message types
        foreach (var f in md.Fields.InDeclarationOrder())
        {
            if (f.RealContainingOneof is { } oneof && oneof.Fields[0] != f) continue;
            obj[f.JsonName] = f.IsMap ? new JsonObject() : f.IsRepeated ? new JsonArray(Default(f, depth)) : Default(f, depth);
        }
        return obj;
    }

    static JsonNode? Default(FieldDescriptor f, int depth = 0) => f.FieldType switch
    {
        FieldType.Message => TemplateNode(f.MessageType, depth + 1),
        FieldType.Enum => f.EnumType.Values[0].Name,
        FieldType.String or FieldType.Bytes => "",
        FieldType.Bool => false,
        FieldType.Int64 or FieldType.SInt64 or FieldType.SFixed64 or FieldType.UInt64 or FieldType.Fixed64 => "0",
        _ => 0,
    };
}
