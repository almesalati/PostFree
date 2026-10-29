using System.Security.Cryptography;
using System.Text;

namespace PostFree.Core.Tools;

/// <summary>The Security family of the Tools window: certificates, TLS, keys, OTP codes, PKCE and password hashes.</summary>
public static class SecurityTools
{
    const string Category = "Security";
    const int MaxInput = 10 * 1024 * 1024;
    const string PkceAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~";

    static readonly ToolOption[] KeyOptions =
    [
        new("cn", "Subject", Default: "localhost", Placeholder: "CN, or a full DN like CN=api, O=Acme"),
        new("sans", "Subject alternative names", Default: "localhost, 127.0.0.1", Placeholder: "Comma list: DNS names, IPs, emails, URIs"),
        ToolOption.Choice("key", "Key type", "ECDSA P-256", "ECDSA P-384", "RSA 2048", "RSA 3072", "RSA 4096"),
        new("days", "Validity (days)", Default: "365"),
        ToolOption.Flag("ca", "Certificate authority (CA)"),
    ];

    public static IReadOnlyList<DevTool> All { get; } =
    [
        Tool("sec-cert-inspect", "Certificate inspector",
            "Decode X.509 certificates and chains (PEM, base64 DER, PKCS#12): subject, SANs, validity, key, usages, fingerprints and chain status.",
            [new("password", "PKCS#12 password", Secret: true)], (i, a) => Certificates.Inspect(i, a["password"])) with
        {
            Chainable = false,
            InputHint = "Paste PEM certificates (a chain is fine), base64 DER, or a base64 .p12/.pfx",
            Detect = s => Head(s).Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal),
            Keywords = "x509 x.509 certificate cert pem der crt cer pfx p12 pkcs12 chain san fingerprint openssl ssl tls",
        },
        new DevTool("sec-tls-inspect", Category, "TLS inspector",
            "Connect to a server and report the TLS protocol, cipher suite, ALPN, certificate chain and validation errors.",
            [], (i, _, ct) => Certificates.InspectTlsAsync(i, ct))
        {
            Live = false,
            Chainable = false,
            InputHint = "host[:port] or https://example.com",
            Keywords = "tls ssl https handshake cipher alpn certificate chain expiry openssl s_client",
        },
        Tool("sec-cert-generate", "Self-signed certificate",
            "Generate a key pair and a self-signed certificate (PEM), for a server or a CA.", KeyOptions, (_, a) => Certificates.Generate(a, csr: false)) with
        {
            Live = false,
            NoInput = true,
            Keywords = "generate self-signed certificate x509 pem key rsa ecdsa ca openssl req",
        },
        Tool("sec-csr-generate", "CSR generator",
            "Generate a key pair and a PKCS#10 certificate signing request (PEM).", KeyOptions, (_, a) => Certificates.Generate(a, csr: true)) with
        {
            Live = false,
            NoInput = true,
            Keywords = "csr pkcs10 certificate signing request generate key openssl req",
        },
        Tool("sec-csr-inspect", "CSR decoder",
            "Decode a PKCS#10 certificate signing request: subject, key, requested extensions; checks its signature.", [], (i, _) => Certificates.InspectCsr(i)) with
        {
            Chainable = false,
            InputHint = "Paste a -----BEGIN CERTIFICATE REQUEST----- PEM",
            Detect = s => Head(s).Contains("BEGIN CERTIFICATE REQUEST", StringComparison.Ordinal) || Head(s).Contains("BEGIN NEW CERTIFICATE REQUEST", StringComparison.Ordinal),
            Keywords = "csr pkcs10 certificate signing request decode",
        },
        Tool("sec-key-convert", "Key converter",
            "Convert RSA and EC keys between PEM (PKCS#1, SEC1, PKCS#8, SPKI), DER and JWK/JWKS; bundle a certificate and key as PKCS#12.",
            [
                ToolOption.Choice("to", "Convert to", KeyFormats.ToJwk, KeyFormats.ToJwks, KeyFormats.ToPem, KeyFormats.ToPemLegacy, KeyFormats.ToDer, KeyFormats.ToPkcs12),
                ToolOption.Flag("public", "Public key only"),
                new("password", "Password (encrypted key, PKCS#12)", Secret: true),
            ], KeyFormats.Convert) with
        {
            InputHint = "Paste a PEM key or certificate, a JWK / JWKS, or base64 DER",
            Detect = DetectKey,
            Keywords = "jwk jwks pem der pkcs1 pkcs8 spki sec1 rsa ec ecdsa public private key convert thumbprint kid p12 pfx",
        },
        Tool("sec-totp", "TOTP / HOTP",
            "One-time codes from a base32 secret or an otpauth:// URI: the current code, seconds left, previous and next codes.",
            [
                ToolOption.Choice("mode", "Type", "Auto", "TOTP", "HOTP"),
                ToolOption.Choice("algorithm", "Algorithm", "Auto", "SHA1", "SHA256", "SHA512"),
                ToolOption.Choice("digits", "Digits", "Auto", "6", "7", "8"),
                new("period", "Period (s)", Placeholder: "30"),
                new("counter", "Counter (HOTP)", Placeholder: "0"),
            ], (i, a) => Otp.Tool(i, a, DateTimeOffset.UtcNow)) with
        {
            Chainable = false,
            InputHint = "Base32 secret or otpauth://totp/Issuer:account?secret=…",
            Detect = s => s.AsSpan().TrimStart().StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase),
            Keywords = "totp hotp otp 2fa mfa one-time code authenticator google otpauth rfc6238 rfc4226",
        },
        Tool("sec-pkce", "PKCE",
            "Generate an OAuth 2.0 PKCE code verifier and its code challenge (RFC 7636).",
            [new("length", "Verifier length (43-128)", Default: "64"), ToolOption.Choice("method", "Method", "S256", "plain")], (_, a) => Pkce(a)) with
        {
            NoInput = true,
            Chainable = false,
            Keywords = "pkce oauth oauth2 code verifier challenge s256 rfc7636",
        },
        Tool("sec-password-hash", "Password hash",
            "Hash a password with bcrypt, scrypt, Argon2id or PBKDF2-SHA256, or verify it against a stored hash.",
            [
                ToolOption.Choice("algorithm", "Algorithm", "bcrypt", "Argon2id", "scrypt", "PBKDF2-SHA256"),
                new("bcryptCost", "bcrypt cost (4-16)", Default: "12"),
                new("argonMemory", "Argon2 memory (KiB)", Default: "19456"),
                new("argonIterations", "Argon2 iterations", Default: "2"),
                new("argonParallelism", "Argon2 parallelism", Default: "1"),
                new("scryptN", "scrypt N", Default: "32768"),
                new("scryptR", "scrypt r", Default: "8"),
                new("scryptP", "scrypt p", Default: "1"),
                new("pbkdf2Iterations", "PBKDF2 iterations", Default: "600000"),
                new("verify", "Verify against", ToolOptionKind.Multiline, Placeholder: "A stored hash: $2b$…, $argon2id$…, $scrypt$…, $pbkdf2-sha256$…"),
            ], PasswordHashing.Tool) with
        {
            Live = false,
            Chainable = false,
            InputHint = "The password",
            Keywords = "password hash bcrypt scrypt argon2 argon2id pbkdf2 verify kdf phc",
        },
    ];

    /// <summary>A synchronous tool in this family with the input size cap.</summary>
    static DevTool Tool(string id, string name, string description, IReadOnlyList<ToolOption> options, Func<string, ToolArgs, ToolResult> run) =>
        DevTool.Sync(id, Category, name, description, options, (input, args) =>
            input.Length > MaxInput ? ToolResult.Fail("The input is over 10 MB.") : run(input, args));

    /// <summary>The first 64 KB: Detect stays cheap on huge pastes.</summary>
    static ReadOnlySpan<char> Head(string s) => s.AsSpan(0, Math.Min(s.Length, 64 * 1024));

    static bool DetectKey(string s)
    {
        var head = Head(s).TrimStart();
        return head.StartsWith("{") && (head.Contains("\"kty\":", StringComparison.Ordinal) || head.Contains("\"kty\" :", StringComparison.Ordinal))
            || head.Contains("PRIVATE KEY-----", StringComparison.Ordinal) && !head.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal)
            || head.Contains("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal) || head.Contains("-----BEGIN RSA PUBLIC KEY-----", StringComparison.Ordinal);
    }

    static ToolResult Pkce(ToolArgs a)
    {
        var length = a.Int("length", 64);
        if (length is < 43 or > 128) return ToolResult.Fail("The verifier length must be 43 to 128 characters.");
        var method = a.Get("method", "S256");
        var verifier = RandomNumberGenerator.GetString(PkceAlphabet, length);
        var challenge = PkceChallenge(verifier, method);
        return new($"code_verifier={verifier}\ncode_challenge={challenge}\ncode_challenge_method={method}\n",
            [new("code_verifier", verifier), new("code_challenge", challenge), new("code_challenge_method", method)]);
    }

    /// <summary>RFC 7636: S256 is base64url(SHA-256(ASCII verifier)) without padding; plain is the verifier itself.</summary>
    public static string PkceChallenge(string verifier, string method) =>
        method == "plain" ? verifier : System.Buffers.Text.Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
}
