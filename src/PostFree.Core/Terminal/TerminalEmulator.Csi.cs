using System.Globalization;

namespace PostFree.Core.Terminal;

// CSI sequences (cursor, erase, insert / delete, SGR, modes, reports) and OSC strings.
public sealed partial class TerminalEmulator
{
    /// <summary>Parameter <paramref name="i"/>, or <paramref name="fallback"/> when it is missing or 0.</summary>
    int P(int i, int fallback = 1) => i < _paramCount && _params[i] != 0 ? _params[i] : fallback;

    /// <summary>Parameter <paramref name="i"/> where 0 means something (erase modes, SGR, mode numbers).</summary>
    int P0(int i) => i < _paramCount ? _params[i] : 0;

    bool IsSub(int i) => i < _paramCount && (_colons & (1UL << i)) != 0;

    void CsiDispatch(char final)
    {
        if (_private != '\0')
        {
            PrivateDispatch(final);
            return;
        }
        if (_intermediate != 0)
        {
            switch ((_intermediate, final))
            {
                case (' ', 'q'): // DECSCUSR
                    var style = P0(0);
                    CursorShape = style switch { 3 or 4 => CursorShape.Underline, 5 or 6 => CursorShape.Bar, _ => CursorShape.Block };
                    CursorBlink = style is 0 or 1 or 3 or 5;
                    break;
                case ('!', 'p'):
                    SoftReset();
                    break;
                case ('$', 'p'): // DECRQM, ANSI modes
                    var mode = P0(0);
                    var state = mode switch { 4 => InsertMode ? 1 : 2, 20 => NewLineMode ? 1 : 2, _ => 0 };
                    Reply?.Invoke($"\e[{mode};{state}$y");
                    break;
            }
            return;
        }
        var buffer = Buffer;
        switch (final)
        {
            case '@': // ICH
                ShiftRight(buffer[CursorY].Cells, CursorX, P(0));
                buffer[CursorY].Version++;
                break;
            case 'A': MoveTo(CursorX, Math.Max(CursorY >= _top ? _top : 0, CursorY - P(0))); break;
            case 'B' or 'e': MoveTo(CursorX, Math.Min(CursorY <= _bottom ? _bottom : Rows - 1, CursorY + P(0))); break;
            case 'C' or 'a': MoveTo(CursorX + P(0), CursorY); break;
            case 'D': MoveTo(CursorX - P(0), CursorY); break;
            case 'E': MoveTo(0, Math.Min(CursorY <= _bottom ? _bottom : Rows - 1, CursorY + P(0))); break;
            case 'F': MoveTo(0, Math.Max(CursorY >= _top ? _top : 0, CursorY - P(0))); break;
            case 'G' or '`': MoveTo(P(0) - 1, CursorY); break;
            case 'H' or 'f': MoveToOrigin(P(1) - 1, P(0) - 1); break;
            case 'd': MoveToOrigin(CursorX, P(0) - 1); break;
            case 'I': TabForward(P(0)); break;
            case 'Z': TabBackward(P(0)); break;
            case 'J': EraseDisplay(P0(0)); break;
            case 'K': EraseLine(P0(0)); break;
            case 'L' when CursorY >= _top && CursorY <= _bottom:
                buffer.Rotate(CursorY, _bottom, -P(0), Blank);
                CarriageReturn();
                break;
            case 'M' when CursorY >= _top && CursorY <= _bottom:
                buffer.Rotate(CursorY, _bottom, P(0), Blank);
                CarriageReturn();
                break;
            case 'P': DeleteChars(P(0)); break;
            case 'S': ScrollUp(Math.Min(P(0), Rows)); break;
            case 'T' when _paramCount <= 1: ScrollDown(Math.Min(P(0), Rows)); break;
            case 'X':
                EraseCells(buffer[CursorY], CursorX, Math.Min(Columns - 1, CursorX + P(0) - 1));
                _wrapPending = false;
                break;
            case 'b' when _lastCode != 0: // REP
                for (int i = 0, n = Math.Min(P(0), Columns * Rows); i < n; i++) Print(_lastCode);
                break;
            case 'c' when P0(0) == 0: Reply?.Invoke("\e[?62;22c"); break; // DA1: VT220 with ANSI colour
            case 'g':
                if (P0(0) == 0) _tabs[CursorX] = false;
                else if (P0(0) == 3) Array.Clear(_tabs);
                break;
            case 'h' or 'l':
                for (var i = 0; i < Math.Max(1, _paramCount); i++)
                {
                    if (P0(i) == 4) InsertMode = final == 'h';
                    else if (P0(i) == 20) NewLineMode = final == 'h';
                }
                break;
            case 'm': Sgr(); break;
            case 'n':
                if (P0(0) == 5) Reply?.Invoke("\e[0n");
                else if (P0(0) == 6) Reply?.Invoke($"\e[{CursorY - (OriginMode ? _top : 0) + 1};{CursorX + 1}R");
                break;
            case 'r':
                var top = P(0) - 1;
                var bottom = P(1, Rows) - 1;
                if (top < bottom && bottom < Rows)
                {
                    (_top, _bottom) = (top, bottom);
                    MoveToOrigin(0, 0);
                }
                break;
            case 's' when _paramCount == 0: SaveCursor(); break;
            case 'u' when _paramCount == 0: RestoreCursor(); break;
            case 't' when P0(0) == 18: Reply?.Invoke($"\e[8;{Rows};{Columns}t"); break;
        }
    }

    void PrivateDispatch(char final)
    {
        switch (_private, final)
        {
            case ('?', 'h' or 'l'):
                for (var i = 0; i < Math.Max(1, _paramCount); i++) SetPrivateMode(P0(i), final == 'h');
                break;
            case ('?', 'J'): EraseDisplay(P0(0)); break; // DECSED: no protected cells here, so plain ED
            case ('?', 'K'): EraseLine(P0(0)); break;
            case ('?', 'n') when P0(0) == 6: Reply?.Invoke($"\e[?{CursorY - (OriginMode ? _top : 0) + 1};{CursorX + 1}R"); break;
            case ('?', 'p') when _intermediate == '$': // DECRQM
                var mode = P0(0);
                Reply?.Invoke($"\e[?{mode};{PrivateMode(mode) switch { true => 1, false => 2, null => 0 }}$y");
                break;
            case ('>', 'c'): Reply?.Invoke("\e[>0;10;1c"); break; // DA2
        }
    }

    void SetPrivateMode(int mode, bool on)
    {
        switch (mode)
        {
            case 1: ApplicationCursorKeys = on; break;
            case 5:
                ReverseVideo = on;
                for (var y = 0; y < Rows; y++) Buffer[y].Version++;
                break;
            case 6:
                OriginMode = on;
                MoveToOrigin(0, 0);
                break;
            case 7: Autowrap = on; break;
            case 9: MouseTracking = on ? MouseTracking.Press : MouseTracking.None; break;
            case 12: CursorBlink = on; break;
            case 25: CursorVisible = on; break;
            case 47: SwitchScreen(on); break;
            case 1047:
                if (!on && IsAlternateScreen) ClearScreen();
                SwitchScreen(on);
                break;
            case 66: ApplicationKeypad = on; break;
            case 1000: MouseTracking = on ? MouseTracking.PressRelease : MouseTracking.None; break;
            case 1002: MouseTracking = on ? MouseTracking.Drag : MouseTracking.None; break;
            case 1003: MouseTracking = on ? MouseTracking.Motion : MouseTracking.None; break;
            case 1004: FocusEvents = on; break;
            case 1006: SgrMouse = on; break;
            case 1048:
                if (on) SaveCursor();
                else RestoreCursor();
                break;
            case 1049:
                if (on)
                {
                    if (IsAlternateScreen) break;
                    SaveCursor();
                    SwitchScreen(true);
                    ClearScreen();
                }
                else if (IsAlternateScreen)
                {
                    SwitchScreen(false);
                    RestoreCursor();
                }
                break;
            case 2004: BracketedPaste = on; break;
            case 2026: SynchronizedOutput = on; break;
        }
    }

    bool? PrivateMode(int mode) => mode switch
    {
        1 => ApplicationCursorKeys,
        5 => ReverseVideo,
        6 => OriginMode,
        7 => Autowrap,
        9 => MouseTracking == MouseTracking.Press,
        12 => CursorBlink,
        25 => CursorVisible,
        47 or 1047 or 1049 => IsAlternateScreen,
        66 => ApplicationKeypad,
        1000 => MouseTracking == MouseTracking.PressRelease,
        1002 => MouseTracking == MouseTracking.Drag,
        1003 => MouseTracking == MouseTracking.Motion,
        1004 => FocusEvents,
        1006 => SgrMouse,
        2004 => BracketedPaste,
        2026 => SynchronizedOutput,
        _ => null,
    };

    void SoftReset()
    {
        (CursorVisible, InsertMode, OriginMode, Autowrap, ApplicationCursorKeys, ApplicationKeypad) = (true, false, false, true, false, false);
        (_top, _bottom) = (0, Rows - 1);
        (_g0Graphics, _g1Graphics, _shiftOut) = (false, false, false);
        _pen = default;
        Buffer.Saved = null;
        _wrapPending = false;
    }

    // ---- Cursor ----

    void MoveTo(int x, int y)
    {
        (CursorX, CursorY) = (Math.Clamp(x, 0, Columns - 1), Math.Clamp(y, 0, Rows - 1));
        _wrapPending = false;
    }

    /// <summary>CUP / VPA: rows count from the top margin in origin mode, and stay inside the region.</summary>
    void MoveToOrigin(int x, int y)
    {
        if (OriginMode) MoveTo(x, Math.Clamp(y + _top, _top, _bottom));
        else MoveTo(x, y);
    }

    // ---- Erasing ----

    void EraseDisplay(int mode)
    {
        var buffer = Buffer;
        switch (mode)
        {
            case 0:
                EraseCells(buffer[CursorY], CursorX, Columns - 1);
                for (var y = CursorY + 1; y < Rows; y++) buffer[y].Clear(Blank);
                break;
            case 1:
                for (var y = 0; y < CursorY; y++) buffer[y].Clear(Blank);
                EraseCells(buffer[CursorY], 0, CursorX);
                break;
            case 2:
                ClearScreen();
                break;
            case 3:
                buffer.ClearScrollback();
                break;
        }
        _wrapPending = false;
    }

    void ClearScreen()
    {
        for (var y = 0; y < Rows; y++) Buffer[y].Clear(Blank);
    }

    void EraseLine(int mode)
    {
        var row = Buffer[CursorY];
        switch (mode)
        {
            case 0: EraseCells(row, CursorX, Columns - 1); break;
            case 1: EraseCells(row, 0, CursorX); break;
            case 2: EraseCells(row, 0, Columns - 1); break;
        }
        _wrapPending = false;
    }

    void EraseCells(TerminalRow row, int from, int to)
    {
        if (from > to) return;
        var cells = row.Cells;
        if ((cells[from].Flags & CellFlags.WideTail) != 0 && from > 0) cells[from - 1] = Blank;
        if ((cells[to].Flags & CellFlags.Wide) != 0 && to + 1 < Columns) cells[to + 1] = Blank;
        Array.Fill(cells, Blank, from, to - from + 1);
        if (to == Columns - 1) row.Wrapped = false;
        row.Version++;
    }

    void DeleteChars(int n)
    {
        var row = Buffer[CursorY];
        var cells = row.Cells;
        var x = CursorX;
        n = Math.Min(n, Columns - x);
        if ((cells[x].Flags & CellFlags.WideTail) != 0 && x > 0) cells[x - 1] = Blank;
        Array.Copy(cells, x + n, cells, x, Columns - x - n);
        Array.Fill(cells, Blank, Columns - n, n);
        if ((cells[x].Flags & CellFlags.WideTail) != 0) cells[x] = Blank; // the head of a wide character was deleted
        row.Version++;
        _wrapPending = false;
    }

    // ---- SGR ----

    void Sgr()
    {
        var count = Math.Max(1, _paramCount);
        for (var i = 0; i < count; i++)
        {
            var p = P0(i);
            switch (p)
            {
                case 0:
                    var link = _pen.Link; // hyperlinks are OSC 8's, not SGR's
                    _pen = default;
                    _pen.Link = link;
                    break;
                case 1: _pen.Flags |= CellFlags.Bold; break;
                case 2: _pen.Flags |= CellFlags.Dim; break;
                case 3: _pen.Flags |= CellFlags.Italic; break;
                case 4:
                    if (IsSub(i + 1))
                    {
                        if (P0(i + 1) == 0) _pen.Flags &= ~CellFlags.Underline;
                        else _pen.Flags |= CellFlags.Underline; // single, double, curly, dotted, dashed: all drawn as one line
                        i++;
                    }
                    else _pen.Flags |= CellFlags.Underline;
                    break;
                case 5 or 6: _pen.Flags |= CellFlags.Blink; break;
                case 7: _pen.Flags |= CellFlags.Inverse; break;
                case 8: _pen.Flags |= CellFlags.Invisible; break;
                case 9: _pen.Flags |= CellFlags.Strikethrough; break;
                case 21: _pen.Flags |= CellFlags.Underline; break;
                case 22: _pen.Flags &= ~(CellFlags.Bold | CellFlags.Dim); break;
                case 23: _pen.Flags &= ~CellFlags.Italic; break;
                case 24: _pen.Flags &= ~CellFlags.Underline; break;
                case 25: _pen.Flags &= ~CellFlags.Blink; break;
                case 27: _pen.Flags &= ~CellFlags.Inverse; break;
                case 28: _pen.Flags &= ~CellFlags.Invisible; break;
                case 29: _pen.Flags &= ~CellFlags.Strikethrough; break;
                case >= 30 and <= 37: _pen.Foreground = TerminalColor.Palette(p - 30); break;
                case 38:
                    if (ExtendedColor(ref i) is { } fg) _pen.Foreground = fg;
                    break;
                case 39: _pen.Foreground = TerminalColor.Default; break;
                case >= 40 and <= 47: _pen.Background = TerminalColor.Palette(p - 40); break;
                case 48:
                    if (ExtendedColor(ref i) is { } bg) _pen.Background = bg;
                    break;
                case 49: _pen.Background = TerminalColor.Default; break;
                case 58: ExtendedColor(ref i); break; // underline colour: read past, not drawn
                case >= 90 and <= 97: _pen.Foreground = TerminalColor.Palette(p - 90 + 8); break;
                case >= 100 and <= 107: _pen.Background = TerminalColor.Palette(p - 100 + 8); break;
            }
            while (IsSub(i + 1)) i++; // sub-parameters of something not handled above
        }
    }

    /// <summary>38 / 48 / 58: "5;n", "2;r;g;b" or their colon forms "5:n", "2:r:g:b", "2::r:g:b" (with a colour space id).</summary>
    uint? ExtendedColor(ref int i)
    {
        if (IsSub(i + 1))
        {
            var subs = 0;
            while (IsSub(i + 1 + subs)) subs++;
            var kind = P0(i + 1);
            uint? color = null;
            if (kind == 5 && subs >= 2) color = TerminalColor.Palette(P0(i + 2));
            else if (kind == 2 && subs >= 4)
            {
                var r = subs >= 5 ? i + 3 : i + 2; // skip the colour space id when there is one
                color = TerminalColor.Rgb(P0(r), P0(r + 1), P0(r + 2));
            }
            i += subs;
            return color;
        }
        switch (P0(i + 1))
        {
            case 5 when i + 2 < _paramCount:
                i += 2;
                return TerminalColor.Palette(P0(i));
            case 2 when i + 4 < _paramCount:
                i += 4;
                return TerminalColor.Rgb(P0(i - 2), P0(i - 1), P0(i));
            default:
                i = _paramCount; // malformed: ignore the rest
                return null;
        }
    }

    // ---- OSC ----

    void DispatchOsc()
    {
        var text = _osc.ToString();
        _osc.Clear();
        var semi = text.IndexOf(';');
        if (semi <= 0 || !int.TryParse(text.AsSpan(0, semi), NumberStyles.None, CultureInfo.InvariantCulture, out var command)) return;
        var arg = text[(semi + 1)..];
        switch (command)
        {
            case 0 or 2:
                Title = arg.Length > 256 ? arg[..256] : arg;
                TitleChanged?.Invoke(Title);
                break;
            case 8: // hyperlink: "params;uri", an empty uri ends it
                var uriAt = arg.IndexOf(';');
                var uri = uriAt < 0 ? "" : arg[(uriAt + 1)..];
                _pen.Link = uri.Length == 0 ? (ushort)0 : LinkId(uri);
                break;
            case 10 or 11 or 12 when arg == "?":
                var rgb = command == 11 ? DefaultBackgroundRgb : DefaultForegroundRgb;
                Reply?.Invoke($"\e]{command};rgb:{Channel(rgb >> 16)}/{Channel(rgb >> 8)}/{Channel(rgb)}\e\\");
                break;
        }

        static string Channel(int v) => (v & 0xFF).ToString("x2", CultureInfo.InvariantCulture) + (v & 0xFF).ToString("x2", CultureInfo.InvariantCulture);
    }

    ushort LinkId(string uri)
    {
        if (_linkIds.TryGetValue(uri, out var id)) return id;
        // NOTE: link URIs are kept for the session (cells refer to them by id); past 65,535 distinct ones new links aren't clickable.
        if (_links.Count >= ushort.MaxValue) return 0;
        _links.Add(uri);
        id = (ushort)_links.Count;
        _linkIds[uri] = id;
        return id;
    }
}
