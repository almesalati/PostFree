using System.Globalization;
using System.Text;

namespace PostFree.Core.Terminal;

public enum TerminalKey
{
    None, Enter, Tab, Backspace, Escape, Up, Down, Right, Left, Home, End, Insert, Delete, PageUp, PageDown,
    F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
}

[Flags]
public enum TerminalModifiers { None = 0, Shift = 1, Alt = 2, Control = 4 }

/// <summary>Mouse buttons as xterm reports them; wheel notches are 64 / 65.</summary>
public enum TerminalMouseButton { Left = 0, Middle = 1, Right = 2, None = 3, WheelUp = 64, WheelDown = 65 }

/// <summary>
/// What a key, character, paste, mouse or focus event sends to the application, as xterm encodes it: cursor keys in normal or
/// application mode, modifiers as the "1;m" parameter, Alt as an ESC prefix (Meta), Ctrl+letter as the C0 control, mouse in the
/// X10 or SGR (1006) encoding.
/// </summary>
public static class TerminalInput
{
    /// <summary>xterm's modifier parameter: 1 + Shift 1 + Alt 2 + Ctrl 4.</summary>
    static int Param(TerminalModifiers m) => 1 + (int)(m & (TerminalModifiers.Shift | TerminalModifiers.Alt | TerminalModifiers.Control));

    /// <summary>The bytes for a non-character key; null for <see cref="TerminalKey.None"/>.</summary>
    public static string? Key(TerminalKey key, TerminalModifiers mods, bool applicationCursor)
    {
        var alt = (mods & TerminalModifiers.Alt) != 0 ? "\e" : "";
        var ctrl = (mods & TerminalModifiers.Control) != 0;
        var shift = (mods & TerminalModifiers.Shift) != 0;
        switch (key)
        {
            case TerminalKey.Enter: return alt + "\r";
            case TerminalKey.Tab: return shift ? "\e[Z" : alt + "\t";
            case TerminalKey.Backspace: return alt + (ctrl ? "\b" : "\x7f");
            case TerminalKey.Escape: return alt + "\e";
        }
        var param = Param(mods);
        return key switch
        {
            TerminalKey.Up => Cursor('A'),
            TerminalKey.Down => Cursor('B'),
            TerminalKey.Right => Cursor('C'),
            TerminalKey.Left => Cursor('D'),
            TerminalKey.Home => Cursor('H'),
            TerminalKey.End => Cursor('F'),
            TerminalKey.Insert => Tilde(2),
            TerminalKey.Delete => Tilde(3),
            TerminalKey.PageUp => Tilde(5),
            TerminalKey.PageDown => Tilde(6),
            TerminalKey.F1 => Ss3('P'),
            TerminalKey.F2 => Ss3('Q'),
            TerminalKey.F3 => Ss3('R'),
            TerminalKey.F4 => Ss3('S'),
            TerminalKey.F5 => Tilde(15),
            TerminalKey.F6 => Tilde(17),
            TerminalKey.F7 => Tilde(18),
            TerminalKey.F8 => Tilde(19),
            TerminalKey.F9 => Tilde(20),
            TerminalKey.F10 => Tilde(21),
            TerminalKey.F11 => Tilde(23),
            TerminalKey.F12 => Tilde(24),
            _ => null,
        };

        // Arrows, Home, End: ESC O x in application cursor mode, ESC [ x otherwise; ESC [ 1 ; m x with modifiers.
        string Cursor(char c) => param > 1 ? $"\e[1;{param}{c}" : applicationCursor ? $"\eO{c}" : $"\e[{c}";
        string Ss3(char c) => param > 1 ? $"\e[1;{param}{c}" : $"\eO{c}";
        string Tilde(int n) => param > 1 ? $"\e[{n};{param}~" : $"\e[{n}~";
    }

    /// <summary>
    /// A typed character with Ctrl and/or Alt held: Ctrl+letter (and @ [ \ ] ^ _ space ?) as its control code, Alt as an ESC prefix;
    /// null when the combination sends nothing special (let the text input through instead).
    /// </summary>
    public static string? Char(char c, TerminalModifiers mods)
    {
        var alt = (mods & TerminalModifiers.Alt) != 0;
        if ((mods & TerminalModifiers.Control) != 0)
        {
            char? control = c switch
            {
                >= 'a' and <= 'z' => (char)(c - 'a' + 1),
                >= 'A' and <= 'Z' => (char)(c - 'A' + 1),
                '@' or ' ' or '2' => '\0',
                '[' or '3' => '\e',
                '\\' or '4' => (char)0x1C,
                ']' or '5' => (char)0x1D,
                '^' or '6' => (char)0x1E,
                '_' or '/' or '7' or '-' => (char)0x1F,
                '?' or '8' => (char)0x7F,
                _ => null,
            };
            if (control is not { } code) return null;
            return alt ? "\e" + code : code.ToString();
        }
        return alt ? "\e" + c : null;
    }

    /// <summary>A paste: newlines as CR (what Enter sends), wrapped in ESC [200~ … ESC [201~ when the application asked for bracketed paste.</summary>
    public static string Paste(string text, bool bracketed)
    {
        var normalized = text.Replace("\r\n", "\r", StringComparison.Ordinal).Replace('\n', '\r');
        if (!bracketed) return normalized;
        // A pasted end marker must not end the paste early.
        return "\e[200~" + normalized.Replace("\e[201~", "", StringComparison.Ordinal) + "\e[201~";
    }

    /// <summary>Focus in (ESC [ I) or out (ESC [ O), sent when the application turned on focus events (1004).</summary>
    public static string Focus(bool focused) => focused ? "\e[I" : "\e[O";

    /// <summary>
    /// A mouse event at a 0-based cell: a press, a release (<paramref name="release"/>) or a move with a button held
    /// (<paramref name="motion"/>); null when the coordinates don't fit the X10 encoding as text (past column 95: higher bytes would go out as two UTF-8 bytes).
    /// </summary>
    public static string? Mouse(TerminalMouseButton button, int column, int row, TerminalModifiers mods, bool release, bool motion, bool sgr)
    {
        var code = (int)button;
        if ((mods & TerminalModifiers.Shift) != 0) code += 4;
        if ((mods & TerminalModifiers.Alt) != 0) code += 8;
        if ((mods & TerminalModifiers.Control) != 0) code += 16;
        if (motion) code += 32;
        var (x, y) = (column + 1, row + 1);
        if (sgr) return string.Create(CultureInfo.InvariantCulture, $"\e[<{code};{x};{y}{(release ? 'm' : 'M')}");
        if (release) code = (code & ~3) | 3; // X10 can't tell which button was released
        if (x > 95 || y > 95) return null;
        var sb = new StringBuilder("\e[M", 6);
        sb.Append((char)(32 + code)).Append((char)(32 + x)).Append((char)(32 + y));
        return sb.ToString();
    }
}
