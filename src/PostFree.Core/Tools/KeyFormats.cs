using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace PostFree.Core.Tools;

/// <summary>A loaded RSA or EC key and whether it holds the private part.</summary>
public sealed record LoadedKey(AsymmetricAlgorithm Key, bool Private) : IDisposable
{
    public void Dispose() => Key.Dispose();
}

/// <summary>
/// RSA and EC keys between PEM (PKCS#1, SEC1, PKCS#8, encrypted PKCS#8, SPKI, or a certificate's public key), base64 DER, and
/// JWK / JWKS (RFC 7517/7518, <c>kid</c> the RFC 7638 thumbprint); and PKCS#12 bundles from a certificate and key PEM.
/// </summary>
public static class KeyFormats
{
    public const string ToJwk = "JWK", ToJwks = "JWKS", ToPem = "PEM (PKCS#8 / SPKI)", ToPemLegacy = "PEM (PKCS#1 / SEC1)", ToDer = "DER (base64)", ToPkcs12 = "PKCS#12";

    public static ToolResult Convert(string input, ToolArgs a)
    {
        var to = a.Get("to", ToJwk);
        var password = a["password"];
        if (to == ToPkcs12) return Pkcs12(input, password);
        var keys = Load(input, password);
        try
        {
            var publicOnly = a.Flag("public");
            var fields = new List<KeyValuePair<string, string>>();
            for (var i = 0; i < keys.Count; i++)
            {
                var prefix = keys.Count > 1 ? $"[{i}] " : "";
                fields.Add(new(prefix + "Key", Describe(keys[i].Key) + (keys[i].Private ? ", private" : ", public")));
                fields.Add(new(prefix + "Thumbprint (kid)", Thumbprint(keys[i].Key)));
            }
            var output = to switch
            {
                ToJwk or ToJwks => Jwks(keys, publicOnly, to == ToJwks || keys.Count > 1),
                ToPem => string.Concat(keys.Select(k => (k.Private && !publicOnly ? k.Key.ExportPkcs8PrivateKeyPem() : k.Key.ExportSubjectPublicKeyInfoPem()) + "\n")),
                ToPemLegacy => string.Concat(keys.Select(k => Legacy(k, publicOnly) + "\n")),
                ToDer => string.Concat(keys.Select(k => System.Convert.ToBase64String(k.Private && !publicOnly ? k.Key.ExportPkcs8PrivateKey() : k.Key.ExportSubjectPublicKeyInfo()) + "\n")),
                _ => throw new ArgumentException($"Unknown target '{to}'."),
            };
            return new(output, fields);
        }
        finally
        {
            foreach (var k in keys) k.Dispose();
        }
    }

    static string Legacy(LoadedKey k, bool publicOnly) => (k.Key, k.Private && !publicOnly) switch
    {
        (RSA rsa, true) => rsa.ExportRSAPrivateKeyPem(),
        (RSA rsa, false) => rsa.ExportRSAPublicKeyPem(),
        (ECDsa ec, true) => ec.ExportECPrivateKeyPem(),
        _ => k.Key.ExportSubjectPublicKeyInfoPem(), // EC public keys have no SEC1 PEM form
    };

    // ---- Loading ----

    /// <summary>Every key in the input: a JWK or JWKS, PEM blocks (keys and certificates), or one base64 DER key.</summary>
    public static List<LoadedKey> Load(string input, string? password)
    {
        var text = input.Trim();
        if (text.StartsWith('{'))
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("keys", out var set))
            {
                var list = set.EnumerateArray().Select(FromJwk).ToList();
                return list.Count > 0 ? list : throw new FormatException("The JWKS has no keys.");
            }
            return [FromJwk(doc.RootElement)];
        }
        if (text.Contains("-----BEGIN", StringComparison.Ordinal)) return FromPem(text, password);
        return [FromDer(System.Convert.FromBase64String(text))];
    }

    static List<LoadedKey> FromPem(string text, string? password)
    {
        var keys = new List<LoadedKey>();
        var span = text.AsSpan();
        while (PemEncoding.TryFind(span, out var f))
        {
            var label = span[f.Label].ToString();
            var block = span[f.Location].ToString();
            var base64 = span[f.Base64Data].ToString();
            span = span[f.Location.End..];
            if (label == "CERTIFICATE")
            {
                using var cert = X509CertificateLoader.LoadCertificate(System.Convert.FromBase64String(base64));
                keys.Add(new((AsymmetricAlgorithm?)cert.GetRSAPublicKey() ?? cert.GetECDsaPublicKey() ?? throw new NotSupportedException("Only RSA and EC certificate keys are supported."), false));
                continue;
            }
            if (!label.EndsWith("KEY", StringComparison.Ordinal)) continue;
            var isPrivate = label.Contains("PRIVATE", StringComparison.Ordinal);
            if (label == "ENCRYPTED PRIVATE KEY" && string.IsNullOrEmpty(password)) throw new ArgumentException("The key is encrypted: enter its password.");
            keys.Add(new(Import(block, label, password), isPrivate));
        }
        return keys.Count > 0 ? keys : throw new FormatException("No key or certificate PEM block found.");
    }

    static AsymmetricAlgorithm Import(string pem, string label, string? password)
    {
        if (!label.StartsWith("EC ", StringComparison.Ordinal))
        {
            var rsa = RSA.Create();
            try
            {
                if (label == "ENCRYPTED PRIVATE KEY") rsa.ImportFromEncryptedPem(pem, password); else rsa.ImportFromPem(pem);
                return rsa;
            }
            catch (Exception e) when (e is CryptographicException or ArgumentException && !label.StartsWith("RSA ", StringComparison.Ordinal))
            {
                rsa.Dispose(); // not RSA: try EC
            }
            catch
            {
                rsa.Dispose();
                throw;
            }
        }
        var ec = ECDsa.Create();
        try
        {
            if (label == "ENCRYPTED PRIVATE KEY") ec.ImportFromEncryptedPem(pem, password); else ec.ImportFromPem(pem);
            return ec;
        }
        catch (CryptographicException e)
        {
            ec.Dispose();
            throw new CryptographicException($"'{label}' is not an RSA or EC key this platform can read: {e.Message}", e);
        }
    }

    static LoadedKey FromDer(byte[] der)
    {
        var rsa = RSA.Create();
        foreach (var (import, isPrivate) in new (Action<RSA>, bool)[]
        {
            (k => k.ImportPkcs8PrivateKey(der, out _), true), (k => k.ImportSubjectPublicKeyInfo(der, out _), false),
            (k => k.ImportRSAPrivateKey(der, out _), true), (k => k.ImportRSAPublicKey(der, out _), false),
        })
            if (Try(rsa, import)) return new(rsa, isPrivate);
        rsa.Dispose();
        var ec = ECDsa.Create();
        foreach (var (import, isPrivate) in new (Action<ECDsa>, bool)[]
        {
            (k => k.ImportPkcs8PrivateKey(der, out _), true), (k => k.ImportSubjectPublicKeyInfo(der, out _), false),
            (k => k.ImportECPrivateKey(der, out _), true),
        })
            if (Try(ec, import)) return new(ec, isPrivate);
        ec.Dispose();
        throw new FormatException("Not a DER RSA or EC key (PKCS#8, SPKI, PKCS#1 or SEC1).");
    }

    static bool Try<T>(T key, Action<T> import)
    {
        try { import(key); return true; }
        catch (CryptographicException) { return false; }
    }

    // ---- JWK ----

    static string Str(JsonElement jwk, string name) =>
        jwk.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : throw new FormatException($"The JWK has no \"{name}\".");

    static byte[]? Opt(JsonElement jwk, string name, int length) =>
        jwk.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? Pad(Base64Url.DecodeFromChars(v.GetString()), length) : null;

    static byte[] Req(JsonElement jwk, string name, int length) => Pad(Base64Url.DecodeFromChars(Str(jwk, name)), length);

    /// <summary>Left-pads with zeros: JWK integers are minimal-length, .NET wants fixed lengths.</summary>
    static byte[] Pad(byte[] b, int length)
    {
        if (length <= 0 || b.Length == length) return b;
        if (b.Length > length) return b.Length - length == 1 && b[0] == 0 ? b[1..] : throw new FormatException("A JWK value is longer than the key size.");
        var padded = new byte[length];
        b.CopyTo(padded, length - b.Length);
        return padded;
    }

    public static LoadedKey FromJwk(JsonElement jwk)
    {
        switch (Str(jwk, "kty"))
        {
            case "RSA":
            {
                var n = Base64Url.DecodeFromChars(Str(jwk, "n"));
                if (n.Length > 0 && n[0] == 0) n = n[1..];
                var half = (n.Length + 1) / 2;
                var p = new RSAParameters { Modulus = n, Exponent = Base64Url.DecodeFromChars(Str(jwk, "e")) };
                var isPrivate = jwk.TryGetProperty("d", out _);
                if (isPrivate)
                {
                    if (!jwk.TryGetProperty("p", out _)) throw new NotSupportedException("A private RSA JWK needs p, q, dp, dq and qi.");
                    (p.D, p.P, p.Q) = (Req(jwk, "d", n.Length), Req(jwk, "p", half), Req(jwk, "q", half));
                    (p.DP, p.DQ, p.InverseQ) = (Req(jwk, "dp", half), Req(jwk, "dq", half), Req(jwk, "qi", half));
                }
                var rsa = RSA.Create();
                try { rsa.ImportParameters(p); }
                catch { rsa.Dispose(); throw; }
                return new(rsa, isPrivate);
            }
            case "EC":
            {
                var crv = Str(jwk, "crv");
                var (curve, size) = crv switch
                {
                    "P-256" => (ECCurve.NamedCurves.nistP256, 32),
                    "P-384" => (ECCurve.NamedCurves.nistP384, 48),
                    "P-521" => (ECCurve.NamedCurves.nistP521, 66),
                    "secp256k1" => (ECCurve.CreateFromValue("1.3.132.0.10"), 32),
                    _ => throw new NotSupportedException($"Unsupported curve '{crv}'."),
                };
                var p = new ECParameters { Curve = curve, Q = new() { X = Req(jwk, "x", size), Y = Req(jwk, "y", size) }, D = Opt(jwk, "d", size) };
                var ec = ECDsa.Create();
                try { ec.ImportParameters(p); }
                catch { ec.Dispose(); throw; }
                return new(ec, p.D is not null);
            }
            case var kty:
                throw new NotSupportedException($"JWK key type '{kty}' is not supported (RSA and EC only).");
        }
    }

    static string Jwks(List<LoadedKey> keys, bool publicOnly, bool asSet)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            if (asSet)
            {
                w.WriteStartObject();
                w.WriteStartArray("keys");
            }
            foreach (var k in keys) WriteJwk(w, k.Key, k.Private && !publicOnly);
            if (asSet)
            {
                w.WriteEndArray();
                w.WriteEndObject();
            }
        }
        return Encoding.UTF8.GetString(ms.ToArray()).ReplaceLineEndings("\n") + "\n";
    }

    static void WriteJwk(Utf8JsonWriter w, AsymmetricAlgorithm key, bool includePrivate)
    {
        w.WriteStartObject();
        switch (key)
        {
            case RSA rsa:
            {
                var p = rsa.ExportParameters(includePrivate);
                w.WriteString("kty", "RSA");
                w.WriteString("kid", Thumbprint(key));
                W(w, "n", p.Modulus);
                W(w, "e", p.Exponent);
                if (includePrivate)
                {
                    W(w, "d", p.D);
                    W(w, "p", p.P);
                    W(w, "q", p.Q);
                    W(w, "dp", p.DP);
                    W(w, "dq", p.DQ);
                    W(w, "qi", p.InverseQ);
                }
                break;
            }
            case ECDsa ec:
            {
                var p = ec.ExportParameters(includePrivate);
                w.WriteString("kty", "EC");
                w.WriteString("kid", Thumbprint(key));
                w.WriteString("crv", CurveName(ec));
                W(w, "x", p.Q.X);
                W(w, "y", p.Q.Y);
                if (includePrivate) W(w, "d", p.D);
                break;
            }
        }
        w.WriteEndObject();
    }

    static void W(Utf8JsonWriter w, string name, byte[]? value) => w.WriteString(name, Base64Url.EncodeToString(value));

    static string CurveName(ECDsa ec) => ec.ExportParameters(false).Curve.Oid?.Value switch
    {
        "1.2.840.10045.3.1.7" => "P-256",
        "1.3.132.0.34" => "P-384",
        "1.3.132.0.35" => "P-521",
        "1.3.132.0.10" => "secp256k1",
        // Windows may report only a friendly name; the key size then tells the NIST curve apart.
        _ => ec.KeySize switch { 256 => "P-256", 384 => "P-384", 521 => "P-521", _ => throw new NotSupportedException("Only P-256, P-384, P-521 and secp256k1 keys have a JWK form.") },
    };

    /// <summary>RFC 7638: SHA-256 of the required public members in lexicographic order, no whitespace, base64url.</summary>
    public static string Thumbprint(AsymmetricAlgorithm key)
    {
        var json = key switch
        {
            RSA rsa when rsa.ExportParameters(false) is var p =>
                $"{{\"e\":\"{Base64Url.EncodeToString(p.Exponent)}\",\"kty\":\"RSA\",\"n\":\"{Base64Url.EncodeToString(p.Modulus)}\"}}",
            ECDsa ec when ec.ExportParameters(false) is var p =>
                $"{{\"crv\":\"{CurveName(ec)}\",\"kty\":\"EC\",\"x\":\"{Base64Url.EncodeToString(p.Q.X)}\",\"y\":\"{Base64Url.EncodeToString(p.Q.Y)}\"}}",
            _ => throw new NotSupportedException("RSA and EC keys only."),
        };
        return Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    static string Describe(AsymmetricAlgorithm key) => key switch
    {
        RSA rsa => $"RSA {rsa.KeySize} bit",
        ECDsa ec => "EC " + CurveName(ec),
        _ => key.GetType().Name,
    };

    // ---- PKCS#12 ----

    /// <summary>A base64 .p12 of the first certificate in the input (with the input's private key) plus the other certificates
    /// as its chain. NOTE: one password both decrypts an encrypted key and protects the bundle; add a second option if needed.</summary>
    public static ToolResult Pkcs12(string input, string? password)
    {
        if (!input.Contains("PRIVATE KEY-----", StringComparison.Ordinal) || !input.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal))
            return ToolResult.Fail("Paste a certificate PEM and its private key PEM (both in the input).");
        using var leaf = input.Contains("ENCRYPTED PRIVATE KEY", StringComparison.Ordinal)
            ? X509Certificate2.CreateFromEncryptedPem(input, input, password)
            : X509Certificate2.CreateFromPem(input, input);
        var collection = new X509Certificate2Collection(leaf);
        var extra = Certificates.PemBlocks(input, "CERTIFICATE").Skip(1).Select(X509CertificateLoader.LoadCertificate).ToList();
        try
        {
            collection.AddRange(extra.ToArray());
            var pfx = collection.ExportPkcs12(Pkcs12ExportPbeParameters.Pbes2Aes256Sha256, string.IsNullOrEmpty(password) ? null : password);
            return new(System.Convert.ToBase64String(pfx), [new("Subject", leaf.Subject), new("Certificates", collection.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new("Password", string.IsNullOrEmpty(password) ? "none" : "set")]);
        }
        finally
        {
            foreach (var c in extra) c.Dispose();
        }
    }
}
