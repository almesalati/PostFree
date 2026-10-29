using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace PostFree.Core.Tools;

/// <summary>
/// Password hashes in their usual string formats: bcrypt (<c>$2a$/$2b$/$2y$</c>), scrypt (PHC <c>$scrypt$ln=…,r=…,p=…$salt$hash</c>
/// as passlib writes it, and <c>$s0$</c> as the lambdaworks library does), Argon2 (PHC <c>$argon2id$v=19$m=…,t=…,p=…$salt$hash</c>,
/// also argon2i/argon2d) and PBKDF2 (<c>$pbkdf2-sha256$i=…$salt$hash</c>, PHC-style; <c>-sha512</c> too; passlib's bare iteration
/// count accepted). Salts and hashes are base64 without padding (passlib's <c>.</c> for <c>+</c> accepted). Costs are capped so a
/// typo can't hang the app for minutes.
/// </summary>
public static class PasswordHashing
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    public const int MaxBcryptCost = 16, MaxArgon2MemoryKiB = 1024 * 1024, MaxIterations = 10_000_000, MaxScryptP = 16;
    /// <summary>scrypt needs 128·N·r bytes: 2^23 is 1 GiB.</summary>
    public const long MaxScryptNr = 1L << 23;

    public static string Bcrypt(string password, int cost)
    {
        if (cost is < 4 or > MaxBcryptCost) throw new ArgumentException($"bcrypt cost must be 4 to {MaxBcryptCost}.");
        return BCrypt.Net.BCrypt.HashPassword(password, BCrypt.Net.BCrypt.GenerateSalt(cost, 'b'));
    }

    public static string Scrypt(string password, int n, int r, int p, byte[]? salt = null)
    {
        salt ??= RandomNumberGenerator.GetBytes(16);
        var hash = ScryptRaw(Encoding.UTF8.GetBytes(password), salt, n, r, p, 32);
        return $"$scrypt$ln={BitOperations.Log2((uint)n)},r={r},p={p}${B64(salt)}${B64(hash)}";
    }

    public static string Argon2id(string password, int memoryKiB, int iterations, int parallelism, byte[]? salt = null)
    {
        salt ??= RandomNumberGenerator.GetBytes(16);
        var hash = Argon2("argon2id", Encoding.UTF8.GetBytes(password), salt, memoryKiB, iterations, parallelism, 32);
        return $"$argon2id$v=19$m={memoryKiB},t={iterations},p={parallelism}${B64(salt)}${B64(hash)}";
    }

    public static string Pbkdf2(string password, int iterations, byte[]? salt = null)
    {
        CheckIterations(iterations);
        salt ??= RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
        return $"$pbkdf2-sha256$i={iterations}${B64(salt)}${B64(hash)}";
    }

    /// <summary>Checks <paramref name="password"/> against a stored hash; <paramref name="format"/> names what was detected.</summary>
    public static bool Verify(string password, string stored, out string format)
    {
        stored = stored.Trim();
        var parts = stored.Split('$');
        var id = parts.Length > 1 ? parts[1] : "";
        switch (id)
        {
            case "2a" or "2b" or "2y" or "2x":
                format = "bcrypt $" + id + "$";
                if (parts.Length < 4 || !int.TryParse(parts[2], NumberStyles.None, Inv, out var cost)) throw new FormatException("Malformed bcrypt hash.");
                if (cost > MaxBcryptCost) throw new ArgumentException($"bcrypt cost {cost} is over the cap of {MaxBcryptCost}.");
                try { return BCrypt.Net.BCrypt.Verify(password, stored); }
                catch (BCrypt.Net.SaltParseException e) { throw new FormatException(e.Message, e); }
            case "scrypt" when parts.Length == 5:
            {
                format = "scrypt (PHC)";
                var ps = Params(parts[2]);
                var n = 1L << Get(ps, "ln");
                return Check(ScryptRaw(Encoding.UTF8.GetBytes(password), Unb64(parts[3]), (int)Math.Min(n, int.MaxValue), Get(ps, "r"), Get(ps, "p"), Unb64(parts[4]).Length), parts[4]);
            }
            case "s0" when parts.Length == 5:
            {
                format = "scrypt ($s0$)";
                var v = int.Parse(parts[2], NumberStyles.HexNumber, Inv);
                return Check(ScryptRaw(Encoding.UTF8.GetBytes(password), Unb64(parts[3]), 1 << ((v >> 16) & 0x1f), (v >> 8) & 0xff, v & 0xff, Unb64(parts[4]).Length), parts[4]);
            }
            case "argon2id" or "argon2i" or "argon2d" when parts.Length == 6:
            {
                format = id + " (PHC)";
                if (parts[2] != "v=19") throw new NotSupportedException($"Argon2 version '{parts[2]}' is not supported (v=19 only).");
                var ps = Params(parts[3]);
                return Check(Argon2(id, Encoding.UTF8.GetBytes(password), Unb64(parts[4]), Get(ps, "m"), Get(ps, "t"), Get(ps, "p"), Unb64(parts[5]).Length), parts[5]);
            }
            case "pbkdf2-sha256" or "pbkdf2-sha512" when parts.Length == 5:
            {
                format = id;
                var iterations = parts[2].StartsWith("i=", StringComparison.Ordinal) ? Get(Params(parts[2]), "i") : int.Parse(parts[2], NumberStyles.None, Inv);
                CheckIterations(iterations);
                var expected = Unb64(parts[4]);
                var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), Unb64(parts[3]), iterations,
                    id == "pbkdf2-sha256" ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA512, expected.Length);
                return CryptographicOperations.FixedTimeEquals(hash, expected);
            }
            default:
                format = "";
                throw new FormatException("Unrecognized hash format. Expected $2a$/$2b$/$2y$ (bcrypt), $scrypt$ or $s0$ (scrypt), $argon2id$/$argon2i$/$argon2d$ or $pbkdf2-sha256$/$pbkdf2-sha512$.");
        }
    }

    /// <summary>The password-hash tool: hashes the input, or with "Verify against" set, checks it.</summary>
    internal static ToolResult Tool(string password, ToolArgs a)
    {
        var stored = a["verify"].Trim();
        if (stored.Length > 0)
        {
            var ok = Verify(password, stored, out var format);
            return new(ok ? "Match: the password matches the hash." : "No match.",
                [new("Result", ok ? "Match" : "No match"), new("Format", format)]);
        }
        var algorithm = a.Get("algorithm", "bcrypt");
        var hash = algorithm switch
        {
            "scrypt" => Scrypt(password, a.Int("scryptN", 32768), a.Int("scryptR", 8), a.Int("scryptP", 1)),
            "Argon2id" => Argon2id(password, a.Int("argonMemory", 19456), a.Int("argonIterations", 2), a.Int("argonParallelism", 1)),
            "PBKDF2-SHA256" => Pbkdf2(password, a.Int("pbkdf2Iterations", 600_000)),
            _ => Bcrypt(password, a.Int("bcryptCost", 12)),
        };
        List<KeyValuePair<string, string>> fields = [new("Algorithm", algorithm)];
        if (algorithm == "bcrypt" && Encoding.UTF8.GetByteCount(password) > 72) fields.Add(new("Note", "bcrypt uses only the first 72 bytes of the password."));
        return new(hash, fields);
    }

    static bool Check(byte[] hash, string expected) => CryptographicOperations.FixedTimeEquals(hash, Unb64(expected));

    static void CheckIterations(int iterations)
    {
        if (iterations is < 1 or > MaxIterations) throw new ArgumentException($"Iterations must be 1 to {MaxIterations:N0}.");
    }

    static Dictionary<string, int> Params(string text) =>
        text.Split(',').Select(kv => kv.Split('=', 2)).ToDictionary(kv => kv[0], kv => kv.Length == 2 ? int.Parse(kv[1], NumberStyles.None, Inv) : throw new FormatException($"Malformed parameter '{kv[0]}'."));

    static int Get(Dictionary<string, int> ps, string key) => ps.TryGetValue(key, out var v) ? v : throw new FormatException($"Missing parameter '{key}'.");

    static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=');

    static byte[] Unb64(string s)
    {
        s = s.Replace('.', '+').TrimEnd('=');
        return Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4));
    }

    static byte[] Argon2(string type, byte[] password, byte[] salt, int memoryKiB, int iterations, int parallelism, int length)
    {
        if (parallelism is < 1 or > 64) throw new ArgumentException("Argon2 parallelism must be 1 to 64.");
        if (memoryKiB < 8 * parallelism || memoryKiB > MaxArgon2MemoryKiB) throw new ArgumentException($"Argon2 memory must be {8 * parallelism} to {MaxArgon2MemoryKiB} KiB (1 GiB).");
        if (iterations is < 1 or > 1000) throw new ArgumentException("Argon2 iterations must be 1 to 1000.");
        if (salt.Length < 8 || length < 4) throw new ArgumentException("Argon2 needs a salt of 8+ bytes and a hash of 4+ bytes.");
        using Konscious.Security.Cryptography.Argon2 argon = type switch
        {
            "argon2id" => new Konscious.Security.Cryptography.Argon2id(password),
            "argon2i" => new Argon2i(password),
            _ => new Argon2d(password),
        };
        argon.Salt = salt;
        argon.MemorySize = memoryKiB;
        argon.Iterations = iterations;
        argon.DegreeOfParallelism = parallelism;
        return argon.GetBytes(length);
    }

    /// <summary>RFC 7914 scrypt: PBKDF2-HMAC-SHA256, then ROMix (BlockMix of Salsa20/8) over each of the p blocks, then PBKDF2 again.</summary>
    // NOTE: single-threaded over p (capped at 16) and not cancellable; costs are capped instead. Parallelize p if it matters.
    public static byte[] ScryptRaw(byte[] password, byte[] salt, int n, int r, int p, int length)
    {
        if (n < 2 || !BitOperations.IsPow2(n)) throw new ArgumentException("scrypt N must be a power of 2 above 1.");
        if (r < 1 || p < 1 || p > MaxScryptP) throw new ArgumentException($"scrypt r must be 1+ and p 1 to {MaxScryptP}.");
        if ((long)n * r > MaxScryptNr) throw new ArgumentException($"scrypt N·r must be at most 2^23 (1 GiB of memory); got {(long)n * r:N0}.");
        if (length is < 1 or > 1024) throw new ArgumentException("scrypt hash length must be 1 to 1024 bytes.");
        var blockBytes = 128 * r;
        var b = Rfc2898DeriveBytes.Pbkdf2(password, salt, 1, HashAlgorithmName.SHA256, p * blockBytes);
        var words = 32 * r;
        var v = new uint[(long)words * n];
        var x = new uint[words];
        var y = new uint[words];
        for (var i = 0; i < p; i++)
        {
            var block = b.AsSpan(i * blockBytes, blockBytes);
            for (var k = 0; k < words; k++) x[k] = BinaryPrimitives.ReadUInt32LittleEndian(block[(k * 4)..]);
            for (var k = 0; k < n; k++)
            {
                x.CopyTo(v.AsSpan(k * words, words));
                BlockMix(x, y, r);
            }
            for (var k = 0; k < n; k++)
            {
                var j = (int)(x[(2 * r - 1) * 16] & (uint)(n - 1));
                var vj = v.AsSpan(j * words, words);
                for (var w = 0; w < words; w++) x[w] ^= vj[w];
                BlockMix(x, y, r);
            }
            for (var k = 0; k < words; k++) BinaryPrimitives.WriteUInt32LittleEndian(block[(k * 4)..], x[k]);
        }
        return Rfc2898DeriveBytes.Pbkdf2(password, b, 1, HashAlgorithmName.SHA256, length);
    }

    /// <summary>scryptBlockMix: B (2r 64-byte blocks) → Y0, Y2, …, Y1, Y3, … in place; <paramref name="y"/> is scratch.</summary>
    static void BlockMix(uint[] b, uint[] y, int r)
    {
        Span<uint> t = stackalloc uint[16];
        b.AsSpan((2 * r - 1) * 16, 16).CopyTo(t);
        for (var i = 0; i < 2 * r; i++)
        {
            var bi = b.AsSpan(i * 16, 16);
            for (var w = 0; w < 16; w++) t[w] ^= bi[w];
            Salsa208(t);
            t.CopyTo(y.AsSpan((i / 2 + (i % 2) * r) * 16, 16));
        }
        y.AsSpan().CopyTo(b);
    }

    static void Salsa208(Span<uint> b)
    {
        Span<uint> x = stackalloc uint[16];
        b.CopyTo(x);
        for (var i = 0; i < 8; i += 2)
        {
            x[4] ^= BitOperations.RotateLeft(x[0] + x[12], 7); x[8] ^= BitOperations.RotateLeft(x[4] + x[0], 9);
            x[12] ^= BitOperations.RotateLeft(x[8] + x[4], 13); x[0] ^= BitOperations.RotateLeft(x[12] + x[8], 18);
            x[9] ^= BitOperations.RotateLeft(x[5] + x[1], 7); x[13] ^= BitOperations.RotateLeft(x[9] + x[5], 9);
            x[1] ^= BitOperations.RotateLeft(x[13] + x[9], 13); x[5] ^= BitOperations.RotateLeft(x[1] + x[13], 18);
            x[14] ^= BitOperations.RotateLeft(x[10] + x[6], 7); x[2] ^= BitOperations.RotateLeft(x[14] + x[10], 9);
            x[6] ^= BitOperations.RotateLeft(x[2] + x[14], 13); x[10] ^= BitOperations.RotateLeft(x[6] + x[2], 18);
            x[3] ^= BitOperations.RotateLeft(x[15] + x[11], 7); x[7] ^= BitOperations.RotateLeft(x[3] + x[15], 9);
            x[11] ^= BitOperations.RotateLeft(x[7] + x[3], 13); x[15] ^= BitOperations.RotateLeft(x[11] + x[7], 18);
            x[1] ^= BitOperations.RotateLeft(x[0] + x[3], 7); x[2] ^= BitOperations.RotateLeft(x[1] + x[0], 9);
            x[3] ^= BitOperations.RotateLeft(x[2] + x[1], 13); x[0] ^= BitOperations.RotateLeft(x[3] + x[2], 18);
            x[6] ^= BitOperations.RotateLeft(x[5] + x[4], 7); x[7] ^= BitOperations.RotateLeft(x[6] + x[5], 9);
            x[4] ^= BitOperations.RotateLeft(x[7] + x[6], 13); x[5] ^= BitOperations.RotateLeft(x[4] + x[7], 18);
            x[11] ^= BitOperations.RotateLeft(x[10] + x[9], 7); x[8] ^= BitOperations.RotateLeft(x[11] + x[10], 9);
            x[9] ^= BitOperations.RotateLeft(x[8] + x[11], 13); x[10] ^= BitOperations.RotateLeft(x[9] + x[8], 18);
            x[12] ^= BitOperations.RotateLeft(x[15] + x[14], 7); x[13] ^= BitOperations.RotateLeft(x[12] + x[15], 9);
            x[14] ^= BitOperations.RotateLeft(x[13] + x[12], 13); x[15] ^= BitOperations.RotateLeft(x[14] + x[13], 18);
        }
        for (var i = 0; i < 16; i++) b[i] += x[i];
    }
}
