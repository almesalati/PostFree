using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PostFree.Core.Model;

namespace PostFree.Core.Http;

public enum SocketIoPacketType { Connect, Disconnect, Event, Ack, ConnectError, BinaryEvent, BinaryAck }

/// <summary>
/// A Socket.IO packet (protocol v4/v5, and v3 for Socket.IO v2 servers): <c>&lt;type&gt;[&lt;attachments&gt;-][&lt;nsp&gt;,][&lt;ack id&gt;][&lt;JSON&gt;]</c>,
/// carried in an Engine.IO message (prefix <c>4</c>). <see cref="Data"/> is the JSON text, null when absent.
/// </summary>
public readonly record struct SocketIoPacket(SocketIoPacketType Type, string Namespace = "/", int? Id = null, string? Data = null, int Attachments = 0)
{
    /// <summary>The Engine.IO message text: <c>4</c> + the packet.</summary>
    public string Encode()
    {
        var sb = new StringBuilder("4").Append((int)Type);
        if (Type is SocketIoPacketType.BinaryEvent or SocketIoPacketType.BinaryAck) sb.Append(Attachments).Append('-');
        if (Namespace is { Length: > 0 } and not "/") sb.Append(Namespace).Append(',');
        if (Id is { } id) sb.Append(id.ToString(CultureInfo.InvariantCulture));
        return sb.Append(Data).ToString();
    }

    /// <summary>Parses a packet (the Engine.IO message text after its <c>4</c>); false when it is not one.</summary>
    public static bool TryDecode(ReadOnlySpan<char> text, out SocketIoPacket packet)
    {
        packet = default;
        if (text.Length == 0 || text[0] is < '0' or > '6') return false;
        var type = (SocketIoPacketType)(text[0] - '0');
        var i = 1;
        var attachments = 0;
        if (type is SocketIoPacketType.BinaryEvent or SocketIoPacketType.BinaryAck)
        {
            var dash = text[i..].IndexOf('-');
            if (dash <= 0 || !int.TryParse(text.Slice(i, dash), NumberStyles.None, CultureInfo.InvariantCulture, out attachments)) return false;
            i += dash + 1;
        }
        var ns = "/";
        if (i < text.Length && text[i] == '/')
        {
            var comma = text[i..].IndexOf(',');
            var end = comma < 0 ? text.Length : i + comma;
            ns = text[i..end].ToString();
            i = comma < 0 ? end : end + 1;
        }
        var digits = i;
        while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
        int? id = i > digits && int.TryParse(text[digits..i], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
        packet = new(type, ns, id, i < text.Length ? text[i..].ToString() : null, attachments);
        return true;
    }

    /// <summary>An EVENT's data: <c>["name", ...args]</c>. JSON args are written as they are (invalid JSON throws <see cref="JsonException"/>), text args as strings.</summary>
    public static string EventData(string eventName, IEnumerable<SocketIoArg> args)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartArray();
            w.WriteStringValue(eventName);
            foreach (var a in args)
            {
                if (a.Json) w.WriteRawValue(a.Value.Trim());
                else w.WriteStringValue(a.Value);
            }
            w.WriteEndArray();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Splits an EVENT's data into its name and its args (a JSON array). False when it is not an array starting with a string.</summary>
    public static bool TrySplitEvent(string data, out string name, out string args)
    {
        (name, args) = ("", "[]");
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0 || root[0].ValueKind != JsonValueKind.String) return false;
            name = root[0].GetString()!;
            if (root.GetArrayLength() == 1) return true;
            var sb = new StringBuilder("[");
            var first = true;
            foreach (var e in root.EnumerateArray().Skip(1))
            {
                if (!first) sb.Append(',');
                sb.Append(e.GetRawText());
                first = false;
            }
            args = sb.Append(']').ToString();
            return true;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Replaces each <c>{"_placeholder":true,"num":n}</c> of a binary packet's data with the attachment, as
    /// <c>"[binary N bytes] base64"</c> (how the WebSocket log shows binary).</summary>
    public static string FillAttachments(string data, IReadOnlyList<byte[]> attachments)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(data); }
        catch (JsonException) { return data; }
        return Fill(node, attachments) is { } replaced ? replaced.ToJsonString() : node?.ToJsonString() ?? data;
    }

    static JsonNode? Fill(JsonNode? node, IReadOnlyList<byte[]> attachments)
    {
        switch (node)
        {
            case JsonObject o when o["_placeholder"] is JsonValue p && p.TryGetValue<bool>(out var isPlaceholder) && isPlaceholder
                                   && o["num"] is JsonValue num && num.TryGetValue<int>(out var n) && n >= 0 && n < attachments.Count:
                return JsonValue.Create($"[binary {attachments[n].Length} bytes] {Convert.ToBase64String(attachments[n])}");
            case JsonObject o:
                foreach (var key in o.Select(p => p.Key).ToList())
                    if (Fill(o[key], attachments) is { } r) o[key] = r;
                return null;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                    if (Fill(a[i], attachments) is { } r) a[i] = r;
                return null;
            default: return null;
        }
    }

    /// <summary>A CONNECT_ERROR's reason: <c>{"message": …}</c> (v5) or a JSON string (v4 and older), else the data as is.</summary>
    public static string ErrorMessage(string? data)
    {
        if (string.IsNullOrEmpty(data)) return "Connect error";
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.String) return root.GetString()!;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                return root.TryGetProperty("data", out var d) ? $"{m.GetString()} {d.GetRawText()}" : m.GetString()!;
        }
        catch (JsonException) { }
        return data;
    }
}
