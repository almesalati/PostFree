using System.Security.Cryptography;
using System.Text;

namespace PostFree.Core.Tools;

public enum AesMode { Cbc, Ecb, Ctr }

/// <summary>Symmetric encryption. AEAD output is nonce (12 bytes) | ciphertext | tag (16 bytes). For CBC and CTR a missing IV means a random
/// one, prepended to the output (and read back from the input's first 16 bytes on decrypt); a given IV is not included.</summary>
public static class Ciphers
{
    const int Block = 16, NonceSize = 12, TagSize = 16, SaltSize = 8;
    public const int MaxPbkdf2Iterations = 10_000_000;

    static ReadOnlySpan<byte> Salted => "Salted__"u8;

    public static byte[] AesGcmEncrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> nonce = default, ReadOnlySpan<byte> aad = default)
    {
        var output = Sealed(nonce, plaintext.Length, out var n, out var ct, out var tag);
        using var gcm = new AesGcm(key, TagSize);
        gcm.Encrypt(n, plaintext, ct, tag, aad);
        return output;
    }

    public static byte[] AesGcmDecrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data, ReadOnlySpan<byte> aad = default)
    {
        var plaintext = Open(data, "AES-GCM");
        using var gcm = new AesGcm(key, TagSize);
        gcm.Decrypt(data[..NonceSize], data[NonceSize..^TagSize], data[^TagSize..], plaintext, aad);
        return plaintext;
    }

    public static bool ChaCha20Poly1305Supported => ChaCha20Poly1305.IsSupported;

    public static byte[] ChaCha20Poly1305Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> nonce = default, ReadOnlySpan<byte> aad = default)
    {
        var output = Sealed(nonce, plaintext.Length, out var n, out var ct, out var tag);
        using var c = NewChaCha(key);
        c.Encrypt(n, plaintext, ct, tag, aad);
        return output;
    }

    public static byte[] ChaCha20Poly1305Decrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data, ReadOnlySpan<byte> aad = default)
    {
        var plaintext = Open(data, "ChaCha20-Poly1305");
        using var c = NewChaCha(key);
        c.Decrypt(data[..NonceSize], data[NonceSize..^TagSize], data[^TagSize..], plaintext, aad);
        return plaintext;
    }

    /// <param name="padding">PKCS#7. CryptoJS pads in CTR mode too; pass false for standard (unpadded) CTR.</param>
    public static byte[] AesEncrypt(AesMode mode, ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> iv = default, bool padding = true)
    {
        var randomIv = iv.IsEmpty && mode != AesMode.Ecb;
        Span<byte> v = stackalloc byte[Block];
        if (randomIv) RandomNumberGenerator.Fill(v);
        else if (mode != AesMode.Ecb) CheckIv(iv).CopyTo(v);
        using var aes = NewAes(key);
        var pad = padding ? PaddingMode.PKCS7 : PaddingMode.None;
        var ct = mode switch
        {
            AesMode.Cbc => aes.EncryptCbc(plaintext, v, pad),
            AesMode.Ecb => aes.EncryptEcb(plaintext, pad),
            _ => Ctr(aes, v, padding ? Pad(plaintext) : plaintext),
        };
        return randomIv ? [.. v, .. ct] : ct;
    }

    public static byte[] AesDecrypt(AesMode mode, ReadOnlySpan<byte> key, ReadOnlySpan<byte> data, ReadOnlySpan<byte> iv = default, bool padding = true)
    {
        if (iv.IsEmpty && mode != AesMode.Ecb)
        {
            if (data.Length < Block) throw new CryptographicException("Too short: the data should start with its 16-byte IV.");
            iv = data[..Block];
            data = data[Block..];
        }
        else if (mode != AesMode.Ecb) CheckIv(iv);
        using var aes = NewAes(key);
        var pad = padding ? PaddingMode.PKCS7 : PaddingMode.None;
        return mode switch
        {
            AesMode.Cbc => aes.DecryptCbc(data, iv, pad),
            AesMode.Ecb => aes.DecryptEcb(data, pad),
            _ => padding ? Unpad(Ctr(aes, iv, data)) : Ctr(aes, iv, data),
        };
    }

    /// <summary>OpenSSL <c>enc -aes-256-cbc -md md5</c> format, which <c>CryptoJS.AES.encrypt(text, "passphrase")</c> produces:
    /// "Salted__" | 8-byte salt | ciphertext, key and IV from <see cref="EvpBytesToKey"/>. A missing salt means a random one.</summary>
    public static byte[] PassphraseEncrypt(string passphrase, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> salt = default)
    {
        Span<byte> s = stackalloc byte[SaltSize];
        if (salt.IsEmpty) RandomNumberGenerator.Fill(s);
        else if (salt.Length != SaltSize) throw new ArgumentException("The salt must be 8 bytes.");
        else salt.CopyTo(s);
        var (key, iv) = EvpBytesToKey(Encoding.UTF8.GetBytes(passphrase), s);
        return [.. Salted, .. s, .. AesEncrypt(AesMode.Cbc, key, plaintext, iv)];
    }

    public static byte[] PassphraseDecrypt(string passphrase, ReadOnlySpan<byte> data)
    {
        if (data.Length < Salted.Length + SaltSize || !data.StartsWith(Salted))
            throw new CryptographicException("Not passphrase-encrypted data: it should start with \"Salted__\" (\"U2FsdGVkX1\" in Base64) and an 8-byte salt.");
        var (key, iv) = EvpBytesToKey(Encoding.UTF8.GetBytes(passphrase), data[8..16]);
        try { return AesDecrypt(AesMode.Cbc, key, data[16..], iv); }
        catch (CryptographicException ex) { throw new CryptographicException("Wrong passphrase or damaged data.", ex); }
    }

    /// <summary>OpenSSL's EVP_BytesToKey with MD5 and one iteration (what OpenSSL and CryptoJS use for passphrases).</summary>
    public static (byte[] Key, byte[] Iv) EvpBytesToKey(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, int keyLength = 32, int ivLength = 16)
    {
        var output = new byte[keyLength + ivLength];
        var buf = new byte[16 + password.Length + salt.Length]; // D(i-1) | password | salt
        for (int done = 0, prev = 0; done < output.Length; prev = 16)
        {
            password.CopyTo(buf.AsSpan(prev));
            salt.CopyTo(buf.AsSpan(prev + password.Length));
            var d = MD5.HashData(buf.AsSpan(0, prev + password.Length + salt.Length));
            d.CopyTo(buf, 0);
            var n = Math.Min(d.Length, output.Length - done);
            d.AsSpan(0, n).CopyTo(output.AsSpan(done));
            done += n;
        }
        return (output[..keyLength], output[keyLength..]);
    }

    public static byte[] Pbkdf2(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, int iterations, int length, DigestKind hash = DigestKind.Sha256)
    {
        if (hash == DigestKind.Md5) throw new ArgumentException("PBKDF2 supports SHA-1, SHA-2 and SHA-3 hashes, not MD5.");
        // Bounded because the work can't be interrupted (a script's time limit doesn't apply inside this call).
        if (iterations is < 1 or > MaxPbkdf2Iterations || length is < 1 or > 4096)
            throw new ArgumentException($"PBKDF2 takes 1 to {MaxPbkdf2Iterations:N0} iterations and 1 to 4096 output bytes.");
        return Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, Digests.Name(hash), length);
    }

    static byte[] Sealed(ReadOnlySpan<byte> nonce, int length, out Span<byte> n, out Span<byte> ct, out Span<byte> tag)
    {
        var output = new byte[NonceSize + length + TagSize];
        n = output.AsSpan(0, NonceSize);
        ct = output.AsSpan(NonceSize, length);
        tag = output.AsSpan(NonceSize + length);
        if (nonce.IsEmpty) RandomNumberGenerator.Fill(n);
        else if (nonce.Length != NonceSize) throw new ArgumentException("The nonce must be 12 bytes.");
        else nonce.CopyTo(n);
        return output;
    }

    static byte[] Open(ReadOnlySpan<byte> data, string name) => data.Length >= NonceSize + TagSize
        ? new byte[data.Length - NonceSize - TagSize]
        : throw new CryptographicException($"Too short: {name} data is nonce (12 bytes) | ciphertext | tag (16 bytes).");

    static ChaCha20Poly1305 NewChaCha(ReadOnlySpan<byte> key) => ChaCha20Poly1305.IsSupported
        ? new ChaCha20Poly1305(key)
        : throw new PlatformNotSupportedException("ChaCha20-Poly1305 isn't available on this system.");

    static Aes NewAes(ReadOnlySpan<byte> key)
    {
        if (key.Length is not (16 or 24 or 32)) throw new ArgumentException($"An AES key must be 16, 24 or 32 bytes (got {key.Length}).");
        var aes = Aes.Create();
        aes.Key = key.ToArray();
        return aes;
    }

    static ReadOnlySpan<byte> CheckIv(ReadOnlySpan<byte> iv) =>
        iv.Length == Block ? iv : throw new ArgumentException($"The IV must be 16 bytes (got {iv.Length}).");

    // NOTE: increments the whole 128-bit counter (NIST SP 800-38A, OpenSSL); CryptoJS wraps only the last 32 bits, which differs only
    // when that word overflows within one message.
    static byte[] Ctr(Aes aes, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> data)
    {
        var blocks = (data.Length + Block - 1) / Block;
        var counters = new byte[blocks * Block];
        Span<byte> c = stackalloc byte[Block];
        iv.CopyTo(c);
        for (var b = 0; b < blocks; b++)
        {
            c.CopyTo(counters.AsSpan(b * Block));
            for (var i = Block - 1; i >= 0 && ++c[i] == 0; i--) { }
        }
        var stream = aes.EncryptEcb(counters, PaddingMode.None);
        var output = data.ToArray();
        for (var i = 0; i < output.Length; i++) output[i] ^= stream[i];
        return output;
    }

    static byte[] Pad(ReadOnlySpan<byte> data)
    {
        var n = Block - data.Length % Block;
        var padded = new byte[data.Length + n];
        data.CopyTo(padded);
        padded.AsSpan(data.Length).Fill((byte)n);
        return padded;
    }

    static byte[] Unpad(byte[] data)
    {
        var n = data.Length == 0 ? 0 : data[^1];
        if (n is < 1 or > Block || n > data.Length || data.AsSpan(data.Length - n).ContainsAnyExcept((byte)n))
            throw new CryptographicException("Padding is invalid and cannot be removed.");
        return data[..^n];
    }
}
