namespace PostFree.Core.Terminal;

/// <summary>Cell attributes set by SGR, plus the two halves of a double-width character.</summary>
[Flags]
public enum CellFlags : ushort
{
    None = 0,
    Bold = 1,
    Dim = 2,
    Italic = 4,
    Underline = 8,
    Blink = 16,
    Inverse = 32,
    Invisible = 64,
    Strikethrough = 128,
    /// <summary>The left half of a double-width character; the next cell is its <see cref="WideTail"/>.</summary>
    Wide = 256,
    /// <summary>The right half of a double-width character: no text of its own.</summary>
    WideTail = 512,
}

/// <summary>
/// One screen cell, 16 bytes, no references (rows are plain arrays the GC never scans). <see cref="Code"/> is a Unicode scalar,
/// 0 for an empty cell (drawn as a space), or <see cref="TerminalEmulator.ClusterBase"/>+n for a character with combining marks
/// (<see cref="TerminalEmulator.TextOf"/>). Colours are <see cref="TerminalColor"/> values; <see cref="Link"/> is an OSC 8 hyperlink id
/// (0: none, <see cref="TerminalEmulator.LinkUri"/>).
/// </summary>
public struct TerminalCell
{
    public int Code;
    public uint Foreground;
    public uint Background;
    public CellFlags Flags;
    public ushort Link;

    /// <summary>Same look (colours, attributes, link), whatever the text.</summary>
    public readonly bool SameStyle(in TerminalCell other) =>
        Foreground == other.Foreground && Background == other.Background && Flags == other.Flags && Link == other.Link;
}

/// <summary>
/// A colour as one <see cref="uint"/>: 0 is the default (foreground or background), 0x01_0000nn palette index nn (0-15 come from
/// the theme, 16-255 are the xterm cube and greys), 0x02_rrggbb a true colour.
/// </summary>
public static class TerminalColor
{
    public const uint Default = 0;
    const uint PaletteKind = 0x0100_0000, RgbKind = 0x0200_0000, KindMask = 0xFF00_0000;

    public static uint Palette(int index) => PaletteKind | (uint)(index & 0xFF);
    public static uint Rgb(int r, int g, int b) => RgbKind | (uint)((r & 0xFF) << 16 | (g & 0xFF) << 8 | (b & 0xFF));

    public static bool IsPalette(uint c) => (c & KindMask) == PaletteKind;
    public static bool IsRgb(uint c) => (c & KindMask) == RgbKind;
    public static int Index(uint c) => (int)(c & 0xFF);

    /// <summary>0xrrggbb of a cube or grey index (16-255); 0-15 are the theme's and return -1.</summary>
    public static int XtermRgb(int index)
    {
        if (index < 16) return -1;
        if (index >= 232)
        {
            var v = 8 + (index - 232) * 10;
            return v << 16 | v << 8 | v;
        }
        var i = index - 16;
        static int Level(int n) => n == 0 ? 0 : 55 + n * 40;
        return Level(i / 36) << 16 | Level(i / 6 % 6) << 8 | Level(i % 6);
    }
}

/// <summary>One line of the screen or the scrollback. <see cref="Version"/> changes whenever a cell does, so a view redraws only rows whose version moved.</summary>
public sealed class TerminalRow
{
    internal TerminalRow(int columns, in TerminalCell blank)
    {
        Cells = new TerminalCell[columns];
        Array.Fill(Cells, blank);
    }

    /// <summary>At least <see cref="TerminalEmulator.Columns"/> long (cells past it are blank).</summary>
    public TerminalCell[] Cells { get; internal set; }

    /// <summary>The text continues on the next line (it was wrapped there, not ended with a newline).</summary>
    public bool Wrapped { get; internal set; }

    public int Version { get; internal set; }

    internal void Clear(in TerminalCell blank)
    {
        Array.Fill(Cells, blank);
        Wrapped = false;
        Version++;
    }
}
