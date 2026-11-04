using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Core.Terminal;

namespace PostFree.Desktop.Views;

// Keys, text, mouse (selection, links, reporting to the program), clipboard and find.
public sealed partial class TerminalView
{
    enum SelectMode { Cell, Word, Line }

    (long Line, int Column) _anchor;
    ((long Line, int Column) Start, (long Line, int Column) End)? _selection;
    SelectMode _selectMode;
    bool _selecting;
    (long Line, int Column, int Length)? _match;
    (long Line, int From, int To, string Uri)? _hover;
    TerminalMouseButton? _mouseButton;
    (int Column, int Row) _lastMouseCell = (-1, -1);
    KeyModifiers _modifiers;

    public bool HasSelection => _selection is not null;

    RowOverlay Overlay(long line, int columns)
    {
        int sf = -1, st = -1, mf = -1, mt = -1, lf = -1, lt = -1;
        if (_selection is var ((sl, sc), (el, ec)) && line >= sl && line <= el)
            (sf, st) = (line == sl ? sc : 0, line == el ? ec : columns - 1);
        if (_match is { } m && m.Line == line) (mf, mt) = (m.Column, m.Column + m.Length - 1);
        if (_hover is { } h && h.Line == line) (lf, lt) = (h.From, h.To);
        return new RowOverlay(sf, st, mf, mt, lf, lt);
    }

    // ---- Keyboard ----

    static TerminalModifiers Mods(KeyModifiers m) =>
        (m.HasFlag(KeyModifiers.Shift) ? TerminalModifiers.Shift : 0) | (m.HasFlag(KeyModifiers.Alt) ? TerminalModifiers.Alt : 0) |
        (m.HasFlag(KeyModifiers.Control) ? TerminalModifiers.Control : 0);

    static TerminalKey Map(Key key) => key switch
    {
        Key.Enter => TerminalKey.Enter,
        Key.Tab => TerminalKey.Tab,
        Key.Back => TerminalKey.Backspace,
        Key.Escape => TerminalKey.Escape,
        Key.Up => TerminalKey.Up,
        Key.Down => TerminalKey.Down,
        Key.Left => TerminalKey.Left,
        Key.Right => TerminalKey.Right,
        Key.Home => TerminalKey.Home,
        Key.End => TerminalKey.End,
        Key.Insert => TerminalKey.Insert,
        Key.Delete => TerminalKey.Delete,
        Key.PageUp => TerminalKey.PageUp,
        Key.PageDown => TerminalKey.PageDown,
        >= Key.F1 and <= Key.F12 => TerminalKey.F1 + (key - Key.F1),
        _ => TerminalKey.None,
    };

    /// <summary>The character a key with Ctrl / Alt stands for: the layout's symbol, else the US key (Ctrl turns symbols into control codes).</summary>
    static char? CharOf(KeyEventArgs e)
    {
        if (e.KeySymbol is [var s] && s >= ' ' && s != '\x7f') return s;
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        return e.Key switch
        {
            >= Key.A and <= Key.Z => (char)((shift ? 'A' : 'a') + (e.Key - Key.A)),
            >= Key.D0 and <= Key.D9 => (char)('0' + (e.Key - Key.D0)),
            Key.Space => ' ',
            Key.OemOpenBrackets => '[',
            Key.OemCloseBrackets => ']',
            Key.OemPipe or Key.OemBackslash => '\\',
            Key.OemMinus => shift ? '_' : '-',
            Key.OemPlus => '=',
            Key.OemQuestion => shift ? '?' : '/',
            Key.OemPeriod => '.',
            Key.OemComma => ',',
            Key.OemSemicolon => ';',
            Key.OemQuotes => '\'',
            Key.OemTilde => '`',
            _ => null,
        };
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || _session is not { } session) return;
        var m = e.KeyModifiers;
        var (ctrl, shift, alt, meta) = (m.HasFlag(KeyModifiers.Control), m.HasFlag(KeyModifiers.Shift), m.HasFlag(KeyModifiers.Alt), m.HasFlag(KeyModifiers.Meta));
        var mac = OperatingSystem.IsMacOS();
        var command = mac ? meta : ctrl && shift; // the terminal's own keys: Cmd on macOS, Ctrl+Shift elsewhere

        // The terminal's commands.
        if ((command && e.Key == Key.C) || (ctrl && !shift && e.Key == Key.Insert) || (ctrl && !shift && !alt && e.Key == Key.C && HasSelection && !mac))
        {
            _ = CopyAsync();
            e.Handled = true;
            return;
        }
        if ((command && e.Key == Key.V) || (shift && !ctrl && e.Key == Key.Insert) || (OperatingSystem.IsWindows() && ctrl && !shift && !alt && e.Key == Key.V))
        {
            _ = PasteAsync();
            e.Handled = true;
            return;
        }
        if (command && e.Key == Key.F)
        {
            FindRequested?.Invoke();
            e.Handled = true;
            return;
        }
        if (command && e.Key == Key.A)
        {
            SelectAll();
            e.Handled = true;
            return;
        }
        if (shift && !ctrl && e.Key is Key.PageUp or Key.PageDown)
        {
            ScrollBy(e.Key == Key.PageUp ? _visibleRows - 1 : -(_visibleRows - 1));
            e.Handled = true;
            return;
        }
        if ((mac ? meta : ctrl) && !shift && e.Key is Key.OemPlus or Key.Add or Key.OemMinus or Key.Subtract or Key.D0 or Key.NumPad0)
        {
            Zoom(e.Key is Key.OemPlus or Key.Add ? 1 : e.Key is Key.OemMinus or Key.Subtract ? -1 : 0);
            e.Handled = true;
            return;
        }

        // The app's shortcuts keep working: Cmd on macOS; Ctrl+Shift+letter / digit / `; Ctrl+1…9; Ctrl+PageUp / PageDown (Ctrl+Tab is the window's).
        if (mac && meta) return;
        if (ctrl && shift && e.Key is (>= Key.A and <= Key.Z) or (>= Key.D0 and <= Key.D9) or Key.OemTilde) return;
        if (ctrl && !alt && e.Key is >= Key.D1 and <= Key.D9) return;
        if (ctrl && e.Key is Key.Tab or Key.PageUp or Key.PageDown) return;

        var mods = Mods(m);
        var key = Map(e.Key);
        if (key != TerminalKey.None)
        {
            bool applicationCursor;
            lock (session.Sync) applicationCursor = session.Emulator.ApplicationCursorKeys;
            Send(TerminalInput.Key(key, mods, applicationCursor));
            e.Handled = true;
            return;
        }
        // Ctrl+letter, Alt+key (Meta). Ctrl+Alt together is AltGr on Windows: its character comes as text input.
        if ((ctrl || alt) && !(ctrl && alt && OperatingSystem.IsWindows()) && CharOf(e) is { } c && TerminalInput.Char(c, mods) is { } text)
        {
            Send(text);
            e.Handled = true;
        }
    }

    // NOTE: no TextInputMethodClient, so an IME commits text here but has no composition window over the cursor; add a client
    // (Avalonia's TextInputMethodClientRequested) when CJK input matters.
    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (e.Handled || _session is null || string.IsNullOrEmpty(e.Text)) return;
        Send(e.Text);
        e.Handled = true;
    }

    /// <summary>Input to the program: the view goes back to the live screen and the selection is dropped, as in other terminals.</summary>
    void Send(string? text)
    {
        if (text is null || _session is not { } session) return;
        session.Send(text);
        if (_selection is not null || _scrollOffset != 0)
        {
            _selection = null;
            ScrollToBottom();
            RequestFrame();
        }
        StartBlink();
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        StartBlink();
        FocusReport(true);
        RequestFrame();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        _blink.Stop();
        _cursor.Opacity = 1;
        FocusReport(false);
        RequestFrame();
    }

    void FocusReport(bool focused)
    {
        if (_session is not { } session) return;
        bool wanted;
        lock (session.Sync) wanted = session.Emulator.FocusEvents;
        if (wanted) session.Send(TerminalInput.Focus(focused));
    }

    // ---- Mouse ----

    /// <summary>The program asked for mouse events and Shift isn't held (Shift selects text anyway).</summary>
    bool Reporting(KeyModifiers modifiers, out bool sgr, out MouseTracking tracking)
    {
        (sgr, tracking) = (false, MouseTracking.None);
        if (_session is not { } session || modifiers.HasFlag(KeyModifiers.Shift)) return false;
        lock (session.Sync) (sgr, tracking) = (session.Emulator.SgrMouse, session.Emulator.MouseTracking);
        return tracking != MouseTracking.None;
    }

    void SendMouse(TerminalMouseButton button, Point p, KeyModifiers modifiers, bool release, bool motion, bool sgr)
    {
        if (_session is not { } session) return;
        (int Column, int Row) cell;
        lock (session.Sync) cell = ScreenCellAt(p, session.Emulator);
        if (motion && cell == _lastMouseCell) return;
        _lastMouseCell = cell;
        if (TerminalInput.Mouse(button, cell.Column, cell.Row, Mods(modifiers), release, motion, sgr) is { } text) session.Send(text);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        _modifiers = e.KeyModifiers;
        Focus();
        if (_session is not { } session) return;
        var point = e.GetCurrentPoint(this);
        if (Reporting(e.KeyModifiers, out var sgr, out _))
        {
            var button = point.Properties.PointerUpdateKind switch
            {
                PointerUpdateKind.MiddleButtonPressed => TerminalMouseButton.Middle,
                PointerUpdateKind.RightButtonPressed => TerminalMouseButton.Right,
                _ => TerminalMouseButton.Left,
            };
            _mouseButton = button;
            _lastMouseCell = (-1, -1);
            SendMouse(button, point.Position, e.KeyModifiers, release: false, motion: false, sgr);
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;
        if (e.KeyModifiers.HasFlag(ShortcutKeys.CommandModifier) && _hover is { } link)
        {
            OpenLink(link.Uri);
            e.Handled = true;
            return;
        }
        (long Line, int Column) cell;
        lock (session.Sync) cell = CellAt(point.Position, session.Emulator);
        _selectMode = e.ClickCount switch { 2 => SelectMode.Word, >= 3 => SelectMode.Line, _ => SelectMode.Cell };
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _selection is { } current && e.ClickCount == 1) _anchor = current.Start;
        else _anchor = cell;
        Select(cell, session);
        if (_selectMode == SelectMode.Cell && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)) _selection = null; // a click without a drag selects nothing
        _selecting = true;
        e.Pointer.Capture(this);
        RequestFrame();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _modifiers = e.KeyModifiers;
        if (_session is not { } session) return;
        var p = e.GetPosition(this);
        if (Reporting(e.KeyModifiers, out var sgr, out var tracking) && (_mouseButton is not null || tracking == MouseTracking.Motion))
        {
            if (tracking is MouseTracking.Drag or MouseTracking.Motion)
                SendMouse(_mouseButton ?? TerminalMouseButton.None, p, e.KeyModifiers, release: false, motion: true, sgr);
            return;
        }
        if (_selecting)
        {
            if (p.Y < 0) ScrollBy(1);
            else if (p.Y > Bounds.Height) ScrollBy(-1);
            (long Line, int Column) cell;
            lock (session.Sync) cell = CellAt(p, session.Emulator);
            Select(cell, session);
            RequestFrame();
            return;
        }
        UpdateHover(p, session);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_mouseButton is { } button)
        {
            _mouseButton = null;
            if (Reporting(e.KeyModifiers, out var sgr, out _)) SendMouse(button, e.GetPosition(this), e.KeyModifiers, release: true, motion: false, sgr);
            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }
        if (!_selecting) return;
        _selecting = false;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_session is not { } session || e.Delta.Y == 0) return;
        var up = e.Delta.Y > 0;
        var notches = Math.Max(1, (int)Math.Round(Math.Abs(e.Delta.Y)));
        e.Handled = true;
        if (e.KeyModifiers.HasFlag(ShortcutKeys.CommandModifier))
        {
            Zoom(up ? 1 : -1);
            return;
        }
        if (Reporting(e.KeyModifiers, out var sgr, out _))
        {
            for (var i = 0; i < notches; i++)
            {
                _lastMouseCell = (-1, -1);
                SendMouse(up ? TerminalMouseButton.WheelUp : TerminalMouseButton.WheelDown, e.GetPosition(this), e.KeyModifiers, false, false, sgr);
            }
            return;
        }
        bool alternate, applicationCursor;
        lock (session.Sync) (alternate, applicationCursor) = (session.Emulator.IsAlternateScreen, session.Emulator.ApplicationCursorKeys);
        if (alternate) // a full-screen program without mouse support (less, man): the wheel moves its cursor, as in xterm
        {
            var key = TerminalInput.Key(up ? TerminalKey.Up : TerminalKey.Down, TerminalModifiers.None, applicationCursor);
            for (var i = 0; i < notches * 3; i++) session.Send(key!);
            return;
        }
        ScrollBy((up ? 3 : -3) * notches);
    }

    void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (Reporting(_modifiers, out _, out _)) e.Handled = true; // the right button belongs to the program
    }

    // ---- Selection ----

    void Select((long Line, int Column) to, TerminalSession session)
    {
        var (a, b) = to.Line < _anchor.Line || (to.Line == _anchor.Line && to.Column < _anchor.Column) ? (to, _anchor) : (_anchor, to);
        lock (session.Sync)
        {
            var emu = session.Emulator;
            var buffer = emu.Buffer;
            switch (_selectMode)
            {
                case SelectMode.Word:
                    if (Row(buffer, a.Line) is { } first) a = (a.Line, emu.WordAt(first, a.Column).Start);
                    if (Row(buffer, b.Line) is { } last) b = (b.Line, emu.WordAt(last, b.Column).End);
                    break;
                case SelectMode.Line:
                    (a, b) = ((a.Line, 0), (b.Line, emu.Columns - 1));
                    break;
            }
        }
        _selection = (a, b);
    }

    static TerminalRow? Row(TerminalBuffer buffer, long line)
    {
        var index = line - buffer.Dropped;
        return index >= 0 && index < buffer.LineCount ? buffer.Line((int)index) : null;
    }

    public void SelectAll()
    {
        if (_session is not { } session) return;
        lock (session.Sync)
        {
            var buffer = session.Emulator.Buffer;
            _selection = ((buffer.Dropped, 0), (buffer.Dropped + buffer.LineCount - 1, session.Emulator.Columns - 1));
        }
        RequestFrame();
    }

    public string SelectedText()
    {
        if (_session is not { } session || _selection is not var ((sl, sc), (el, ec))) return "";
        lock (session.Sync) return session.Emulator.GetText(sl, sc, el, ec);
    }

    public async Task CopyAsync()
    {
        var text = SelectedText();
        if (text.Length == 0) return;
        await Ui.CopyTextAsync(text);
        _selection = null;
        RequestFrame();
    }

    public async Task PasteAsync()
    {
        if (_session is not { } session || await Ui.GetClipboardTextAsync() is not { Length: > 0 } text) return;
        bool bracketed;
        lock (session.Sync) bracketed = session.Emulator.BracketedPaste;
        Send(TerminalInput.Paste(text, bracketed));
    }

    /// <summary>Clears the history above the screen (the screen itself stays, so the prompt does).</summary>
    public void ClearHistory()
    {
        if (_session is not { } session) return;
        lock (session.Sync) session.Emulator.ClearScrollback();
        (_scrollOffset, _selection, _match) = (0, null, null);
        RequestFrame();
    }

    // ---- Links ----

    void UpdateHover(Point p, TerminalSession session)
    {
        (long Line, int From, int To, string Uri)? hover = null;
        lock (session.Sync)
        {
            var emu = session.Emulator;
            var (line, column) = CellAt(p, emu);
            if (p.Y >= Padding && p.Y < Padding + _visibleRows * _cellHeight && Row(emu.Buffer, line) is { } row)
            {
                var cells = row.Cells;
                if (column < cells.Length && cells[column].Link is var id and > 0 && emu.LinkUri(id) is { } uri)
                {
                    var (from, to) = (column, column);
                    while (from > 0 && cells[from - 1].Link == id) from--;
                    while (to < Math.Min(emu.Columns, cells.Length) - 1 && cells[to + 1].Link == id) to++;
                    hover = (line, from, to, uri);
                }
                else
                {
                    List<int> columns = [];
                    var text = emu.LineText(row, columns);
                    var at = columns.IndexOf(column);
                    if (at >= 0 && TerminalText.UrlAt(text, at) is var (start, length))
                        hover = (line, columns[start], columns[start + length - 1], text.Substring(start, length));
                }
            }
        }
        if (hover == _hover) return;
        _hover = hover;
        Cursor = new Cursor(hover is null ? StandardCursorType.Ibeam : StandardCursorType.Hand);
        ToolTip.SetTip(this, hover is { } h ? $"{h.Uri}\n{(OperatingSystem.IsMacOS() ? "Cmd" : "Ctrl")}+Click to open" : null);
        RequestFrame();
    }

    /// <summary>Opens web and mail links only: a program's OSC 8 link could name anything (a local file to run).</summary>
    void OpenLink(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https" or "mailto" or "ftp")) return;
        _ = TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(u);
    }

    // ---- Find ----

    /// <summary>The next (or, <paramref name="backwards"/>, previous) match in the screen and history, searched on the pool; scrolls to it.</summary>
    public async Task<bool> FindAsync(string query, bool backwards)
    {
        if (_session is not { } session || query.Length == 0)
        {
            ClearFind();
            return false;
        }
        long line;
        int column;
        if (_match is { } m) (line, column) = (m.Line, m.Column);
        else
        {
            lock (session.Sync) line = session.Emulator.Buffer.Dropped + session.Emulator.Buffer.LineCount - 1;
            (column, backwards) = (int.MaxValue, true); // the first search goes up from the bottom: the latest output first
        }
        var found = await Task.Run(() =>
        {
            lock (session.Sync) return session.Emulator.Find(query, line, column, backwards);
        });
        _match = found;
        if (found is { } hit) ScrollToLine(hit.Line, session);
        RequestFrame();
        return found is not null;
    }

    /// <summary>Starts the next search from the bottom again (the query changed).</summary>
    public void ClearFind()
    {
        _match = null;
        RequestFrame();
    }

    void ScrollToLine(long line, TerminalSession session)
    {
        lock (session.Sync)
        {
            var emu = session.Emulator;
            var buffer = emu.Buffer;
            var index = (int)(line - buffer.Dropped);
            var top = buffer.LineCount - emu.Rows - _scrollOffset;
            if (index >= top && index < top + _visibleRows) return;
            _scrollOffset = Math.Clamp(buffer.LineCount - emu.Rows - index + _visibleRows / 2, 0, buffer.ScrollbackCount);
        }
    }
}
