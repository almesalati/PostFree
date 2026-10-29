using System.Security.Cryptography;

namespace PostFree.Core.Tools;

/// <summary>SHA-3 kinds need platform support (<see cref="SHA3_256.IsSupported"/>: Windows 11 / recent OpenSSL).</summary>
public enum DigestKind { Md5, Sha1, Sha256, Sha384, Sha512, Sha3_256, Sha3_384, Sha3_512 }

// NOTE: no CRC32 (System.IO.Hashing is a separate package). Add it if the Tools window needs checksums.
public static class Digests
{
    public static byte[] Hash(DigestKind kind, ReadOnlySpan<byte> data) => Check(kind) switch
    {
        DigestKind.Md5 => MD5.HashData(data),
        DigestKind.Sha1 => SHA1.HashData(data),
        DigestKind.Sha256 => SHA256.HashData(data),
        DigestKind.Sha384 => SHA384.HashData(data),
        DigestKind.Sha512 => SHA512.HashData(data),
        DigestKind.Sha3_256 => SHA3_256.HashData(data),
        DigestKind.Sha3_384 => SHA3_384.HashData(data),
        _ => SHA3_512.HashData(data),
    };

    public static byte[] Hmac(DigestKind kind, ReadOnlySpan<byte> key, ReadOnlySpan<byte> data) => Check(kind) switch
    {
        DigestKind.Md5 => HMACMD5.HashData(key, data),
        DigestKind.Sha1 => HMACSHA1.HashData(key, data),
        DigestKind.Sha256 => HMACSHA256.HashData(key, data),
        DigestKind.Sha384 => HMACSHA384.HashData(key, data),
        DigestKind.Sha512 => HMACSHA512.HashData(key, data),
        DigestKind.Sha3_256 => HMACSHA3_256.HashData(key, data),
        DigestKind.Sha3_384 => HMACSHA3_384.HashData(key, data),
        _ => HMACSHA3_512.HashData(key, data),
    };

    /// <summary>Whether this platform has <paramref name="kind"/> (SHA-3 may be missing).</summary>
    public static bool IsSupported(DigestKind kind) => kind switch
    {
        DigestKind.Sha3_256 => SHA3_256.IsSupported,
        DigestKind.Sha3_384 => SHA3_384.IsSupported,
        DigestKind.Sha3_512 => SHA3_512.IsSupported,
        _ => true,
    };

    static DigestKind Check(DigestKind kind) =>
        IsSupported(kind) ? kind : throw new PlatformNotSupportedException($"{kind.ToString().ToUpperInvariant().Replace('_', '-')} isn't available on this system.");

    internal static HashAlgorithmName Name(DigestKind kind) => Check(kind) switch
    {
        DigestKind.Md5 => HashAlgorithmName.MD5,
        DigestKind.Sha1 => HashAlgorithmName.SHA1,
        DigestKind.Sha256 => HashAlgorithmName.SHA256,
        DigestKind.Sha384 => HashAlgorithmName.SHA384,
        DigestKind.Sha512 => HashAlgorithmName.SHA512,
        DigestKind.Sha3_256 => HashAlgorithmName.SHA3_256,
        DigestKind.Sha3_384 => HashAlgorithmName.SHA3_384,
        _ => HashAlgorithmName.SHA3_512,
    };

    /// <summary>"sha256", "SHA-256", "sha3-256", "md5", ... (case, '-' and '_' ignored).</summary>
    internal static DigestKind Parse(string name) => name.Replace("-", "").Replace("_", "").ToLowerInvariant() switch
    {
        "md5" => DigestKind.Md5,
        "sha1" => DigestKind.Sha1,
        "sha256" => DigestKind.Sha256,
        "sha384" => DigestKind.Sha384,
        "sha512" => DigestKind.Sha512,
        "sha3256" => DigestKind.Sha3_256,
        "sha3384" => DigestKind.Sha3_384,
        "sha3512" => DigestKind.Sha3_512,
        _ => throw new ArgumentException($"Unknown hash '{name}'; use md5, sha1, sha256, sha384, sha512, sha3-256, sha3-384 or sha3-512."),
    };
}
