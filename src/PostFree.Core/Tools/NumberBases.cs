using System.Globalization;
using System.Numerics;
using System.Text;

namespace PostFree.Core.Tools;

/// <summary>
/// Integer radix conversion over <see cref="BigInteger"/>. Radix 2–36 uses 0-9a-z (case-insensitive, as JavaScript's
/// <c>toString(radix)</c>), 37–62 uses 0-9A-Za-z, and 64 the RFC 4648 base64 alphabet (A = 0) as digits.
/// </summary>
internal static class NumberBases
{
    const string Lower = "0123456789abcdefghijklmnopqrstuvwxyz";
    const string Mixed = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
    const string Base64 = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

    // NOTE: digit-by-digit conversion is quadratic in the number's length; inputs are capped at 4096 digits. Use
    // divide-and-conquer (split by radix^k) if huge numbers ever matter.
    public const int MaxDigits = 4096;

    static string Alphabet(int radix) => radix switch
    {
        64 => Base64,
        <= 36 => Lower,
        _ => Mixed,
    };

    public static bool ValidRadix(int radix) => radix is >= 2 and <= 62 or 64;

    /// <summary>
    /// Parses <paramref name="text"/> in <paramref name="radix"/>, or with radix 0 by prefix (0x, 0b, 0o, else decimal).
    /// Spaces and underscores between digits are ignored; a leading minus is allowed.
    /// </summary>
    public static BigInteger Parse(string text, int radix)
    {
        var s = new StringBuilder(text.Length);
        foreach (var c in text.Trim())
            if (!char.IsWhiteSpace(c) && c != '_') s.Append(c);
        var digits = s.ToString();
        var negative = digits.StartsWith('-');
        if (negative || digits.StartsWith('+')) digits = digits[1..];
        if (radix is 0 or 2 or 8 or 16 && digits.Length > 2 && digits[0] == '0' && char.ToLowerInvariant(digits[1]) is 'x' or 'b' or 'o')
        {
            var prefixed = char.ToLowerInvariant(digits[1]) switch { 'x' => 16, 'b' => 2, _ => 8 };
            if (radix == 0 || radix == prefixed) { radix = prefixed; digits = digits[2..]; }
        }
        if (radix == 0) radix = 10;
        if (digits.Length == 0) throw new FormatException("No digits.");
        if (digits.Length > MaxDigits) throw new FormatException($"More than {MaxDigits} digits.");
        if (radix == 10)
            return BigInteger.Parse((negative ? "-" : "") + digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var alphabet = Alphabet(radix);
        var ignoreCase = radix <= 36;
        BigInteger value = BigInteger.Zero;
        foreach (var c in digits)
        {
            var d = alphabet.IndexOf(ignoreCase ? char.ToLowerInvariant(c) : c, StringComparison.Ordinal);
            if (d < 0 || d >= radix) throw new FormatException($"'{c}' is not a base-{radix} digit.");
            value = value * radix + d;
        }
        return negative ? -value : value;
    }

    /// <summary><paramref name="value"/> in <paramref name="radix"/>, left-padded with zero digits to <paramref name="minDigits"/>.</summary>
    public static string Format(BigInteger value, int radix, int minDigits = 1)
    {
        if (radix == 10 && minDigits <= 1) return value.ToString(CultureInfo.InvariantCulture);
        var negative = value.Sign < 0;
        var v = BigInteger.Abs(value);
        var alphabet = Alphabet(radix);
        var chars = new List<char>();
        while (!v.IsZero)
        {
            v = BigInteger.DivRem(v, radix, out var rem);
            chars.Add(alphabet[(int)rem]);
        }
        while (chars.Count < minDigits) chars.Add(alphabet[0]);
        if (negative) chars.Add('-');
        chars.Reverse();
        return new string([.. chars]);
    }

    /// <summary>Digits needed for <paramref name="bits"/> bits in a power-of-two radix (2, 8, 16, 32, 64); 1 otherwise.</summary>
    public static int PadFor(int radix, int bits) => radix switch
    {
        2 => bits,
        8 => (bits + 2) / 3,
        16 => bits / 4,
        32 => (bits + 4) / 5,
        64 => (bits + 5) / 6,
        _ => 1,
    };
}
