using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace PostFree.Core.Tools;

/// <summary>Text encodings. <see cref="Url"/> is form encoding (space as <c>+</c>); <see cref="UrlComponent"/> is RFC 3986 percent-encoding;
/// <see cref="JsonString"/> is a JSON string's contents without the quotes; <see cref="UnicodeEscape"/> writes non-ASCII as <c>\uXXXX</c>.</summary>
public enum TextCodec { Base64, Base64Url, Url, UrlComponent, Html, Hex, JsonString, UnicodeEscape }

/// <summary>Encodes and decodes text (as UTF-8 where bytes are involved).</summary>
public static class Codecs
{
    static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Encode(TextCodec codec, string text) => codec switch
    {
        TextCodec.Base64 => Bytes.Format(Encoding.UTF8.GetBytes(text), ByteFormat.Base64),
        TextCodec.Base64Url => Bytes.Format(Encoding.UTF8.GetBytes(text), ByteFormat.Base64Url),
        TextCodec.Hex => Bytes.Format(Encoding.UTF8.GetBytes(text), ByteFormat.Hex),
        TextCodec.Url => WebUtility.UrlEncode(text),
        TextCodec.UrlComponent => Uri.EscapeDataString(text),
        TextCodec.Html => WebUtility.HtmlEncode(text),
        TextCodec.JsonString => JsonSerializer.Serialize(text, Relaxed)[1..^1],
        _ => UnicodeEscape(text),
    };

    public static string Decode(TextCodec codec, string text) => codec switch
    {
        TextCodec.Base64 or TextCodec.Base64Url => Encoding.UTF8.GetString(Bytes.Parse(text, ByteFormat.Base64)),
        TextCodec.Hex => Encoding.UTF8.GetString(Bytes.Parse(text, ByteFormat.Hex)),
        TextCodec.Url => WebUtility.UrlDecode(text),
        TextCodec.UrlComponent => Uri.UnescapeDataString(text),
        TextCodec.Html => WebUtility.HtmlDecode(text),
        TextCodec.JsonString => JsonUnescape(text),
        _ => UnicodeUnescape(text),
    };

    static string UnicodeEscape(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
            if (c < 128) sb.Append(c);
            else sb.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
        return sb.ToString();
    }

    /// <summary>Replaces each <c>\uXXXX</c>; anything else stays as typed.</summary>
    static string UnicodeUnescape(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 5 < text.Length && text[i + 1] is 'u' or 'U'
                && ushort.TryParse(text.AsSpan(i + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
            {
                sb.Append((char)code);
                i += 5;
            }
            else sb.Append(text[i]);
        }
        return sb.ToString();
    }

    /// <summary>A JSON string's contents, with or without the surrounding quotes.</summary>
    static string JsonUnescape(string text)
    {
        var t = text.Trim();
        var quoted = t.Length >= 2 && t[0] == '"' && t[^1] == '"' ? t : "\"" + text + "\"";
        try { return JsonSerializer.Deserialize<string>(quoted)!; }
        catch (JsonException ex) { throw new FormatException("Not a valid JSON string: " + ex.Message, ex); }
    }
}
