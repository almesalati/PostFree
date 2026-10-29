using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PostFree.Core.Tools;

/// <summary>An OTP account: a base32 secret or an <c>otpauth://</c> URI's parameters.</summary>
public sealed record OtpAccount(byte[] Key, bool Hotp, string Algorithm, int Digits, int Period, long Counter, string Issuer, string Account);

/// <summary>HOTP (RFC 4226) and TOTP (RFC 6238) codes, base32 secrets (RFC 4648) and <c>otpauth://</c> URIs (Key URI Format).</summary>
public static class Otp
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>The current code for a base32 secret or an <c>otpauth://</c> URI (the <c>{{$totp}}</c> variable).</summary>
    public static string Current(string secretOrUri)
    {
        var a = Parse(secretOrUri);
        return a.Hotp ? Hotp(a.Key, a.Counter, a.Digits, a.Algorithm)
            : Totp(a.Key, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), a.Period, a.Digits, a.Algorithm);
    }

    /// <summary>Reads an <c>otpauth://totp|hotp/Issuer:account?secret=…</c> URI or a bare base32 secret (defaults: TOTP, SHA1, 6 digits, 30 s).</summary>
    public static OtpAccount Parse(string text)
    {
        text = text.Trim();
        if (!text.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase))
            return new(Base32(text), false, "SHA1", 6, 30, 0, "", "");
        var uri = new Uri(text);
        var hotp = uri.Host.Equals("hotp", StringComparison.OrdinalIgnoreCase);
        if (!hotp && !uri.Host.Equals("totp", StringComparison.OrdinalIgnoreCase)) throw new FormatException($"Unknown OTP type '{uri.Host}' (totp or hotp).");
        var q = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var label = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        var colon = label.IndexOf(':', StringComparison.Ordinal);
        var (issuer, account) = colon >= 0 ? (label[..colon].Trim(), label[(colon + 1)..].Trim()) : ("", label);
        return new(Base32(q["secret"] ?? throw new FormatException("The URI has no secret parameter.")), hotp,
            Algorithm(q["algorithm"] ?? "SHA1"), Digits(Num(q["digits"], 6)), Period(Num(q["period"], 30)), Num(q["counter"], 0),
            q["issuer"] ?? issuer, account);
    }

    static int Num(string? s, int fallback) => s is null ? fallback : int.Parse(s, NumberStyles.Integer, Inv);

    public static string Algorithm(string name) => name.ToUpperInvariant() switch
    {
        "SHA1" or "SHA-1" => "SHA1",
        "SHA256" or "SHA-256" => "SHA256",
        "SHA512" or "SHA-512" => "SHA512",
        _ => throw new FormatException($"Unsupported algorithm '{name}' (SHA1, SHA256 or SHA512)."),
    };

    public static int Digits(int digits) => digits is >= 6 and <= 8 ? digits : throw new FormatException("Digits must be 6, 7 or 8.");
    public static int Period(int seconds) => seconds is >= 1 and <= 86400 ? seconds : throw new FormatException("Period must be 1 to 86400 seconds.");

    /// <summary>RFC 6238: the HOTP code of time step <c>floor(unix / period)</c>.</summary>
    public static string Totp(byte[] key, long unixSeconds, int period, int digits, string algorithm) =>
        Hotp(key, unixSeconds / period, digits, algorithm);

    /// <summary>RFC 4226: HMAC of the big-endian counter, dynamic truncation, last <paramref name="digits"/> decimal digits.</summary>
    public static string Hotp(byte[] key, long counter, int digits, string algorithm)
    {
        Span<byte> msg = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(msg, counter);
        Span<byte> mac = stackalloc byte[64];
        var n = algorithm switch
        {
#pragma warning disable CA5350 // HMAC-SHA1 is the RFC 4226 default and what authenticator apps use
            "SHA1" => HMACSHA1.HashData(key, msg, mac),
#pragma warning restore CA5350
            "SHA256" => HMACSHA256.HashData(key, msg, mac),
            _ => HMACSHA512.HashData(key, msg, mac),
        };
        var offset = mac[n - 1] & 0x0f;
        var binary = BinaryPrimitives.ReadInt32BigEndian(mac[offset..]) & 0x7fffffff;
        var mod = digits switch { 6 => 1_000_000, 7 => 10_000_000, _ => 100_000_000 };
        return (binary % mod).ToString(Inv).PadLeft(digits, '0');
    }

    /// <summary>RFC 4648 base32 (case-insensitive; spaces, dashes and padding ignored).</summary>
    public static byte[] Base32(string text)
    {
        var bytes = new List<byte>(text.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var ch in text)
        {
            if (ch is ' ' or '-' or '=' or '\t' or '\r' or '\n') continue;
            var v = ch switch
            {
                >= 'A' and <= 'Z' => ch - 'A',
                >= 'a' and <= 'z' => ch - 'a',
                >= '2' and <= '7' => ch - '2' + 26,
                _ => throw new FormatException($"'{ch}' is not a base32 character (A-Z, 2-7)."),
            };
            buffer = (buffer << 5) | v;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)(buffer >> bits));
            }
        }
        return bytes.Count > 0 ? [.. bytes] : throw new FormatException("The secret is empty.");
    }

    /// <summary>The TOTP/HOTP tool: options override what the URI says ("Auto" keeps it).</summary>
    internal static ToolResult Tool(string input, ToolArgs args, DateTimeOffset now)
    {
        if (input.Trim().Length == 0) return ToolResult.Fail("Paste a base32 secret or an otpauth:// URI.");
        var a = Parse(input);
        var mode = args.Get("mode", "Auto");
        var hotp = mode == "Auto" ? a.Hotp : mode == "HOTP";
        var algorithm = args.Get("algorithm", "Auto") is var alg && alg != "Auto" ? Algorithm(alg) : a.Algorithm;
        var digits = args.Get("digits", "Auto") is var d && d != "Auto" ? Digits(int.Parse(d, Inv)) : a.Digits;
        var period = Period(args.Int("period", a.Period));
        var counter = args.Int("counter", (int)Math.Min(a.Counter, int.MaxValue));
        var fields = new List<KeyValuePair<string, string>>();
        void F(string k, string v) { if (v.Length > 0) fields.Add(new(k, v)); }
        string code;
        var sb = new StringBuilder();
        if (hotp)
        {
            code = Hotp(a.Key, counter, digits, algorithm);
            var next = Hotp(a.Key, counter + 1L, digits, algorithm);
            sb.Append(code).Append("\n\nCounter: ").Append(counter).Append("\nNext (counter ").Append(counter + 1L).Append("): ").Append(next);
            F("Code", code);
            F("Next", next);
            F("Counter", counter.ToString(Inv));
        }
        else
        {
            var unix = now.ToUnixTimeSeconds();
            var step = unix / period;
            code = Hotp(a.Key, step, digits, algorithm);
            var (previous, next) = (Hotp(a.Key, step - 1, digits, algorithm), Hotp(a.Key, step + 1, digits, algorithm));
            var left = (int)(period - unix % period);
            sb.Append(code).Append("\n\nValid for ").Append(left).Append(" s\nPrevious: ").Append(previous).Append("\nNext: ").Append(next);
            F("Code", code);
            F("Seconds left", left.ToString(Inv));
            F("Previous", previous);
            F("Next", next);
            F("Time step", step.ToString(Inv));
            F("Period", period.ToString(Inv) + " s");
        }
        F("Type", hotp ? "HOTP" : "TOTP");
        F("Algorithm", algorithm);
        F("Digits", digits.ToString(Inv));
        F("Issuer", a.Issuer);
        F("Account", a.Account);
        return new(sb.ToString(), fields);
    }
}
