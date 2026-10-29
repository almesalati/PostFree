using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PostFree.Core.Tools;

/// <summary>Random identifiers and secrets, all from <see cref="RandomNumberGenerator"/>.</summary>
public static class Ids
{
    const string Crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public const string NanoIdAlphabet = "_-0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
    const string Lower = "abcdefghijklmnopqrstuvwxyz", Upper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ", Digits = "0123456789", Symbols = "!@#$%^&*()-_=+[]{};:,.<>?/~";

    public static string UuidV4() => Guid.NewGuid().ToString();

    /// <summary>Time-ordered (RFC 9562).</summary>
    public static string UuidV7() => Guid.CreateVersion7().ToString();

    /// <summary>26 Crockford Base32 characters: 48-bit millisecond time, then 80 random bits.</summary>
    public static string Ulid(DateTimeOffset? time = null)
    {
        Span<byte> b = stackalloc byte[16];
        RandomNumberGenerator.Fill(b[6..]);
        var ms = (ulong)(time ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
        for (var i = 5; i >= 0; i--, ms >>= 8) b[i] = (byte)ms;
        var v = BinaryPrimitives.ReadUInt128BigEndian(b);
        Span<char> c = stackalloc char[26];
        for (var i = 25; i >= 0; i--, v >>= 5) c[i] = Crockford[(int)(v & 31)];
        return new string(c);
    }

    public static string NanoId(int size = 21, string alphabet = NanoIdAlphabet)
    {
        if (size < 1 || alphabet.Length == 0) throw new ArgumentException("A NanoID needs a size of at least 1 and a non-empty alphabet.");
        return RandomNumberGenerator.GetString(alphabet, size);
    }

    public static string RandomBytes(int count, ByteFormat format = ByteFormat.Hex)
    {
        if (count is < 1 or > 1024 * 1024) throw new ArgumentException("Byte count must be between 1 and 1048576.");
        return Bytes.Format(RandomNumberGenerator.GetBytes(count), format);
    }

    /// <summary>At least one character of each chosen class.</summary>
    public static string Password(int length = 20, bool lower = true, bool upper = true, bool digits = true, bool symbols = true)
    {
        string[] classes = [.. new[] { (lower, Lower), (upper, Upper), (digits, Digits), (symbols, Symbols) }.Where(c => c.Item1).Select(c => c.Item2)];
        if (classes.Length == 0) throw new ArgumentException("Choose at least one character class.");
        if (length < classes.Length || length > 4096) throw new ArgumentException($"Length must be between {classes.Length} and 4096.");
        var chars = RandomNumberGenerator.GetString(string.Concat(classes), length).ToCharArray();
        for (var i = 0; i < classes.Length; i++) chars[i] = classes[i][RandomNumberGenerator.GetInt32(classes[i].Length)];
        RandomNumberGenerator.Shuffle(chars.AsSpan());
        return new string(chars);
    }
}
