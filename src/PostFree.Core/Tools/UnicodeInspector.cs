using System.Buffers;
using System.Globalization;
using System.Text;

namespace PostFree.Core.Tools;

/// <summary>
/// Code point names, categories and encodings, and invisible-character stripping. Names come from a compact table (ASCII,
/// Latin letters with accents by decomposition, the invisible and common punctuation characters, algorithmic ranges);
/// anything else gets its block name.
/// </summary>
internal static class UnicodeInspector
{
    /// <summary>Zero-width, bidi control, BOM and other invisible format characters, with their names.</summary>
    static readonly Dictionary<int, string> Invisible = new()
    {
        [0x00AD] = "SOFT HYPHEN", [0x034F] = "COMBINING GRAPHEME JOINER", [0x061C] = "ARABIC LETTER MARK",
        [0x115F] = "HANGUL CHOSEONG FILLER", [0x1160] = "HANGUL JUNGSEONG FILLER", [0x180E] = "MONGOLIAN VOWEL SEPARATOR",
        [0x200B] = "ZERO WIDTH SPACE", [0x200C] = "ZERO WIDTH NON-JOINER", [0x200D] = "ZERO WIDTH JOINER",
        [0x200E] = "LEFT-TO-RIGHT MARK", [0x200F] = "RIGHT-TO-LEFT MARK",
        [0x202A] = "LEFT-TO-RIGHT EMBEDDING", [0x202B] = "RIGHT-TO-LEFT EMBEDDING", [0x202C] = "POP DIRECTIONAL FORMATTING",
        [0x202D] = "LEFT-TO-RIGHT OVERRIDE", [0x202E] = "RIGHT-TO-LEFT OVERRIDE",
        [0x2060] = "WORD JOINER", [0x2061] = "FUNCTION APPLICATION", [0x2062] = "INVISIBLE TIMES",
        [0x2063] = "INVISIBLE SEPARATOR", [0x2064] = "INVISIBLE PLUS",
        [0x2066] = "LEFT-TO-RIGHT ISOLATE", [0x2067] = "RIGHT-TO-LEFT ISOLATE", [0x2068] = "FIRST STRONG ISOLATE",
        [0x2069] = "POP DIRECTIONAL ISOLATE", [0x3164] = "HANGUL FILLER", [0xFEFF] = "ZERO WIDTH NO-BREAK SPACE (BOM)",
        [0xFFA0] = "HALFWIDTH HANGUL FILLER",
    };

    /// <summary>Every UTF-16 unit that starts an invisible character; tag characters (U+E0000–E007F) all start with D B40.</summary>
    static readonly SearchValues<char> InvisibleStarts = SearchValues.Create([.. Invisible.Keys.Select(k => (char)k), '\uDB40']);

    static readonly Dictionary<int, string> Named = new()
    {
        [0x00] = "NULL", [0x07] = "BELL", [0x08] = "BACKSPACE", [0x09] = "CHARACTER TABULATION", [0x0A] = "LINE FEED (LF)",
        [0x0B] = "LINE TABULATION", [0x0C] = "FORM FEED (FF)", [0x0D] = "CARRIAGE RETURN (CR)", [0x1B] = "ESCAPE", [0x7F] = "DELETE",
        [0xA0] = "NO-BREAK SPACE", [0xA9] = "COPYRIGHT SIGN", [0xAE] = "REGISTERED SIGN", [0xB0] = "DEGREE SIGN", [0xB7] = "MIDDLE DOT",
        [0xD7] = "MULTIPLICATION SIGN", [0xF7] = "DIVISION SIGN", [0xDF] = "LATIN SMALL LETTER SHARP S",
        [0x2002] = "EN SPACE", [0x2003] = "EM SPACE", [0x2009] = "THIN SPACE", [0x200A] = "HAIR SPACE", [0x202F] = "NARROW NO-BREAK SPACE",
        [0x2010] = "HYPHEN", [0x2011] = "NON-BREAKING HYPHEN", [0x2013] = "EN DASH", [0x2014] = "EM DASH",
        [0x2018] = "LEFT SINGLE QUOTATION MARK", [0x2019] = "RIGHT SINGLE QUOTATION MARK",
        [0x201C] = "LEFT DOUBLE QUOTATION MARK", [0x201D] = "RIGHT DOUBLE QUOTATION MARK", [0x2022] = "BULLET",
        [0x2026] = "HORIZONTAL ELLIPSIS", [0x2028] = "LINE SEPARATOR", [0x2029] = "PARAGRAPH SEPARATOR", [0x20AC] = "EURO SIGN",
        [0x2122] = "TRADE MARK SIGN", [0x2192] = "RIGHTWARDS ARROW", [0x2713] = "CHECK MARK", [0x2764] = "HEAVY BLACK HEART",
        [0x3000] = "IDEOGRAPHIC SPACE", [0xFFFD] = "REPLACEMENT CHARACTER", [0x20E3] = "COMBINING ENCLOSING KEYCAP",
        [0x1F600] = "GRINNING FACE", [0x1F602] = "FACE WITH TEARS OF JOY", [0x1F44D] = "THUMBS UP SIGN", [0x1F525] = "FIRE",
        [0x1F468] = "MAN", [0x1F469] = "WOMAN", [0x1F466] = "BOY", [0x1F467] = "GIRL", [0x1F3F3] = "WAVING WHITE FLAG",
        [0x1F308] = "RAINBOW", [0x1F680] = "ROCKET",
    };

    // U+0020..U+007E punctuation and symbols, in code point order (letters and digits are named algorithmically).
    static readonly string[] AsciiPunctuation =
    [
        "SPACE", "EXCLAMATION MARK", "QUOTATION MARK", "NUMBER SIGN", "DOLLAR SIGN", "PERCENT SIGN", "AMPERSAND", "APOSTROPHE",
        "LEFT PARENTHESIS", "RIGHT PARENTHESIS", "ASTERISK", "PLUS SIGN", "COMMA", "HYPHEN-MINUS", "FULL STOP", "SOLIDUS",
    ];
    static readonly string[] AsciiPunctuation2 = ["COLON", "SEMICOLON", "LESS-THAN SIGN", "EQUALS SIGN", "GREATER-THAN SIGN", "QUESTION MARK", "COMMERCIAL AT"];
    static readonly string[] AsciiPunctuation3 = ["LEFT SQUARE BRACKET", "REVERSE SOLIDUS", "RIGHT SQUARE BRACKET", "CIRCUMFLEX ACCENT", "LOW LINE", "GRAVE ACCENT"];
    static readonly string[] AsciiPunctuation4 = ["LEFT CURLY BRACKET", "VERTICAL LINE", "RIGHT CURLY BRACKET", "TILDE"];
    static readonly string[] Digits = ["ZERO", "ONE", "TWO", "THREE", "FOUR", "FIVE", "SIX", "SEVEN", "EIGHT", "NINE"];

    /// <summary>Combining marks, for "LATIN SMALL LETTER E WITH ACUTE" from é's decomposition.</summary>
    static readonly Dictionary<int, string> Marks = new()
    {
        [0x0300] = "GRAVE", [0x0301] = "ACUTE", [0x0302] = "CIRCUMFLEX", [0x0303] = "TILDE", [0x0304] = "MACRON", [0x0306] = "BREVE",
        [0x0307] = "DOT ABOVE", [0x0308] = "DIAERESIS", [0x030A] = "RING ABOVE", [0x030B] = "DOUBLE ACUTE", [0x030C] = "CARON",
        [0x0323] = "DOT BELOW", [0x0327] = "CEDILLA", [0x0328] = "OGONEK",
    };

    static readonly (int Start, int End, string Name)[] Blocks =
    [
        (0x0000, 0x007F, "Basic Latin"), (0x0080, 0x00FF, "Latin-1 Supplement"), (0x0100, 0x024F, "Latin Extended"),
        (0x0250, 0x02AF, "IPA Extensions"), (0x02B0, 0x02FF, "Spacing Modifier Letters"), (0x0300, 0x036F, "Combining Diacritical Marks"),
        (0x0370, 0x03FF, "Greek and Coptic"), (0x0400, 0x052F, "Cyrillic"), (0x0530, 0x058F, "Armenian"), (0x0590, 0x05FF, "Hebrew"),
        (0x0600, 0x06FF, "Arabic"), (0x0700, 0x08FF, "Syriac, Thaana, NKo and Arabic Extended"), (0x0900, 0x0DFF, "Indic scripts"),
        (0x0E00, 0x0E7F, "Thai"), (0x0E80, 0x0EFF, "Lao"), (0x0F00, 0x0FFF, "Tibetan"), (0x10A0, 0x10FF, "Georgian"),
        (0x1100, 0x11FF, "Hangul Jamo"), (0x1E00, 0x1EFF, "Latin Extended Additional"), (0x1F00, 0x1FFF, "Greek Extended"),
        (0x2000, 0x206F, "General Punctuation"), (0x2070, 0x209F, "Superscripts and Subscripts"), (0x20A0, 0x20CF, "Currency Symbols"),
        (0x20D0, 0x20FF, "Combining Marks for Symbols"), (0x2100, 0x214F, "Letterlike Symbols"), (0x2150, 0x218F, "Number Forms"),
        (0x2190, 0x21FF, "Arrows"), (0x2200, 0x22FF, "Mathematical Operators"), (0x2300, 0x23FF, "Miscellaneous Technical"),
        (0x2400, 0x243F, "Control Pictures"), (0x2460, 0x24FF, "Enclosed Alphanumerics"), (0x2500, 0x259F, "Box Drawing and Block Elements"),
        (0x25A0, 0x25FF, "Geometric Shapes"), (0x2600, 0x26FF, "Miscellaneous Symbols"), (0x2700, 0x27BF, "Dingbats"),
        (0x2800, 0x28FF, "Braille Patterns"), (0x2E80, 0x2FFF, "CJK Radicals"), (0x3000, 0x303F, "CJK Symbols and Punctuation"),
        (0x3040, 0x309F, "Hiragana"), (0x30A0, 0x30FF, "Katakana"), (0x3400, 0x4DBF, "CJK Unified Ideographs Extension A"),
        (0x4E00, 0x9FFF, "CJK Unified Ideographs"), (0xA000, 0xA4CF, "Yi"), (0xAC00, 0xD7AF, "Hangul Syllables"),
        (0xE000, 0xF8FF, "Private Use Area"), (0xF900, 0xFAFF, "CJK Compatibility Ideographs"), (0xFB00, 0xFDFF, "Alphabetic Presentation Forms"),
        (0xFE00, 0xFE0F, "Variation Selectors"), (0xFE20, 0xFE2F, "Combining Half Marks"), (0xFE30, 0xFE4F, "CJK Compatibility Forms"),
        (0xFE70, 0xFEFF, "Arabic Presentation Forms-B"), (0xFF00, 0xFFEF, "Halfwidth and Fullwidth Forms"), (0xFFF0, 0xFFFF, "Specials"),
        (0x1F000, 0x1F0FF, "Mahjong, Domino and Playing Cards"), (0x1F100, 0x1F2FF, "Enclosed Alphanumeric and Ideographic Supplement"),
        (0x1F300, 0x1F5FF, "Miscellaneous Symbols and Pictographs"), (0x1F600, 0x1F64F, "Emoticons"), (0x1F680, 0x1F6FF, "Transport and Map Symbols"),
        (0x1F900, 0x1F9FF, "Supplemental Symbols and Pictographs"), (0x1FA70, 0x1FAFF, "Symbols and Pictographs Extended-A"),
        (0xE0000, 0xE007F, "Tags"),
    ];

    static readonly string[] CategoryCodes =
    [
        "Lu", "Ll", "Lt", "Lm", "Lo", "Mn", "Mc", "Me", "Nd", "Nl", "No", "Zs", "Zl", "Zp", "Cc", "Cf", "Cs", "Co",
        "Pc", "Pd", "Ps", "Pe", "Pi", "Pf", "Po", "Sm", "Sc", "Sk", "So", "Cn",
    ];

    public static bool HasInvisible(string s) => s.AsSpan().IndexOfAny(InvisibleStarts) >= 0;

    public static bool IsInvisible(int cp) => Invisible.ContainsKey(cp) || cp is >= 0xE0000 and <= 0xE007F;

    public static string Category(int cp)
    {
        var c = CharUnicodeInfo.GetUnicodeCategory(cp);
        return $"{CategoryCodes[(int)c]} ({c})";
    }

    public static string Name(int cp)
    {
        if (Invisible.TryGetValue(cp, out var n) || Named.TryGetValue(cp, out n)) return n;
        switch (cp)
        {
            case >= 'A' and <= 'Z': return $"LATIN CAPITAL LETTER {(char)cp}";
            case >= 'a' and <= 'z': return $"LATIN SMALL LETTER {char.ToUpperInvariant((char)cp)}";
            case >= '0' and <= '9': return $"DIGIT {Digits[cp - '0']}";
            case >= 0x20 and <= 0x2F: return AsciiPunctuation[cp - 0x20];
            case >= 0x3A and <= 0x40: return AsciiPunctuation2[cp - 0x3A];
            case >= 0x5B and <= 0x60: return AsciiPunctuation3[cp - 0x5B];
            case >= 0x7B and <= 0x7E: return AsciiPunctuation4[cp - 0x7B];
            case < 0x20 or (>= 0x80 and <= 0x9F): return "<control>";
            case >= 0x4E00 and <= 0x9FFF or >= 0x3400 and <= 0x4DBF or >= 0x20000 and <= 0x3134F: return $"CJK UNIFIED IDEOGRAPH-{cp:X4}";
            case >= 0xFE00 and <= 0xFE0F: return $"VARIATION SELECTOR-{cp - 0xFE00 + 1}";
            case >= 0xE0100 and <= 0xE01EF: return $"VARIATION SELECTOR-{cp - 0xE0100 + 17}";
            case >= 0x1F1E6 and <= 0x1F1FF: return $"REGIONAL INDICATOR SYMBOL LETTER {(char)('A' + cp - 0x1F1E6)}";
            case >= 0x1F3FB and <= 0x1F3FF: return $"EMOJI MODIFIER FITZPATRICK TYPE-{(cp == 0x1F3FB ? "1-2" : (cp - 0x1F3FB + 2).ToString(CultureInfo.InvariantCulture))}";
            case >= 0xE0020 and <= 0xE007E: return $"TAG {Name(cp - 0xE0000)}";
            case 0xE0001: return "LANGUAGE TAG";
            case 0xE007F: return "CANCEL TAG";
            case >= 0x0300 and <= 0x036F when Marks.TryGetValue(cp, out var mark): return $"COMBINING {mark}{(cp is 0x0300 or 0x0301 ? " ACCENT" : "")}";
        }
        if (cp is >= 0xC0 and <= 0x24F && Decomposed(cp) is { } d) return d;
        return $"<{Block(cp)}>";
    }

    /// <summary>"LATIN SMALL LETTER E WITH ACUTE" for é: the NFD base letter's name plus its marks.</summary>
    static string? Decomposed(int cp)
    {
        var nfd = char.ConvertFromUtf32(cp).Normalize(NormalizationForm.FormD);
        if (nfd.Length < 2 || nfd[0] > 'z' || !char.IsAsciiLetter(nfd[0])) return null;
        var sb = new StringBuilder(Name(nfd[0]));
        for (var i = 1; i < nfd.Length; i++)
        {
            if (!Marks.TryGetValue(nfd[i], out var mark)) return null;
            sb.Append(i == 1 ? " WITH " : " AND ").Append(mark);
        }
        return sb.ToString();
    }

    static string Block(int cp)
    {
        foreach (var (start, end, name) in Blocks)
            if (cp >= start && cp <= end) return name;
        return cp switch
        {
            >= 0x10000 and <= 0x1FFFF => "Supplementary Multilingual Plane",
            >= 0x20000 and <= 0x3FFFF => "CJK Ideographs (supplementary)",
            >= 0xF0000 => "Supplementary Private Use Area",
            _ => "unassigned or rare block",
        };
    }

    /// <summary>What a code point looks like in a list: controls as their Control Pictures symbol, marks on a dotted circle, invisibles blank.</summary>
    public static string Display(Rune r)
    {
        var v = r.Value;
        if (v < 0x20) return char.ConvertFromUtf32(0x2400 + v);
        if (v == 0x7F) return "␡";
        if (IsInvisible(v)) return "";
        return Rune.GetUnicodeCategory(r) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark ? "◌" + r : r.ToString();
    }

    public static string Utf8Hex(Rune r)
    {
        Span<byte> b = stackalloc byte[4];
        var n = r.EncodeToUtf8(b);
        return Convert.ToHexString(b[..n]);
    }

    public static string Utf16Hex(Rune r)
    {
        Span<char> c = stackalloc char[2];
        var n = r.EncodeToUtf16(c);
        return n == 1 ? ((int)c[0]).ToString("X4", CultureInfo.InvariantCulture) : $"{(int)c[0]:X4} {(int)c[1]:X4}";
    }

    /// <summary>Removes the invisible characters; returns the cleaned text and what was removed with each one's count.</summary>
    public static (string Text, List<(int CodePoint, int Count)> Found) Strip(string s)
    {
        if (!HasInvisible(s)) return (s, []);
        var sb = new StringBuilder(s.Length);
        var counts = new SortedDictionary<int, int>();
        var i = 0;
        foreach (var r in s.EnumerateRunes())
        {
            if (IsInvisible(r.Value)) counts[r.Value] = counts.GetValueOrDefault(r.Value) + 1;
            else sb.Append(s, i, r.Utf16SequenceLength);
            i += r.Utf16SequenceLength;
        }
        return (sb.ToString(), [.. counts.Select(kv => (kv.Key, kv.Value))]);
    }
}
