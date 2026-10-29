using System.Text;
using System.Text.RegularExpressions;

namespace PostFree.Core.Tools;

/// <summary>Encoders, hashes, ciphers, signatures, JWTs, keys, ids and timestamps as Tools-window tools, over <see cref="Codecs"/>,
/// <see cref="Digests"/>, <see cref="Ciphers"/>, <see cref="RsaTools"/>, <see cref="JwtTools"/>, <see cref="Ids"/> and <see cref="Timestamps"/>.</summary>
public static partial class CryptoTools
{
    const string Encode = "Encode", Crypto = "Crypto", Generate = "Generate", Data = "Data";
    static readonly string[] Formats = ["Hex", "Base64", "Base64Url", "UTF-8"];
    static readonly string[] InFormats = ["UTF-8", "Hex", "Base64", "Base64Url"];
    static readonly string[] HashNames = ["SHA-256", "SHA-1", "SHA-384", "SHA-512", "MD5", "SHA3-256", "SHA3-384", "SHA3-512"];

    public static IReadOnlyList<DevTool> All { get; } =
    [
        // ---- Encode ----
        DevTool.Sync("enc-base64", Encode, "Base64", "Encode text as Base64 or Base64URL, or decode it.",
            [ToolOption.Choice("mode", "Mode", "Decode", "Encode"), ToolOption.Choice("variant", "Alphabet", "Standard", "URL-safe")],
            (input, a) => ToolResult.Text(Code(a["variant"] == "URL-safe" ? TextCodec.Base64Url : TextCodec.Base64, a["mode"], input)))
            with { Detect = LooksBase64, Keywords = "b64 atob btoa base64url", InputHint = "Text or Base64" },
        DevTool.Sync("enc-url", Encode, "URL encode / decode", "Percent-encoding: a whole query value (component) or a form field (+ for spaces).",
            [ToolOption.Choice("mode", "Mode", "Decode", "Encode component", "Encode form")],
            (input, a) => ToolResult.Text(a["mode"] switch
            {
                "Encode component" => Codecs.Encode(TextCodec.UrlComponent, input),
                "Encode form" => Codecs.Encode(TextCodec.Url, input),
                _ => Codecs.Decode(TextCodec.Url, input),
            })) with { Detect = s => PercentEscape().IsMatch(s), Keywords = "percent escape uri querystring", InputHint = "Text or %-encoded text" },
        DevTool.Sync("enc-html", Encode, "HTML entities", "Escape <, >, &, quotes as HTML entities, or turn entities back into text.",
            [ToolOption.Choice("mode", "Mode", "Decode", "Encode")],
            (input, a) => ToolResult.Text(Code(TextCodec.Html, a["mode"], input))) with { Detect = s => HtmlEntity().IsMatch(s), Keywords = "escape entity xml" },
        DevTool.Sync("enc-hex", Encode, "Hex", "UTF-8 text as hexadecimal bytes, or hex back to text.",
            [ToolOption.Choice("mode", "Mode", "Decode", "Encode")],
            (input, a) => ToolResult.Text(Code(TextCodec.Hex, a["mode"], input))) with { Keywords = "hexadecimal bytes base16" },
        DevTool.Sync("enc-unicode", Encode, "Unicode escapes", @"Non-ASCII characters as \uXXXX escapes, or escapes back to text.",
            [ToolOption.Choice("mode", "Mode", "Decode", "Encode")],
            (input, a) => ToolResult.Text(Code(TextCodec.UnicodeEscape, a["mode"], input))) with { Detect = s => s.Contains(@"\u", StringComparison.Ordinal), Keywords = "escape utf16 codepoint" },

        // ---- Crypto ----
        DevTool.Sync("crypto-hash", Crypto, "Hash", "MD5, SHA-1, SHA-2 and SHA-3 digests; every algorithm is listed below.",
            [ToolOption.Choice("alg", "Algorithm", HashNames), ToolOption.Choice("in", "Input is", InFormats), ToolOption.Choice("out", "Output", Formats[..3])],
            Hash) with { Keywords = "digest md5 sha sha256 sha1 checksum", Chainable = true },
        DevTool.Sync("crypto-hmac", Crypto, "HMAC", "Keyed hash (HMAC) of the input, as used for request signatures.",
            [ToolOption.Choice("alg", "Algorithm", HashNames[..5]), new("key", "Key", Secret: true), ToolOption.Choice("keyIn", "Key is", InFormats),
             ToolOption.Choice("in", "Input is", InFormats), ToolOption.Choice("out", "Output", Formats[..3])],
            (input, a) => ToolResult.Text(Bytes.Format(Digests.Hmac(Digest(a["alg"]), Parse(a["key"], a["keyIn"]), Parse(input, a["in"])), Fmt(a["out"]))))
            with { Keywords = "signature mac sign hmacsha256" },
        DevTool.Sync("crypto-cipher", Crypto, "Encrypt / decrypt", "AES-GCM, AES-CBC, AES-CTR, AES-ECB, ChaCha20-Poly1305, or a passphrase (OpenSSL / CryptoJS compatible).",
            [ToolOption.Choice("dir", "Direction", "Encrypt", "Decrypt"),
             ToolOption.Choice("alg", "Cipher", "AES-GCM", "AES-CBC", "AES-CTR", "AES-ECB", "ChaCha20-Poly1305", "Passphrase (CryptoJS)"),
             new("key", "Key or passphrase", Secret: true, Placeholder: "16, 24 or 32 bytes; or a passphrase"), ToolOption.Choice("keyIn", "Key is", "Hex", "Base64", "UTF-8"),
             new("iv", "IV / nonce", Placeholder: "Empty: random, put in front of the output"), new("aad", "Associated data (GCM)"),
             ToolOption.Choice("data", "Ciphertext as", "Base64", "Hex")],
            Cipher) with { Keywords = "aes gcm cbc cryptojs openssl chacha encryption decryption", Chainable = true },
        DevTool.Sync("crypto-rsa", Crypto, "RSA encrypt / decrypt", "Encrypt with a public key or decrypt with a private key (OAEP or PKCS#1 v1.5).",
            [ToolOption.Choice("dir", "Direction", "Encrypt", "Decrypt"), new("pem", "Key (PEM)", ToolOptionKind.Multiline, Secret: true),
             ToolOption.Choice("pad", "Padding", "OAEP SHA-256", "OAEP SHA-1", "PKCS#1 v1.5"), ToolOption.Choice("data", "Ciphertext as", "Base64", "Hex")],
            Rsa) with { Keywords = "pem public private key oaep" },
        DevTool.Sync("crypto-sign", Crypto, "Sign / verify", "RSA (PKCS#1 v1.5 or PSS) and ECDSA signatures of the input with a PEM key.",
            [ToolOption.Choice("op", "Operation", "Sign", "Verify"), ToolOption.Choice("alg", "Algorithm", "RSA PKCS#1 v1.5", "RSA-PSS", "ECDSA"),
             ToolOption.Choice("hash", "Hash", "SHA-256", "SHA-384", "SHA-512"), new("pem", "Key (PEM)", ToolOptionKind.Multiline, Secret: true),
             new("sig", "Signature (verify)", ToolOptionKind.Multiline), ToolOption.Choice("out", "Signature as", "Base64", "Hex", "Base64Url")],
            Sign) with { Keywords = "signature rsa ecdsa pss verify" },
        new DevTool("crypto-keygen", Crypto, "Key pair generator", "A new RSA or EC key pair as PEM (PKCS#8 private, SPKI public).",
            [ToolOption.Choice("type", "Key", "RSA 2048", "RSA 3072", "RSA 4096", "EC P-256", "EC P-384", "EC P-521")],
            (_, a, _) => Task.Run(() => DevTool.Guard(() => KeyGen(a))))
            { Live = false, NoInput = true, Chainable = false, Keywords = "rsa ec ecdsa pem generate keypair" },
        DevTool.Sync("crypto-jwt", Crypto, "JWT decode / verify", "Header, payload and times of a JSON Web Token; give a secret or PEM key to verify its signature.",
            [new("key", "Verify with (secret or PEM)", ToolOptionKind.Multiline, Secret: true), ToolOption.Choice("keyIn", "Secret is", "UTF-8", "Base64", "Hex")],
            JwtDecode) with { Detect = s => Jwt().IsMatch(s), Keywords = "jwt token bearer jws claims", InputHint = "Paste a JWT", Chainable = true },
        DevTool.Sync("crypto-jwt-sign", Crypto, "JWT sign", "Sign a JSON payload as a JWT (HS*, RS*, PS*, ES*).",
            [ToolOption.Choice("alg", "Algorithm", "HS256", "HS384", "HS512", "RS256", "RS384", "RS512", "PS256", "PS384", "PS512", "ES256", "ES384", "ES512"),
             new("key", "Secret or private key (PEM)", ToolOptionKind.Multiline, Secret: true), ToolOption.Choice("keyIn", "Secret is", "UTF-8", "Base64", "Hex"),
             new("header", "Extra header (JSON)", ToolOptionKind.Multiline, Placeholder: "{ \"kid\": \"key-1\" }")],
            (input, a) => ToolResult.Text(JwtTools.Sign(a["alg"], a.Get("header") is { Length: > 0 } h ? h : null, input.Trim().Length == 0 ? "{}" : input, a["key"], SecretFmt(a["keyIn"]))))
            with { Keywords = "jwt token create sign", InputHint = "Payload (JSON)" },
        new DevTool("crypto-pbkdf2", Crypto, "PBKDF2", "Derive a key from a password with PBKDF2 (HMAC-SHA-1/256/512).",
            [new("salt", "Salt"), ToolOption.Choice("saltIn", "Salt is", InFormats), new("iter", "Iterations", Default: "600000"),
             new("len", "Length (bytes)", Default: "32"), ToolOption.Choice("hash", "Hash", "SHA-256", "SHA-1", "SHA-512"), ToolOption.Choice("out", "Output", Formats[..3])],
            (input, a, _) => Task.Run(() => DevTool.Guard(() => ToolResult.Text(Bytes.Format(Ciphers.Pbkdf2(Encoding.UTF8.GetBytes(input), Parse(a["salt"], a["saltIn"]),
                a.Int("iter", 600_000), a.Int("len", 32), Digest(a["hash"])), Fmt(a["out"]))))))
            { Live = false, Keywords = "kdf password derive key", InputHint = "Password" },

        // ---- Generate ----
        DevTool.Sync("gen-id", Generate, "UUID / ULID / NanoID", "Random identifiers: UUID v4, UUID v7 (time-ordered), ULID or NanoID.",
            [ToolOption.Choice("kind", "Kind", "UUID v4", "UUID v7", "ULID", "NanoID"), new("count", "How many", Default: "5"), ToolOption.Flag("upper", "Upper case")],
            (_, a) =>
            {
                var n = Math.Clamp(a.Int("count", 5), 1, 1000);
                var ids = Enumerable.Range(0, n).Select(_ => a["kind"] switch { "UUID v7" => Ids.UuidV7(), "ULID" => Ids.Ulid(), "NanoID" => Ids.NanoId(), _ => Ids.UuidV4() });
                return ToolResult.Text(string.Join("\n", a.Flag("upper") ? ids.Select(i => i.ToUpperInvariant()) : ids));
            }) with { NoInput = true, Chainable = false, Keywords = "guid uuid ulid nanoid identifier random" },
        DevTool.Sync("gen-password", Generate, "Password / secret", "Random passwords, or random bytes as hex/Base64 for API keys and secrets.",
            [ToolOption.Choice("kind", "Kind", "Password", "Random bytes"), new("len", "Length (characters or bytes)", Default: "24"), new("count", "How many", Default: "5"),
             ToolOption.Flag("lower", "a-z", true), ToolOption.Flag("upper", "A-Z", true), ToolOption.Flag("digits", "0-9", true), ToolOption.Flag("symbols", "Symbols", true),
             ToolOption.Choice("fmt", "Bytes as", "Hex", "Base64", "Base64Url")],
            (_, a) =>
            {
                var (n, len) = (Math.Clamp(a.Int("count", 5), 1, 200), Math.Clamp(a.Int("len", 24), 1, 4096));
                return ToolResult.Text(string.Join("\n", Enumerable.Range(0, n).Select(_ => a["kind"] == "Random bytes"
                    ? Ids.RandomBytes(len, Fmt(a["fmt"]))
                    : Ids.Password(len, a.Flag("lower"), a.Flag("upper"), a.Flag("digits"), a.Flag("symbols")))));
            }) with { NoInput = true, Chainable = false, Keywords = "password secret random key token generate" },

        // ---- Data ----
        DevTool.Sync("data-timestamp", Data, "Timestamp converter", "Unix seconds or milliseconds, ISO 8601 or RFC 1123 dates in every format; empty means now.",
            [], (input, _) =>
            {
                var t = Timestamps.Parse(input.Trim());
                return new ToolResult(t.IsoUtc,
                [
                    new("Unix seconds", t.UnixSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new("Unix milliseconds", t.UnixMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new("ISO 8601 (UTC)", t.IsoUtc), new("ISO 8601 (local)", t.IsoLocal), new("RFC 1123", t.Rfc1123), new("Relative", t.Relative),
                ]);
            }) with { Detect = s => UnixTime().IsMatch(s) || IsoDate().IsMatch(s), Keywords = "epoch unix date time iso rfc", InputHint = "1730203200, 2026-10-29T12:00:00Z…" },
    ];

    static string Code(TextCodec codec, string mode, string input) => mode.StartsWith("Encode", StringComparison.Ordinal) ? Codecs.Encode(codec, input) : Codecs.Decode(codec, input.Trim());

    static ByteFormat Fmt(string name) => name switch { "Base64" => ByteFormat.Base64, "Base64Url" => ByteFormat.Base64Url, "UTF-8" => ByteFormat.Utf8, _ => ByteFormat.Hex };
    static ByteFormat SecretFmt(string name) => name switch { "Base64" => ByteFormat.Base64, "Hex" => ByteFormat.Hex, _ => ByteFormat.Utf8 };
    static byte[] Parse(string text, string format) => Bytes.Parse(format == "UTF-8" ? text : text.Trim(), Fmt(format));

    static DigestKind Digest(string name) => name switch
    {
        "MD5" => DigestKind.Md5, "SHA-1" => DigestKind.Sha1, "SHA-384" => DigestKind.Sha384, "SHA-512" => DigestKind.Sha512,
        "SHA3-256" => DigestKind.Sha3_256, "SHA3-384" => DigestKind.Sha3_384, "SHA3-512" => DigestKind.Sha3_512, _ => DigestKind.Sha256,
    };

    static ToolResult Hash(string input, ToolArgs a)
    {
        var data = Parse(input, a["in"]);
        var fmt = Fmt(a["out"]);
        List<KeyValuePair<string, string>> fields = [];
        foreach (var name in HashNames)
            if (Digests.IsSupported(Digest(name))) fields.Add(new(name, Bytes.Format(Digests.Hash(Digest(name), data), fmt)));
        return new ToolResult(Bytes.Format(Digests.Hash(Digest(a["alg"]), data), fmt), fields);
    }

    static ToolResult Cipher(string input, ToolArgs a)
    {
        var encrypt = a["dir"] != "Decrypt";
        var alg = a["alg"];
        var outFmt = a["data"] == "Hex" ? ByteFormat.Hex : ByteFormat.Base64;
        if (alg.StartsWith("Passphrase", StringComparison.Ordinal))
            return ToolResult.Text(encrypt
                ? Bytes.Format(Ciphers.PassphraseEncrypt(a["key"], Encoding.UTF8.GetBytes(input)), outFmt)
                : Encoding.UTF8.GetString(Ciphers.PassphraseDecrypt(a["key"], Bytes.Parse(input.Trim(), outFmt))));
        var key = Parse(a["key"], a["keyIn"] == "UTF-8" ? "UTF-8" : a["keyIn"]);
        var iv = a["iv"].Trim().Length == 0 ? [] : Bytes.Parse(a["iv"].Trim(), a["keyIn"] == "Base64" ? ByteFormat.Base64 : ByteFormat.Hex);
        var aad = Encoding.UTF8.GetBytes(a["aad"]);
        var data = encrypt ? Encoding.UTF8.GetBytes(input) : Bytes.Parse(input.Trim(), outFmt);
        byte[] result = alg switch
        {
            "AES-GCM" => encrypt ? Ciphers.AesGcmEncrypt(key, data, iv, aad) : Ciphers.AesGcmDecrypt(key, data, aad),
            "ChaCha20-Poly1305" => encrypt ? Ciphers.ChaCha20Poly1305Encrypt(key, data, iv, aad) : Ciphers.ChaCha20Poly1305Decrypt(key, data, aad),
            _ => (alg switch { "AES-CTR" => AesMode.Ctr, "AES-ECB" => AesMode.Ecb, _ => AesMode.Cbc }, encrypt) switch
            {
                (var mode, true) => Ciphers.AesEncrypt(mode, key, data, iv, padding: mode != AesMode.Ctr),
                (var mode, false) => Ciphers.AesDecrypt(mode, key, data, iv, padding: mode != AesMode.Ctr),
            },
        };
        return ToolResult.Text(encrypt ? Bytes.Format(result, outFmt) : Encoding.UTF8.GetString(result));
    }

    static ToolResult Rsa(string input, ToolArgs a)
    {
        var pad = a["pad"] switch { "OAEP SHA-1" => RsaPadding.OaepSha1, "PKCS#1 v1.5" => RsaPadding.Pkcs1, _ => RsaPadding.OaepSha256 };
        var fmt = a["data"] == "Hex" ? ByteFormat.Hex : ByteFormat.Base64;
        return ToolResult.Text(a["dir"] == "Decrypt"
            ? Encoding.UTF8.GetString(RsaTools.Decrypt(a["pem"], Bytes.Parse(input.Trim(), fmt), pad))
            : Bytes.Format(RsaTools.Encrypt(a["pem"], Encoding.UTF8.GetBytes(input), pad), fmt));
    }

    static ToolResult Sign(string input, ToolArgs a)
    {
        var (data, hash, fmt) = (Encoding.UTF8.GetBytes(input), Digest(a["hash"]), Fmt(a["out"]));
        var ec = a["alg"] == "ECDSA";
        var pss = a["alg"] == "RSA-PSS";
        if (a["op"] != "Verify")
            return ToolResult.Text(Bytes.Format(ec ? RsaTools.SignEc(a["pem"], data, hash) : RsaTools.Sign(a["pem"], data, hash, pss), fmt));
        var sig = Bytes.Parse(a["sig"].Trim(), fmt);
        var ok = ec ? RsaTools.VerifyEc(a["pem"], data, sig, hash) : RsaTools.Verify(a["pem"], data, sig, hash, pss);
        return ok ? ToolResult.Text("Valid signature") : ToolResult.Fail("The signature does not match this input and key.");
    }

    static ToolResult KeyGen(ToolArgs a)
    {
        var type = a["type"];
        var (priv, pub) = type.StartsWith("EC", StringComparison.Ordinal)
            ? RsaTools.GenerateEc(type switch { "EC P-384" => EcCurve.P384, "EC P-521" => EcCurve.P521, _ => EcCurve.P256 })
            : RsaTools.Generate(int.Parse(type[4..], System.Globalization.CultureInfo.InvariantCulture));
        return ToolResult.Text(priv.TrimEnd() + "\n\n" + pub.TrimEnd() + "\n");
    }

    static ToolResult JwtDecode(string input, ToolArgs a)
    {
        var token = input.Trim();
        if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) token = token[7..].Trim();
        var jwt = JwtTools.Decode(token);
        static string When(DateTimeOffset? t) => t is { } v ? $"{v:u} ({Timestamps.From(v).Relative})" : "—";
        List<KeyValuePair<string, string>> fields =
        [
            new("Algorithm", jwt.Algorithm), new("Issued", When(jwt.IssuedAt)), new("Not before", When(jwt.NotBefore)),
            new("Expires", When(jwt.Expires)), new("Expired", jwt.IsExpired ? "yes" : "no"),
        ];
        if (a["key"].Trim().Length > 0)
            fields.Insert(0, new("Signature", JwtTools.Verify(token, a["key"].Trim(), SecretFmt(a["keyIn"])) switch
            {
                JwtVerification.Valid => "valid",
                JwtVerification.Unsigned => "unsigned (alg none)",
                _ => "INVALID for this key",
            }));
        return new ToolResult(jwt.HeaderJson + "\n" + jwt.PayloadJson, fields);
    }

    static bool LooksBase64(string s) =>
        s.Length >= 16 && !Jwt().IsMatch(s) && Base64Shape().IsMatch(s) && !HexOnly().IsMatch(s) && s.Any(char.IsLower) && s.Any(char.IsUpper);

    [GeneratedRegex(@"^eyJ[\w-]*\.[\w-]+\.[\w-]*$")] private static partial Regex Jwt();
    [GeneratedRegex(@"^[A-Za-z0-9+/_-]+={0,2}$")] private static partial Regex Base64Shape();
    [GeneratedRegex(@"^[0-9a-fA-F]+$")] private static partial Regex HexOnly();
    [GeneratedRegex(@"%[0-9A-Fa-f]{2}")] private static partial Regex PercentEscape();
    [GeneratedRegex(@"&(#\d+|#x[0-9a-fA-F]+|[a-z]+);")] private static partial Regex HtmlEntity();
    [GeneratedRegex(@"^\d{10}(\d{3})?$")] private static partial Regex UnixTime();
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}([T ]\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:?\d{2})?)?$")] private static partial Regex IsoDate();
}
