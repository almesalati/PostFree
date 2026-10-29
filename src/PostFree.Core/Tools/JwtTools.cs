using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PostFree.Core.Tools;

public enum JwtVerification { Valid, Invalid, Unsigned }

/// <param name="HeaderJson">Pretty-printed.</param>
/// <param name="PayloadJson">Pretty-printed; the payload text as is when it isn't JSON.</param>
/// <param name="Signature">Base64url, as in the token; empty for an unsigned token.</param>
public sealed record JwtInfo(string HeaderJson, string PayloadJson, string Algorithm, string Signature,
    DateTimeOffset? IssuedAt, DateTimeOffset? NotBefore, DateTimeOffset? Expires, bool IsExpired);

/// <summary>Decodes, verifies and signs JWS compact tokens: HS256/384/512 with a secret, RS*, PS* and ES* (JOSE r|s signatures) with a
/// PEM key, and <c>none</c>. HMAC secrets are UTF-8 text unless <c>secretFormat</c> says otherwise.</summary>
public static class JwtTools
{
    static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly JsonSerializerOptions Pretty = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true };

    public static JwtInfo Decode(string token, DateTimeOffset? now = null)
    {
        var (h, p, s) = Split(token);
        var header = Header(h);
        var payloadText = Encoding.UTF8.GetString(Bytes.Parse(p, ByteFormat.Base64Url));
        JsonObject? payload = null;
        try { payload = JsonNode.Parse(payloadText) as JsonObject; }
        catch (JsonException) { } // a JWS may carry any payload
        DateTimeOffset? Time(string claim) =>
            payload?[claim] is JsonValue v && v.TryGetValue(out double secs) ? DateTimeOffset.FromUnixTimeMilliseconds((long)(secs * 1000)) : null;
        var exp = Time("exp");
        return new(header.ToJsonString(Pretty), payload?.ToJsonString(Pretty) ?? payloadText, Alg(header), s,
            Time("iat"), Time("nbf"), exp, exp <= (now ?? DateTimeOffset.UtcNow));
    }

    /// <param name="key">The HMAC secret, or a PEM public key (or certificate) for RS*, PS* and ES*.</param>
    public static JwtVerification Verify(string token, string key, ByteFormat secretFormat = ByteFormat.Utf8)
    {
        var (h, p, s) = Split(token);
        var alg = Alg(Header(h));
        if (alg.Equals("none", StringComparison.OrdinalIgnoreCase)) return JwtVerification.Unsigned;
        if (s.Length == 0) return JwtVerification.Invalid;
        var input = Encoding.ASCII.GetBytes(h + "." + p);
        var sig = Bytes.Parse(s, ByteFormat.Base64Url);
        var (family, hash) = Parse(alg);
        var ok = family switch
        {
            "HS" => CryptographicOperations.FixedTimeEquals(Digests.Hmac(hash, Bytes.Parse(key, secretFormat), input), sig),
            "RS" => RsaTools.Verify(key, input, sig, hash),
            "PS" => RsaTools.Verify(key, input, sig, hash, pss: true),
            _ => RsaTools.VerifyEc(key, input, sig, hash),
        };
        return ok ? JwtVerification.Valid : JwtVerification.Invalid;
    }

    /// <param name="headerJson">Extra header fields (may be empty); <c>alg</c> is set from <paramref name="algorithm"/>, <c>typ</c> defaults to JWT.</param>
    /// <param name="key">The HMAC secret, or a PEM private key for RS*, PS* and ES*; ignored for <c>none</c>.</param>
    public static string Sign(string algorithm, string? headerJson, string payloadJson, string key, ByteFormat secretFormat = ByteFormat.Utf8)
    {
        var extra = string.IsNullOrWhiteSpace(headerJson) ? new JsonObject() : ParseObject(headerJson, "header");
        var header = new JsonObject { ["alg"] = algorithm, ["typ"] = extra["typ"]?.DeepClone() ?? "JWT" };
        foreach (var (k, v) in extra)
            if (k is not ("alg" or "typ")) header[k] = v?.DeepClone();
        JsonNode? payload;
        try { payload = JsonNode.Parse(payloadJson); }
        catch (JsonException ex) { throw new FormatException("The payload isn't valid JSON: " + ex.Message, ex); }
        var input = B64(Encoding.UTF8.GetBytes(header.ToJsonString(Compact))) + "." + B64(Encoding.UTF8.GetBytes(payload?.ToJsonString(Compact) ?? "null"));
        if (algorithm.Equals("none", StringComparison.OrdinalIgnoreCase)) return input + ".";
        var data = Encoding.ASCII.GetBytes(input);
        var (family, hash) = Parse(algorithm);
        var sig = family switch
        {
            "HS" => Digests.Hmac(hash, Bytes.Parse(key, secretFormat), data),
            "RS" => RsaTools.Sign(key, data, hash),
            "PS" => RsaTools.Sign(key, data, hash, pss: true),
            _ => RsaTools.SignEc(key, data, hash),
        };
        return input + "." + B64(sig);
    }

    static string B64(ReadOnlySpan<byte> b) => Bytes.Format(b, ByteFormat.Base64Url);

    static (string H, string P, string S) Split(string token)
    {
        var parts = token.Trim().Split('.');
        return parts.Length switch
        {
            3 => (parts[0], parts[1], parts[2]),
            5 => throw new FormatException("This is an encrypted token (JWE, five parts): it can't be read without its key."),
            _ => throw new FormatException("A JWT has three Base64url parts separated by dots: header.payload.signature."),
        };
    }

    static JsonObject Header(string part)
    {
        string text;
        try { text = Encoding.UTF8.GetString(Bytes.Parse(part, ByteFormat.Base64Url)); }
        catch (FormatException ex) { throw new FormatException("The header isn't Base64url.", ex); }
        return ParseObject(text, "header");
    }

    static JsonObject ParseObject(string json, string what)
    {
        try { return JsonNode.Parse(json) as JsonObject ?? throw new FormatException($"The {what} must be a JSON object."); }
        catch (JsonException ex) { throw new FormatException($"The {what} isn't valid JSON: " + ex.Message, ex); }
    }

    static string Alg(JsonObject header) => header["alg"] is JsonValue v && v.TryGetValue(out string? alg) ? alg : "";

    static (string Family, DigestKind Hash) Parse(string alg)
    {
        var a = alg.ToUpperInvariant();
        DigestKind? hash = a.Length == 5 ? a[2..] switch { "256" => DigestKind.Sha256, "384" => DigestKind.Sha384, "512" => DigestKind.Sha512, _ => null } : null;
        return hash is { } h && a[..2] is "HS" or "RS" or "PS" or "ES"
            ? (a[..2], h)
            : throw new ArgumentException($"Unsupported alg '{alg}'; use HS256/384/512, RS256/384/512, PS256/384/512, ES256/384/512 or none.");
    }
}
