using System.Text;

namespace PostFree.Core.Tools;

public enum ByteFormat { Utf8, Hex, Base64, Base64Url }

/// <summary>Bytes to and from text. Parsing is lenient: hex ignores whitespace, colons and a leading <c>0x</c>; Base64 ignores
/// whitespace, accepts both alphabets and missing padding.</summary>
public static class Bytes
{
    public static byte[] Parse(string text, ByteFormat format) => format switch
    {
        ByteFormat.Utf8 => Encoding.UTF8.GetBytes(text),
        ByteFormat.Hex => FromHex(text),
        _ => FromBase64(text),
    };

    public static string Format(ReadOnlySpan<byte> bytes, ByteFormat format) => format switch
    {
        ByteFormat.Utf8 => Encoding.UTF8.GetString(bytes),
        ByteFormat.Hex => Convert.ToHexStringLower(bytes),
        ByteFormat.Base64 => Convert.ToBase64String(bytes),
        _ => System.Buffers.Text.Base64Url.EncodeToString(bytes),
    };

    static byte[] FromHex(string text)
    {
        var s = text.AsSpan().Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            if (!char.IsWhiteSpace(c) && c != ':') sb.Append(c);
        if (sb.Length % 2 != 0) throw new FormatException("Hex text needs an even number of digits.");
        try { return Convert.FromHexString(sb.ToString()); }
        catch (FormatException) { throw new FormatException("Not valid hex: use the digits 0-9 and a-f."); }
    }

    static byte[] FromBase64(string text)
    {
        var sb = new StringBuilder(text.Length + 3);
        foreach (var c in text)
            if (!char.IsWhiteSpace(c)) sb.Append(c switch { '-' => '+', '_' => '/', _ => c });
        while (sb.Length > 0 && sb[^1] == '=') sb.Length--;
        if (sb.Length % 4 == 1) throw new FormatException("Not valid Base64: the length is wrong.");
        sb.Append('=', (4 - sb.Length % 4) % 4);
        try { return Convert.FromBase64String(sb.ToString()); }
        catch (FormatException) { throw new FormatException("Not valid Base64: use A-Z, a-z, 0-9, +, / (or -, _) and =."); }
    }
}
