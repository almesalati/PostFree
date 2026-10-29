using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PostFree.Core.Tools;

public enum RsaPadding { OaepSha1, OaepSha256, Pkcs1 }

public enum EcCurve { P256, P384, P521 }

/// <summary>RSA and ECDSA with PEM keys. Generated keys are PKCS#8 (private) and SPKI (public); any PEM key
/// <c>ImportFromPem</c> reads is accepted (PKCS#8, PKCS#1, SEC1, SPKI), and a certificate for the public side.</summary>
public static class RsaTools
{
    /// <summary>Slow for 4096 bits (seconds): call it off the UI thread.</summary>
    public static (string PrivateKeyPem, string PublicKeyPem) Generate(int bits = 2048)
    {
        using var rsa = RSA.Create(bits);
        return (rsa.ExportPkcs8PrivateKeyPem(), rsa.ExportSubjectPublicKeyInfoPem());
    }

    public static byte[] Encrypt(string publicPem, ReadOnlySpan<byte> data, RsaPadding padding = RsaPadding.OaepSha256)
    {
        using var rsa = LoadRsa(publicPem);
        return rsa.Encrypt(data, Padding(padding));
    }

    public static byte[] Decrypt(string privatePem, ReadOnlySpan<byte> data, RsaPadding padding = RsaPadding.OaepSha256)
    {
        using var rsa = LoadRsa(privatePem);
        return rsa.Decrypt(data, Padding(padding));
    }

    /// <param name="pss">RSASSA-PSS (salt length = hash length) instead of PKCS#1 v1.5.</param>
    public static byte[] Sign(string privatePem, ReadOnlySpan<byte> data, DigestKind hash = DigestKind.Sha256, bool pss = false)
    {
        using var rsa = LoadRsa(privatePem);
        return rsa.SignData(data, Digests.Name(hash), pss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1);
    }

    public static bool Verify(string pem, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, DigestKind hash = DigestKind.Sha256, bool pss = false)
    {
        using var rsa = LoadRsa(pem);
        return rsa.VerifyData(data, signature, Digests.Name(hash), pss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1);
    }

    public static (string PrivateKeyPem, string PublicKeyPem) GenerateEc(EcCurve curve = EcCurve.P256)
    {
        using var ec = ECDsa.Create(curve switch
        {
            EcCurve.P256 => ECCurve.NamedCurves.nistP256,
            EcCurve.P384 => ECCurve.NamedCurves.nistP384,
            _ => ECCurve.NamedCurves.nistP521,
        });
        return (ec.ExportPkcs8PrivateKeyPem(), ec.ExportSubjectPublicKeyInfoPem());
    }

    /// <param name="hash">Null: the curve's usual hash (P-256 SHA-256, P-384 SHA-384, P-521 SHA-512).</param>
    /// <param name="der">DER (ASN.1, as OpenSSL writes) instead of the fixed-size r|s that JOSE and WebCrypto use.</param>
    public static byte[] SignEc(string privatePem, ReadOnlySpan<byte> data, DigestKind? hash = null, bool der = false)
    {
        using var ec = LoadEc(privatePem);
        return ec.SignData(data, Digests.Name(hash ?? CurveHash(ec)), der ? DSASignatureFormat.Rfc3279DerSequence : DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    public static bool VerifyEc(string pem, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, DigestKind? hash = null, bool der = false)
    {
        using var ec = LoadEc(pem);
        return ec.VerifyData(data, signature, Digests.Name(hash ?? CurveHash(ec)), der ? DSASignatureFormat.Rfc3279DerSequence : DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    static DigestKind CurveHash(ECDsa ec) => ec.KeySize switch { <= 256 => DigestKind.Sha256, <= 384 => DigestKind.Sha384, _ => DigestKind.Sha512 };

    static RSAEncryptionPadding Padding(RsaPadding p) => p switch
    {
        RsaPadding.OaepSha1 => RSAEncryptionPadding.OaepSHA1,
        RsaPadding.OaepSha256 => RSAEncryptionPadding.OaepSHA256,
        _ => RSAEncryptionPadding.Pkcs1,
    };

    internal static RSA LoadRsa(string pem)
    {
        if (pem.Contains("CERTIFICATE-----", StringComparison.Ordinal))
        {
            using var cert = Certificate(pem);
            return cert.GetRSAPublicKey() ?? throw new ArgumentException("The certificate doesn't hold an RSA key.");
        }
        var rsa = RSA.Create();
        try { rsa.ImportFromPem(pem); }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            rsa.Dispose();
            throw new ArgumentException("Not a usable RSA key: paste a PEM key (-----BEGIN PRIVATE KEY----- or -----BEGIN PUBLIC KEY-----). " + ex.Message, ex);
        }
        return rsa;
    }

    internal static ECDsa LoadEc(string pem)
    {
        if (pem.Contains("CERTIFICATE-----", StringComparison.Ordinal))
        {
            using var cert = Certificate(pem);
            return cert.GetECDsaPublicKey() ?? throw new ArgumentException("The certificate doesn't hold an EC key.");
        }
        var ec = ECDsa.Create();
        try { ec.ImportFromPem(pem); }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            ec.Dispose();
            throw new ArgumentException("Not a usable EC key: paste a PEM key (-----BEGIN PRIVATE KEY----- or -----BEGIN PUBLIC KEY-----). " + ex.Message, ex);
        }
        return ec;
    }

    static X509Certificate2 Certificate(string pem)
    {
        try { return X509Certificate2.CreateFromPem(pem); }
        catch (CryptographicException ex) { throw new ArgumentException("Not a valid PEM certificate. " + ex.Message, ex); }
    }
}
