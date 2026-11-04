using System.Text;

namespace PostFree.Core.Terminal;

public enum CursorShape { Block, Underline, Bar }

/// <summary>Mouse reporting asked for by the application (DECSET 9 / 1000 / 1002 / 1003).</summary>
public enum MouseTracking { None, Press, PressRelease, Drag, Motion }

/// <summary>
/// An xterm-compatible terminal: a VT500-style parser (C0/C1, ESC, CSI, OSC; DCS, SOS, PM and APC strings are skipped) driving a
/// screen buffer with scrollback, an alternate screen, scroll regions, tab stops and the DEC/ANSI modes full-screen programs
/// use. Bytes come in as UTF-8, split anywhere. Not thread-safe: <see cref="TerminalSession"/> feeds it under its lock on the
/// reader thread, and the view reads it under the same lock.
/// </summary>
public sealed partial class TerminalEmulator
{
    /// <summary>Cell codes from here on are characters with combining marks (<see cref="TextOf"/>).</summary>
    public const int ClusterBase = 0x110000;

    const int MaxParams = 32, MaxOsc = 64 * 1024;

    TerminalBuffer _main, _alt;
    TerminalCell _pen;
    bool _wrapPending;
    int _top, _bottom; // scroll region, inclusive
    bool[] _tabs;
    bool _g0Graphics, _g1Graphics, _shiftOut;
    int _lastX = -1, _lastY = -1; // the cell printed last: combining marks join it, REP repeats it
    int _lastCode;

    // Parser
    enum State : byte { Ground, Escape, EscapeIntermediate, CsiEntry, CsiParam, CsiIntermediate, CsiIgnore, Osc, IgnoreString }
    State _state;
    readonly int[] _params = new int[MaxParams];
    ulong _colons; // bit i: parameter i followed a ':' (a sub-parameter of the one before)
    int _paramCount;
    char _private;
    int _intermediate; // up to two intermediate bytes, packed
    readonly StringBuilder _osc = new();
    int _utf8Code, _utf8Need;

    readonly List<string> _clusters = [];
    readonly Dictionary<string, int> _clusterIds = new(StringComparer.Ordinal);
    readonly List<string> _links = [];
    readonly Dictionary<string, ushort> _linkIds = new(StringComparer.Ordinal);

    public TerminalEmulator(int columns = 80, int rows = 24, int scrollback = 10_000)
    {
        columns = Math.Max(2, columns);
        rows = Math.Max(1, rows);
        (Columns, Rows) = (columns, rows);
        _main = new TerminalBuffer(columns, rows, scrollback);
        _alt = new TerminalBuffer(columns, rows, 0);
        Buffer = _main;
        _bottom = rows - 1;
        _tabs = new bool[columns];
        ResetTabs(0);
    }

    public int Columns { get; private set; }
    public int Rows { get; private set; }

    /// <summary>The screen being shown: the main one (with history) or the alternate one.</summary>
    public TerminalBuffer Buffer { get; private set; }
    public bool IsAlternateScreen => Buffer == _alt;

    public int CursorX { get; private set; }
    public int CursorY { get; private set; }
    public bool CursorVisible { get; private set; } = true;
    public CursorShape CursorShape { get; private set; }
    public bool CursorBlink { get; private set; } = true;

    public bool ApplicationCursorKeys { get; private set; }
    public bool ApplicationKeypad { get; private set; }
    public bool BracketedPaste { get; private set; }
    public MouseTracking MouseTracking { get; private set; }
    public bool SgrMouse { get; private set; }
    public bool FocusEvents { get; private set; }
    public bool ReverseVideo { get; private set; }
    public bool Autowrap { get; private set; } = true;
    public bool OriginMode { get; private set; }
    public bool InsertMode { get; private set; }
    public bool NewLineMode { get; private set; }
    /// <summary>DECSET 2026: the application is mid-frame; a view may hold its redraw until it ends.</summary>
    public bool SynchronizedOutput { get; private set; }

    public string Title { get; private set; } = "";

    /// <summary>The window title changed (OSC 0 / 2). Raised on the feeding thread.</summary>
    public Action<string>? TitleChanged { get; set; }

    /// <summary>Bytes the terminal answers with (device status, attributes, colour queries), to be written back to the application.</summary>
    public Action<string>? Reply { get; set; }

    public Action? Bell { get; set; }

    /// <summary>The view's default colours as 0xrrggbb, for OSC 10 / 11 queries (programs pick a light or dark scheme from them).</summary>
    public int DefaultForegroundRgb { get; set; } = 0xCCCCCC;
    public int DefaultBackgroundRgb { get; set; } = 0x1E1E1E;

    /// <summary>The text of a cell code: one scalar, or a character with its combining marks.</summary>
    public string TextOf(int code) => code switch
    {
        0 => " ",
        >= ClusterBase => code - ClusterBase < _clusters.Count ? _clusters[code - ClusterBase] : "�",
        _ => char.ConvertFromUtf32(code),
    };

    /// <summary>The URI of an OSC 8 hyperlink id; null for 0 or an unknown id.</summary>
    public string? LinkUri(ushort id) => id > 0 && id <= _links.Count ? _links[id - 1] : null;

    // ---- Input ----

    public void Feed(string text) => Feed(Encoding.UTF8.GetBytes(text));

    public void Feed(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i < data.Length; i++)
        {
            var b = data[i];
            if (_utf8Need > 0)
            {
                if ((b & 0xC0) == 0x80)
                {
                    _utf8Code = _utf8Code << 6 | (b & 0x3F);
                    if (--_utf8Need == 0) Process(_utf8Code is > 0x10FFFF or (>= 0xD800 and <= 0xDFFF) ? 0xFFFD : _utf8Code);
                    continue;
                }
                _utf8Need = 0; // a sequence cut short: a replacement character, then this byte on its own
                Process(0xFFFD);
            }
            if (b < 0x80)
            {
                if (_state == State.Ground && b is >= 0x20 and < 0x7F)
                {
                    var end = i + 1;
                    while (end < data.Length && data[end] is >= 0x20 and < 0x7F) end++;
                    PrintAscii(data[i..end]);
                    i = end - 1;
                }
                else Process(b);
            }
            else if ((b & 0xE0) == 0xC0) (_utf8Code, _utf8Need) = (b & 0x1F, 1);
            else if ((b & 0xF0) == 0xE0) (_utf8Code, _utf8Need) = (b & 0x0F, 2);
            else if ((b & 0xF8) == 0xF0) (_utf8Code, _utf8Need) = (b & 0x07, 3);
            else Process(0xFFFD);
        }
    }

    /// <summary>One code point through the state machine.</summary>
    void Process(int cp)
    {
        // Anywhere: CAN / SUB abort a sequence, ESC starts one (and ends an OSC or a skipped string: ESC \ is ST), C1 controls act as ESC + Fe.
        if (cp is 0x18 or 0x1A)
        {
            _state = State.Ground;
            return;
        }
        if (cp == 0x1B)
        {
            if (_state == State.Osc) DispatchOsc();
            EnterEscape();
            return;
        }
        if (cp is >= 0x80 and <= 0x9F)
        {
            if (_state == State.Osc && cp == 0x9C) DispatchOsc();
            EnterEscape();
            Escape(cp - 0x40);
            return;
        }
        switch (_state)
        {
            case State.Ground:
                if (cp < 0x20) Execute(cp);
                else if (cp != 0x7F) Print(cp);
                break;
            case State.Escape:
                Escape(cp);
                break;
            case State.EscapeIntermediate:
                if (cp < 0x20) Execute(cp);
                else if (cp < 0x30) Collect(cp);
                else if (cp < 0x7F)
                {
                    _state = State.Ground;
                    EscDispatch(cp);
                }
                break;
            case State.CsiEntry:
            case State.CsiParam:
                if (cp < 0x20) Execute(cp);
                else if (cp is >= '0' and <= '9')
                {
                    if (_paramCount == 0) _paramCount = 1;
                    ref var p = ref _params[_paramCount - 1];
                    p = Math.Min(p * 10 + (cp - '0'), 65535);
                    _state = State.CsiParam;
                }
                else if (cp is ';' or ':')
                {
                    if (_paramCount == 0) _paramCount = 1;
                    if (_paramCount < MaxParams)
                    {
                        _params[_paramCount] = 0;
                        if (cp == ':') _colons |= 1UL << _paramCount;
                        _paramCount++;
                    }
                    _state = State.CsiParam;
                }
                else if (cp is >= 0x3C and <= 0x3F)
                {
                    if (_state == State.CsiEntry) _private = (char)cp;
                    else _state = State.CsiIgnore;
                }
                else if (cp < 0x30)
                {
                    Collect(cp);
                    _state = State.CsiIntermediate;
                }
                else if (cp is >= 0x40 and < 0x7F)
                {
                    _state = State.Ground;
                    CsiDispatch((char)cp);
                }
                break;
            case State.CsiIntermediate:
                if (cp < 0x20) Execute(cp);
                else if (cp < 0x30) Collect(cp);
                else if (cp < 0x40) _state = State.CsiIgnore;
                else if (cp < 0x7F)
                {
                    _state = State.Ground;
                    CsiDispatch((char)cp);
                }
                break;
            case State.CsiIgnore:
                if (cp < 0x20) Execute(cp);
                else if (cp is >= 0x40 and < 0x7F) _state = State.Ground;
                break;
            case State.Osc:
                if (cp == 0x07)
                {
                    DispatchOsc();
                    _state = State.Ground;
                }
                else if (cp >= 0x20 && _osc.Length < MaxOsc)
                {
                    if (cp < 0x10000) _osc.Append((char)cp);
                    else _osc.Append(char.ConvertFromUtf32(cp));
                }
                break;
            case State.IgnoreString:
                break; // DCS / SOS / PM / APC: skipped up to ST
        }
    }

    void EnterEscape()
    {
        _state = State.Escape;
        _intermediate = 0;
    }

    void Collect(int cp) => _intermediate = _intermediate << 8 | cp;

    void Escape(int cp)
    {
        if (cp < 0x20)
        {
            Execute(cp);
            return;
        }
        switch (cp)
        {
            case '[':
                _state = State.CsiEntry;
                _paramCount = 0;
                _params[0] = 0;
                _colons = 0;
                _private = '\0';
                _intermediate = 0;
                return;
            case ']':
                _state = State.Osc;
                _osc.Clear();
                return;
            case 'P' or 'X' or '^' or '_':
                _state = State.IgnoreString;
                return;
        }
        if (cp < 0x30)
        {
            Collect(cp);
            _state = State.EscapeIntermediate;
            return;
        }
        _state = State.Ground;
        if (cp < 0x7F) EscDispatch(cp);
    }

    void EscDispatch(int cp)
    {
        switch (_intermediate)
        {
            case 0:
                switch (cp)
                {
                    case '7': SaveCursor(); break;
                    case '8': RestoreCursor(); break;
                    case 'D': Index(); break;
                    case 'E':
                        CarriageReturn();
                        Index();
                        break;
                    case 'H': _tabs[CursorX] = true; break;
                    case 'M': ReverseIndex(); break;
                    case 'c': FullReset(); break;
                    case '=': ApplicationKeypad = true; break;
                    case '>': ApplicationKeypad = false; break;
                    case '\\': break; // ST
                }
                break;
            case '(':
                _g0Graphics = cp == '0';
                break;
            case ')':
                _g1Graphics = cp == '0';
                break;
            case '#' when cp == '8': // DECALN: fill the screen with E
                for (var y = 0; y < Rows; y++)
                {
                    var row = Buffer[y];
                    for (var x = 0; x < Columns; x++) row.Cells[x] = new TerminalCell { Code = 'E' };
                    row.Version++;
                }
                break;
        }
    }

    void Execute(int cp)
    {
        switch (cp)
        {
            case 0x07: Bell?.Invoke(); break;
            case 0x08:
                if (_wrapPending) _wrapPending = false;
                if (CursorX > 0) CursorX--;
                break;
            case 0x09: TabForward(1); break;
            case 0x0A or 0x0B or 0x0C:
                Index();
                if (NewLineMode) CarriageReturn();
                break;
            case 0x0D: CarriageReturn(); break;
            case 0x0E: _shiftOut = true; break;
            case 0x0F: _shiftOut = false; break;
        }
    }

    // ---- Printing ----

    TerminalCell Blank => new() { Background = _pen.Background };

    void PrintAscii(ReadOnlySpan<byte> text)
    {
        if (InsertMode || (_shiftOut ? _g1Graphics : _g0Graphics))
        {
            foreach (var b in text) Print(b);
            return;
        }
        var i = 0;
        while (i < text.Length)
        {
            if (_wrapPending) Wrap();
            var row = Buffer[CursorY];
            var cells = row.Cells;
            var n = Math.Min(Columns - CursorX, text.Length - i);
            ClearWideEdges(cells, CursorX, n);
            var pen = _pen;
            for (var k = 0; k < n; k++)
            {
                pen.Code = text[i + k];
                cells[CursorX + k] = pen;
            }
            row.Version++;
            (_lastX, _lastY, _lastCode) = (CursorX + n - 1, CursorY, text[i + n - 1]);
            i += n;
            CursorX += n;
            if (CursorX < Columns) continue;
            CursorX = Columns - 1;
            if (Autowrap) _wrapPending = true;
            else if (i < text.Length)
            {
                // No autowrap: the rest overwrites the last column; the last character stays.
                pen.Code = text[^1];
                cells[Columns - 1] = pen;
                _lastCode = text[^1];
                return;
            }
        }
    }

    void Print(int cp)
    {
        if ((_shiftOut ? _g1Graphics : _g0Graphics) && cp is >= 0x5F and <= 0x7E) cp = TerminalText.DecGraphics[cp - 0x5F];
        var width = TerminalText.Width(cp);
        if (width == 0)
        {
            Combine(cp);
            return;
        }
        if (_wrapPending) Wrap();
        if (width == 2 && CursorX == Columns - 1)
        {
            if (Autowrap)
            {
                var edge = Buffer[CursorY];
                edge.Cells[CursorX] = Blank;
                edge.Version++;
                Wrap();
            }
            else CursorX = Columns - 2;
        }
        var row = Buffer[CursorY];
        var cells = row.Cells;
        if (InsertMode) ShiftRight(cells, CursorX, width);
        ClearWideEdges(cells, CursorX, width);
        var cell = _pen;
        cell.Code = cp;
        if (width == 2)
        {
            cell.Flags |= CellFlags.Wide;
            cells[CursorX] = cell;
            cell.Code = 0;
            cell.Flags = (cell.Flags & ~CellFlags.Wide) | CellFlags.WideTail;
            cells[CursorX + 1] = cell;
        }
        else cells[CursorX] = cell;
        row.Version++;
        (_lastX, _lastY, _lastCode) = (CursorX, CursorY, cp);
        CursorX += width;
        if (CursorX >= Columns)
        {
            CursorX = Columns - 1;
            _wrapPending = Autowrap;
        }
    }

    /// <summary>A combining mark or zero-width joiner: added to the character printed last.</summary>
    void Combine(int cp)
    {
        if (_lastY < 0 || _lastY >= Rows || _lastX < 0 || _lastX >= Columns) return;
        var row = Buffer[_lastY];
        ref var cell = ref row.Cells[_lastX];
        if (cell.Code == 0 || (cell.Flags & CellFlags.WideTail) != 0) return;
        var text = TextOf(cell.Code) + char.ConvertFromUtf32(cp);
        if (!_clusterIds.TryGetValue(text, out var id))
        {
            // NOTE: clusters are interned for the session and never freed; a program printing endless distinct combinations
            // grows this table. Fall back to the plain character past 64k clusters; reference-count them if that's ever hit.
            if (_clusters.Count >= 65536) return;
            id = _clusters.Count;
            _clusters.Add(text);
            _clusterIds[text] = id;
        }
        cell.Code = ClusterBase + id;
        row.Version++;
    }

    void Wrap()
    {
        _wrapPending = false;
        if (!Autowrap) return;
        var row = Buffer[CursorY];
        row.Wrapped = true;
        CursorX = 0;
        Index();
    }

    /// <summary>Writing over half of a wide character blanks its other half.</summary>
    void ClearWideEdges(TerminalCell[] cells, int x, int n)
    {
        if ((cells[x].Flags & CellFlags.WideTail) != 0 && x > 0) cells[x - 1] = Blank;
        var last = x + n - 1;
        if ((cells[last].Flags & CellFlags.Wide) != 0 && last + 1 < Columns) cells[last + 1] = Blank;
    }

    void ShiftRight(TerminalCell[] cells, int x, int n)
    {
        n = Math.Min(n, Columns - x);
        Array.Copy(cells, x, cells, x + n, Columns - x - n);
        Array.Fill(cells, Blank, x, n);
        if ((cells[Columns - 1].Flags & CellFlags.Wide) != 0) cells[Columns - 1] = Blank;
    }

    // ---- Cursor movement and scrolling ----

    void CarriageReturn()
    {
        CursorX = 0;
        _wrapPending = false;
    }

    /// <summary>LF / IND: down one line, scrolling the region at its bottom margin.</summary>
    void Index()
    {
        _wrapPending = false;
        if (CursorY == _bottom) ScrollUp(1);
        else if (CursorY < Rows - 1) CursorY++;
    }

    void ReverseIndex()
    {
        _wrapPending = false;
        if (CursorY == _top) ScrollDown(1);
        else if (CursorY > 0) CursorY--;
    }

    /// <summary>The region scrolls up; with the region the whole screen, its top lines go into the history.</summary>
    void ScrollUp(int n)
    {
        if (_top == 0 && _bottom == Rows - 1) Buffer.PushLines(Math.Min(n, Rows), Blank);
        else Buffer.Rotate(_top, _bottom, n, Blank);
        _lastY = -1;
    }

    void ScrollDown(int n)
    {
        Buffer.Rotate(_top, _bottom, -n, Blank);
        _lastY = -1;
    }

    void TabForward(int n)
    {
        for (var i = 0; i < n && CursorX < Columns - 1; i++)
        {
            CursorX++;
            while (CursorX < Columns - 1 && !_tabs[CursorX]) CursorX++;
        }
        _wrapPending = false;
    }

    void TabBackward(int n)
    {
        for (var i = 0; i < n && CursorX > 0; i++)
        {
            CursorX--;
            while (CursorX > 0 && !_tabs[CursorX]) CursorX--;
        }
        _wrapPending = false;
    }

    void ResetTabs(int from)
    {
        for (var x = from; x < _tabs.Length; x++) _tabs[x] = x % 8 == 0 && x > 0;
    }

    void SaveCursor() => Buffer.Saved = new SavedCursor(CursorX, CursorY, _pen, _wrapPending, OriginMode, _g0Graphics, _g1Graphics, _shiftOut);

    void RestoreCursor()
    {
        if (Buffer.Saved is not { } s)
        {
            (CursorX, CursorY, _pen, _wrapPending, OriginMode) = (0, 0, default, false, false);
            return;
        }
        (CursorX, CursorY) = (Math.Min(s.X, Columns - 1), Math.Min(s.Y, Rows - 1));
        (_pen, _wrapPending, OriginMode, _g0Graphics, _g1Graphics, _shiftOut) = (s.Pen, s.WrapPending, s.Origin, s.G0Graphics, s.G1Graphics, s.ShiftOut);
    }

    void FullReset()
    {
        SwitchScreen(alternate: false);
        _pen = default;
        (_top, _bottom) = (0, Rows - 1);
        (CursorX, CursorY, _wrapPending) = (0, 0, false);
        (_g0Graphics, _g1Graphics, _shiftOut) = (false, false, false);
        (CursorVisible, CursorShape, CursorBlink) = (true, CursorShape.Block, true);
        (ApplicationCursorKeys, ApplicationKeypad, BracketedPaste, MouseTracking, SgrMouse, FocusEvents) = (false, false, false, MouseTracking.None, false, false);
        (ReverseVideo, Autowrap, OriginMode, InsertMode, NewLineMode, SynchronizedOutput) = (false, true, false, false, false, false);
        _main.Saved = _alt.Saved = null;
        ResetTabs(0);
        for (var y = 0; y < Rows; y++) Buffer[y].Clear(Blank);
    }

    /// <summary>Drops the history above the screen (the view's Clear history): directly, not as ED 3, so output mid-sequence isn't cut.</summary>
    public void ClearScrollback() => _main.ClearScrollback();

    // ---- Resize ----

    /// <summary>A new grid size. No reflow: lines are cut or padded (see <see cref="TerminalBuffer.Resize"/>); the scroll region resets.</summary>
    public void Resize(int columns, int rows)
    {
        columns = Math.Max(2, columns);
        rows = Math.Max(1, rows);
        if (columns == Columns && rows == Rows) return;
        var alternate = IsAlternateScreen;
        var y = _main.Resize(columns, rows, alternate ? _main.Saved?.Y ?? 0 : CursorY, Blank);
        if (!alternate) CursorY = y;
        else if (_main.Saved is { } s) _main.Saved = s with { Y = y };
        var altY = _alt.Resize(columns, rows, alternate ? CursorY : 0, Blank);
        if (alternate) CursorY = altY;
        if (columns != Columns)
        {
            var old = _tabs.Length;
            Array.Resize(ref _tabs, columns);
            if (columns > old) ResetTabs(old);
        }
        (Columns, Rows) = (columns, rows);
        (_top, _bottom) = (0, rows - 1);
        CursorX = Math.Min(CursorX, columns - 1);
        CursorY = Math.Min(CursorY, rows - 1);
        _wrapPending = false;
        _lastY = -1;
    }

    void SwitchScreen(bool alternate)
    {
        var target = alternate ? _alt : _main;
        if (Buffer == target) return;
        Buffer = target;
        for (var y = 0; y < Rows; y++) Buffer[y].Version++; // the view shows other rows now
        _lastY = -1;
    }

    // ---- Text out (selection, find, links) ----

    /// <summary>A line's text, one entry of <paramref name="columns"/> per char giving the cell it came from (wide tails skipped, combining clusters expanded).</summary>
    public string LineText(TerminalRow row, List<int>? columns = null)
    {
        var sb = new StringBuilder(Columns);
        columns?.Clear();
        var cells = row.Cells;
        for (int x = 0, n = Math.Min(Columns, cells.Length); x < n; x++)
        {
            ref readonly var c = ref cells[x];
            if ((c.Flags & CellFlags.WideTail) != 0) continue;
            var start = sb.Length;
            if (c.Code == 0) sb.Append(' ');
            else if (c.Code < 0x10000) sb.Append((char)c.Code);
            else sb.Append(TextOf(c.Code));
            for (var k = start; k < sb.Length; k++) columns?.Add(x);
        }
        return sb.ToString();
    }

    /// <summary>
    /// The text from (<paramref name="fromLine"/>, <paramref name="fromColumn"/>) to (<paramref name="toLine"/>, <paramref name="toColumn"/>),
    /// both inclusive, lines given as absolute numbers (<see cref="TerminalBuffer.Dropped"/> + index). Wrapped lines join without a
    /// break; trailing blanks of each line are dropped.
    /// </summary>
    public string GetText(long fromLine, int fromColumn, long toLine, int toColumn)
    {
        if (fromLine > toLine || (fromLine == toLine && fromColumn > toColumn)) (fromLine, fromColumn, toLine, toColumn) = (toLine, toColumn, fromLine, fromColumn);
        var buffer = Buffer;
        var sb = new StringBuilder();
        for (var abs = Math.Max(fromLine, buffer.Dropped); abs <= toLine; abs++)
        {
            var index = (int)(abs - buffer.Dropped);
            if (index >= buffer.LineCount) break;
            var row = buffer.Line(index);
            var from = abs == fromLine ? fromColumn : 0;
            var to = Math.Min(abs == toLine ? Math.Min(toColumn, Columns - 1) : Columns - 1, row.Cells.Length - 1); // a history row may be narrower
            var lineStart = sb.Length;
            for (var x = Math.Max(0, from); x <= to; x++)
            {
                ref readonly var c = ref row.Cells[x];
                if ((c.Flags & CellFlags.WideTail) != 0) continue;
                sb.Append(c.Code == 0 ? " " : c.Code < 0x10000 ? ((char)c.Code).ToString() : TextOf(c.Code));
            }
            var wrapped = row.Wrapped && (to == Columns - 1 || to == row.Cells.Length - 1);
            if (!wrapped)
            {
                var end = sb.Length;
                while (end > lineStart && sb[end - 1] == ' ') end--;
                sb.Length = end;
                if (abs < toLine) sb.Append('\n');
            }
        }
        return sb.ToString();
    }

    /// <summary>The word around a column (letters, digits and the characters of paths and URLs), as start and end columns.</summary>
    public (int Start, int End) WordAt(TerminalRow row, int column)
    {
        var cells = row.Cells;
        var width = Math.Min(Columns, cells.Length);
        column = Math.Clamp(column, 0, width - 1);
        if (!IsWordCell(cells[column])) return (column, column);
        var (start, end) = (column, column);
        while (start > 0 && IsWordCell(cells[start - 1])) start--;
        while (end < width - 1 && IsWordCell(cells[end + 1])) end++;
        return (start, end);

        bool IsWordCell(in TerminalCell c) =>
            (c.Flags & CellFlags.WideTail) != 0 || c.Code >= ClusterBase ||
            (c.Code != 0 && (char.IsLetterOrDigit(TextOf(c.Code), 0) || c.Code is '_' or '-' or '.' or '/' or '\\' or '~' or ':' or '@' or '%' or '+' or '=' or '?' or '&' or '#'));
    }

    /// <summary>
    /// The next match of <paramref name="query"/> after (or, <paramref name="backwards"/>, before) the given position, searching the
    /// history and the screen and wrapping around once: absolute line, column and length in cells. Lines are searched one by one.
    /// </summary>
    // NOTE: a match across a wrapped line break isn't found; join wrapped lines before searching if that matters.
    public (long Line, int Column, int Length)? Find(string query, long fromLine, int fromColumn, bool backwards, bool matchCase = false)
    {
        if (query.Length == 0) return null;
        var buffer = Buffer;
        var count = buffer.LineCount;
        if (count == 0) return null;
        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var start = (int)Math.Clamp(fromLine - buffer.Dropped, 0, count - 1);
        List<int> columns = [];
        for (var step = 0; step <= count; step++)
        {
            var index = backwards ? ((start - step) % count + count) % count : (start + step) % count;
            var text = LineText(buffer.Line(index), columns);
            var hit = -1;
            if (step == 0)
            {
                // The starting line: the first match right of the column (forwards) or the last one left of it (backwards).
                for (var p = text.IndexOf(query, comparison); p >= 0; p = p + 1 < text.Length ? text.IndexOf(query, p + 1, comparison) : -1)
                {
                    if (backwards)
                    {
                        if (columns[p] >= fromColumn) break;
                        hit = p;
                    }
                    else if (columns[p] > fromColumn)
                    {
                        hit = p;
                        break;
                    }
                }
            }
            else hit = backwards ? text.LastIndexOf(query, comparison) : text.IndexOf(query, comparison);
            if (hit < 0) continue;
            var first = columns[hit];
            var last = columns[Math.Min(hit + query.Length - 1, columns.Count - 1)];
            var width = (buffer.Line(index).Cells[last].Flags & CellFlags.Wide) != 0 ? 2 : 1;
            return (buffer.Dropped + index, first, last - first + width);
        }
        return null;
    }
}
