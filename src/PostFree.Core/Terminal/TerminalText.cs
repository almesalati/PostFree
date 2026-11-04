using System.Globalization;
using System.Text.RegularExpressions;

namespace PostFree.Core.Terminal;

/// <summary>Cell widths (wcwidth-style), the DEC line-drawing set, and URL detection in a line of terminal text.</summary>
public static partial class TerminalText
{
    /// <summary>
    /// 0 for combining marks and zero-width characters, 2 for East Asian wide and emoji presentation characters, else 1.
    /// </summary>
    // NOTE: the wide ranges are a compact approximation of Unicode 15's East Asian Width (W/F) and emoji presentation, not
    // generated tables; an odd symbol may take one cell where xterm takes two. Generate the tables from the UCD if that shows.
    public static int Width(int cp)
    {
        if (cp < 0x300) return 1;
        if (cp is 0x200B or 0x200C or 0x200D or 0x2060 or 0xFEFF || cp is >= 0xFE00 and <= 0xFE0F || cp is >= 0xE0100 and <= 0xE01EF) return 0;
        if (cp is >= 0x1160 and <= 0x11FF) return 0; // Hangul medial vowels and final consonants join the syllable
        var category = CharUnicodeInfo.GetUnicodeCategory(cp);
        if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format) return 0;
        return IsWide(cp) ? 2 : 1;
    }

    static readonly (int From, int To)[] WideRanges =
    [
        (0x1100, 0x115F), (0x231A, 0x231B), (0x2329, 0x232A), (0x23E9, 0x23EC), (0x23F0, 0x23F0), (0x23F3, 0x23F3),
        (0x25FD, 0x25FE), (0x2614, 0x2615), (0x2648, 0x2653), (0x267F, 0x267F), (0x2693, 0x2693), (0x26A1, 0x26A1),
        (0x26AA, 0x26AB), (0x26BD, 0x26BE), (0x26C4, 0x26C5), (0x26CE, 0x26CE), (0x26D4, 0x26D4), (0x26EA, 0x26EA),
        (0x26F2, 0x26F3), (0x26F5, 0x26F5), (0x26FA, 0x26FA), (0x26FD, 0x26FD), (0x2705, 0x2705), (0x270A, 0x270B),
        (0x2728, 0x2728), (0x274C, 0x274C), (0x274E, 0x274E), (0x2753, 0x2755), (0x2757, 0x2757), (0x2795, 0x2797),
        (0x27B0, 0x27B0), (0x27BF, 0x27BF), (0x2B1B, 0x2B1C), (0x2B50, 0x2B50), (0x2B55, 0x2B55), (0x2E80, 0x303E),
        (0x3041, 0x33FF), (0x3400, 0x4DBF), (0x4E00, 0x9FFF), (0xA000, 0xA4CF), (0xA960, 0xA97F), (0xAC00, 0xD7A3),
        (0xF900, 0xFAFF), (0xFE10, 0xFE19), (0xFE30, 0xFE6F), (0xFF00, 0xFF60), (0xFFE0, 0xFFE6), (0x16FE0, 0x16FE4),
        (0x17000, 0x18AFF), (0x1B000, 0x1B2FF), (0x1F004, 0x1F004), (0x1F0CF, 0x1F0CF), (0x1F18E, 0x1F18E),
        (0x1F191, 0x1F19A), (0x1F200, 0x1F251), (0x1F300, 0x1F64F), (0x1F680, 0x1F6FF), (0x1F7E0, 0x1F7EB),
        (0x1F90C, 0x1F9FF), (0x1FA70, 0x1FAFF), (0x20000, 0x2FFFD), (0x30000, 0x3FFFD),
    ];

    static bool IsWide(int cp)
    {
        if (cp < 0x1100) return false;
        int lo = 0, hi = WideRanges.Length - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >> 1;
            var (from, to) = WideRanges[mid];
            if (cp < from) hi = mid - 1;
            else if (cp > to) lo = mid + 1;
            else return true;
        }
        return false;
    }

    /// <summary>DEC special graphics (ESC ( 0) for 0x5F..0x7E: the line-drawing characters of curses borders.</summary>
    internal static readonly int[] DecGraphics =
    [
        0x00A0, 0x25C6, 0x2592, 0x2409, 0x240C, 0x240D, 0x240A, 0x00B0, 0x00B1, 0x2424, 0x240B, 0x2518, 0x2510, 0x250C, 0x2514, 0x253C,
        0x23BA, 0x23BB, 0x2500, 0x23BC, 0x23BD, 0x251C, 0x2524, 0x2534, 0x252C, 0x2502, 0x2264, 0x2265, 0x03C0, 0x2260, 0x00A3, 0x00B7,
    ];

    [GeneratedRegex("""(?:https?|ftp|file)://[^\s<>"'`]+""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();

    /// <summary>The URL in <paramref name="line"/> covering index <paramref name="index"/> (start, length), trailing punctuation left out.</summary>
    public static (int Start, int Length)? UrlAt(string line, int index)
    {
        foreach (Match m in UrlPattern().Matches(line))
        {
            var length = m.Length;
            while (length > 0 && line[m.Index + length - 1] is '.' or ',' or ';' or ':' or '!' or '?' or ')' or ']' or '}' or '\'' or '"' &&
                   !(line[m.Index + length - 1] == ')' && Balanced(line.AsSpan(m.Index, length))))
                length--;
            if (index >= m.Index && index < m.Index + length) return (m.Index, length);
        }
        return null;

        // "https://en.wikipedia.org/wiki/Foo_(bar)" keeps its closing parenthesis.
        static bool Balanced(ReadOnlySpan<char> s) => s.Count('(') >= s.Count(')');
    }
}
