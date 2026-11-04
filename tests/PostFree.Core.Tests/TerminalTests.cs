using System.Diagnostics;
using System.Globalization;
using System.Text;
using PostFree.Core.Terminal;

namespace PostFree.Core.Tests;

/// <summary>The terminal emulator fed byte sequences (SGR, cursor movement, erase, wrap, UTF-8 split anywhere, scroll regions, the
/// alternate screen, modes and replies), key encoding, the session's threading, and a real local shell on Windows.</summary>
public sealed class TerminalTests
{
    static TerminalEmulator Term(int columns = 20, int rows = 5, int scrollback = 100) => new(columns, rows, scrollback);

    static string Row(TerminalEmulator t, int y) => t.LineText(t.Buffer[y]).TrimEnd();

    static string Screen(TerminalEmulator t) => string.Join("\n", Enumerable.Range(0, t.Rows).Select(y => Row(t, y))).TrimEnd('\n');

    static TerminalCell Cell(TerminalEmulator t, int x, int y) => t.Buffer[y].Cells[x];

    [Fact]
    public void Prints_text_and_moves_on_cr_lf()
    {
        var t = Term();
        t.Feed("hello\r\nworld");
        Assert.Equal("hello\nworld", Screen(t));
        Assert.Equal((5, 1), (t.CursorX, t.CursorY));
    }

    [Fact]
    public void Sgr_sets_attributes_and_16_256_and_true_colours()
    {
        var t = Term();
        t.Feed("\e[1;3;4;31mA\e[0mB\e[38;5;196;48;2;1;2;3mC\e[38:2::10:20:30mD\e[38:5:42mE\e[7;9;2mF\e[22;27;29mG\e[94;101mH");
        Assert.Equal(CellFlags.Bold | CellFlags.Italic | CellFlags.Underline, Cell(t, 0, 0).Flags);
        Assert.Equal(TerminalColor.Palette(1), Cell(t, 0, 0).Foreground);
        Assert.Equal((CellFlags.None, TerminalColor.Default), (Cell(t, 1, 0).Flags, Cell(t, 1, 0).Foreground));
        Assert.Equal((TerminalColor.Palette(196), TerminalColor.Rgb(1, 2, 3)), (Cell(t, 2, 0).Foreground, Cell(t, 2, 0).Background));
        Assert.Equal(TerminalColor.Rgb(10, 20, 30), Cell(t, 3, 0).Foreground);
        Assert.Equal(TerminalColor.Palette(42), Cell(t, 4, 0).Foreground);
        Assert.Equal(CellFlags.Inverse | CellFlags.Strikethrough | CellFlags.Dim, Cell(t, 5, 0).Flags);
        Assert.Equal(CellFlags.None, Cell(t, 6, 0).Flags);
        Assert.Equal((TerminalColor.Palette(12), TerminalColor.Palette(9)), (Cell(t, 7, 0).Foreground, Cell(t, 7, 0).Background));
        Assert.Equal(0xFF0000, TerminalColor.XtermRgb(196));
        Assert.Equal(0x080808, TerminalColor.XtermRgb(232));
    }

    [Fact]
    public void Cursor_moves_clamp_and_report_their_position()
    {
        var t = Term(10, 5);
        List<string> replies = [];
        t.Reply = replies.Add;
        t.Feed("\e[3;4H"); // row 3, column 4
        Assert.Equal((3, 2), (t.CursorX, t.CursorY));
        t.Feed("\e[2A\e[5C\e[1B\e[2D");
        Assert.Equal((6, 1), (t.CursorX, t.CursorY));
        t.Feed("\e[99;99H\e[6n");
        Assert.Equal((9, 4), (t.CursorX, t.CursorY));
        t.Feed("\e[G\e[d\e[5n\e[c\e[>c\e[18t");
        Assert.Equal((0, 0), (t.CursorX, t.CursorY));
        Assert.Equal(["\e[5;10R", "\e[0n", "\e[?62;22c", "\e[>0;10;1c", "\e[8;5;10t"], replies);
    }

    [Fact]
    public void Erases_lines_and_the_display()
    {
        var t = Term(5, 3);
        t.Feed("abcde\r\nfghij\r\nklmno");
        t.Feed("\e[2;3H\e[K");
        Assert.Equal("abcde\nfg\nklmno", Screen(t));
        t.Feed("\e[1K");
        Assert.Equal("abcde\n\nklmno", Screen(t));
        t.Feed("\e[1;3H\e[J");
        Assert.Equal("ab", Screen(t));
        t.Feed("\e[2J");
        Assert.Equal("", Screen(t));
        t.Feed("\e[41m\e[2K"); // erase fills with the current background (BCE)
        Assert.Equal(TerminalColor.Palette(1), Cell(t, 4, 0).Background);
    }

    [Fact]
    public void Autowrap_defers_the_wrap_and_marks_wrapped_rows()
    {
        var t = Term(5, 3);
        t.Feed("12345");
        Assert.Equal((4, 0), (t.CursorX, t.CursorY)); // pending wrap: still on the last column
        t.Feed("\r\nx");
        Assert.Equal("12345\nx", Screen(t)); // no blank line in between
        Assert.False(t.Buffer[0].Wrapped);
        t.Feed("\e[H\e[2J1234567");
        Assert.Equal("12345\n67", Screen(t));
        Assert.True(t.Buffer[0].Wrapped);
        Assert.Equal("1234567", t.GetText(t.Buffer.Dropped + t.Buffer.ScrollbackCount, 0, t.Buffer.Dropped + t.Buffer.ScrollbackCount + 1, 4));

        t.Feed("\e[?7l\e[H\e[2Jabcdefg"); // autowrap off: the rest overwrites the last column
        Assert.Equal("abcdg", Screen(t));
    }

    [Fact]
    public void Utf8_split_anywhere_and_wide_and_combining_characters()
    {
        var t = Term(10, 2);
        var bytes = Encoding.UTF8.GetBytes("é€😀中e\u0301x");
        foreach (var b in bytes) t.Feed([b]); // one byte at a time
        Assert.Equal("é€😀中éx".Normalize(NormalizationForm.FormD), Row(t, 0).Normalize(NormalizationForm.FormD));
        Assert.Equal('é', Cell(t, 0, 0).Code);
        Assert.Equal(0x1F600, Cell(t, 2, 0).Code);
        Assert.Equal(CellFlags.Wide, Cell(t, 2, 0).Flags);
        Assert.Equal(CellFlags.WideTail, Cell(t, 3, 0).Flags);
        Assert.Equal(CellFlags.Wide, Cell(t, 4, 0).Flags); // 中
        Assert.Equal("e\u0301", t.TextOf(Cell(t, 6, 0).Code));
        Assert.Equal(8, t.CursorX);

        t.Feed("\e[1;4Hz"); // over the right half of 😀: its left half is blanked
        Assert.Equal(0, Cell(t, 2, 0).Code);
        Assert.Equal('z', Cell(t, 3, 0).Code);

        t.Feed([0xE2, 0x82]); // a cut sequence followed by ASCII: a replacement character, then the ASCII
        t.Feed("\r\nA");
        Assert.Equal('A', Cell(t, 0, 1).Code);
    }

    [Fact]
    public void Scroll_region_scrolls_only_its_rows()
    {
        var t = Term(5, 5);
        t.Feed("1\r\n2\r\n3\r\n4\r\n5");
        t.Feed("\e[2;4r"); // rows 2-4
        t.Feed("\e[4;1H\nX");
        Assert.Equal("1\n3\n4\nX\n5", Screen(t));
        Assert.Equal(0, t.Buffer.ScrollbackCount); // a partial region never feeds the history
        t.Feed("\e[2;1H\eMY"); // reverse index at the top margin scrolls the region down
        Assert.Equal("1\nY\n3\n4\n5", Screen(t));
        t.Feed("\e[r\e[5;1H\nZ");
        Assert.Equal("Y\n3\n4\n5\nZ", Screen(t));
        Assert.Equal(1, t.Buffer.ScrollbackCount);
    }

    [Fact]
    public void Scrollback_keeps_lines_up_to_its_cap_and_reuses_rows()
    {
        var t = Term(10, 3, scrollback: 4);
        for (var i = 0; i < 10; i++) t.Feed($"line {i}\r\n");
        Assert.Equal(4, t.Buffer.ScrollbackCount);
        Assert.Equal(4, t.Buffer.Dropped); // 10 lines + 1 empty, 3 on screen, 4 kept: 4 fell off
        Assert.Equal("line 4", t.LineText(t.Buffer.Line(0)).TrimEnd());
        Assert.Equal(8, t.Buffer.Pushed);
        t.Feed("\e[3J");
        Assert.Equal(0, t.Buffer.ScrollbackCount);
        Assert.Equal("line 8\nline 9", Screen(t));
    }

    [Fact]
    public void Alternate_screen_keeps_the_main_screen_and_cursor()
    {
        var t = Term(10, 3);
        t.Feed("shell$ \e[1;31m");
        t.Feed("\e[?1049h");
        Assert.True(t.IsAlternateScreen);
        Assert.Equal("", Screen(t));
        t.Feed("\e[0mfull screen\r\n\r\n\r\n\r\n");
        Assert.Equal(0, t.Buffer.ScrollbackCount);
        t.Feed("\e[?1049l");
        Assert.False(t.IsAlternateScreen);
        Assert.Equal("shell$", Screen(t));
        Assert.Equal((7, 0), (t.CursorX, t.CursorY));
        t.Feed("x");
        Assert.Equal(TerminalColor.Palette(1), Cell(t, 7, 0).Foreground); // the pen came back too
    }

    [Fact]
    public void Inserts_and_deletes_characters_and_lines()
    {
        var t = Term(6, 4);
        t.Feed("abcdef\e[1;3H\e[2@");
        Assert.Equal("ab  cd", Row(t, 0));
        t.Feed("\e[2P");
        Assert.Equal("abcd", Row(t, 0));
        t.Feed("\e[1;2H\e[2X");
        Assert.Equal("a  d", Row(t, 0));
        t.Feed("\e[2;1H1\r\n2\r\n3\e[2;1H\e[L");
        Assert.Equal("a  d\n\n1\n2", Screen(t));
        t.Feed("\e[M\e[M");
        Assert.Equal("a  d\n2", Screen(t));
        t.Feed("\e[4h\e[1;1HXY\e[4l"); // insert mode
        Assert.Equal("XYa  d", Row(t, 0));
    }

    [Fact]
    public void Tab_stops_default_every_8_and_can_be_set_and_cleared()
    {
        var t = Term(30, 2);
        t.Feed("\tA");
        Assert.Equal(9, t.CursorX);
        t.Feed("\e[3g\e[1;5H\eH\r\tB");
        Assert.Equal(5, t.CursorX);
        t.Feed("\e[Z");
        Assert.Equal(4, t.CursorX);
    }

    [Fact]
    public void Saves_and_restores_the_cursor_and_its_pen()
    {
        var t = Term();
        t.Feed("\e[2;3H\e[32m\e7\e[5;5H\e[0m\e8x");
        Assert.Equal((3, 1), (t.CursorX, t.CursorY));
        Assert.Equal(TerminalColor.Palette(2), Cell(t, 2, 1).Foreground);
        t.Feed("\e[1;1H\e[s\e[3;3H\e[u");
        Assert.Equal((0, 0), (t.CursorX, t.CursorY));
    }

    [Fact]
    public void Osc_sets_the_title_and_hyperlinks_and_strings_are_skipped()
    {
        var t = Term();
        List<string> titles = [];
        t.TitleChanged = titles.Add;
        t.Feed("\e]0;first\a\e]2;second\e\\");
        Assert.Equal(["first", "second"], titles);
        Assert.Equal("second", t.Title);

        t.Feed("\e]8;;https://example.com/a\e\\link\e]8;;\e\\ plain");
        Assert.Equal("https://example.com/a", t.LinkUri(Cell(t, 0, 0).Link));
        Assert.Equal(0, Cell(t, 5, 0).Link);

        t.Feed("\r\n\eP1$r0m\e\\\e_apc\e\\\e^pm\e\\ok"); // DCS, APC and PM strings: nothing printed
        Assert.Equal("ok", Row(t, 1));

        List<string> replies = [];
        t.Reply = replies.Add;
        t.DefaultBackgroundRgb = 0x102030;
        t.Feed("\e]11;?\a");
        Assert.Equal("\e]11;rgb:1010/2020/3030\e\\", Assert.Single(replies));
    }

    [Fact]
    public void Dec_modes_and_reports()
    {
        var t = Term();
        t.Feed("\e[?1h\e[?2004h\e[?1002h\e[?1006h\e[?1004h\e[?25l\e[5 q");
        Assert.True(t.ApplicationCursorKeys && t.BracketedPaste && t.SgrMouse && t.FocusEvents);
        Assert.Equal(MouseTracking.Drag, t.MouseTracking);
        Assert.False(t.CursorVisible);
        Assert.Equal((CursorShape.Bar, true), (t.CursorShape, t.CursorBlink));
        List<string> replies = [];
        t.Reply = replies.Add;
        t.Feed("\e[?2004$p\e[?9999$p");
        Assert.Equal(["\e[?2004;1$y", "\e[?9999;0$y"], replies);
        t.Feed("\e[?1l\e[?1002l\e[?25h");
        Assert.False(t.ApplicationCursorKeys);
        Assert.Equal(MouseTracking.None, t.MouseTracking);
        Assert.True(t.CursorVisible);
    }

    [Fact]
    public void Dec_line_drawing_charset()
    {
        var t = Term();
        t.Feed("\e(0lqqk\e(Bq");
        Assert.Equal("┌──┐q", Row(t, 0));
        t.Feed("\r\n\x0e"); // SO with G1 = ASCII: unchanged
        t.Feed("x\x0f");
        Assert.Equal("x", Row(t, 1));
    }

    [Fact]
    public void Resize_moves_lines_into_the_history_and_back()
    {
        var t = Term(10, 4);
        t.Feed("a\r\nb\r\nc\r\nd");
        t.Resize(10, 2); // the cursor's line stays on screen; the top lines go into the history
        Assert.Equal("c\nd", Screen(t));
        Assert.Equal((1, 1), (t.CursorX, t.CursorY));
        Assert.Equal(2, t.Buffer.ScrollbackCount);
        t.Resize(10, 4);
        Assert.Equal("a\nb\nc\nd", Screen(t));
        Assert.Equal(3, t.CursorY);
        t.Resize(3, 4); // narrower: cut, no reflow
        t.Feed("\e[1;1Hxyzw");
        Assert.Equal("xyz", Row(t, 0));
        t.Resize(6, 4);
        Assert.Equal("xyz", Row(t, 0).TrimEnd()); // nothing stale comes back
        Assert.Equal("w", Row(t, 1));

        // History rows keep their width (a resize costs the screen only); reading them past it gives blanks.
        var h = Term(4, 2);
        h.Feed("abcd\r\nefgh\r\nij");
        h.Resize(8, 2);
        Assert.Equal(4, h.Buffer.Line(0).Cells.Length);
        Assert.Equal("abcd\nefgh\nij", h.GetText(h.Buffer.Dropped, 0, h.Buffer.Dropped + 2, 7));
        Assert.Equal((0, 3), h.WordAt(h.Buffer.Line(0), 6));
        Assert.Null(h.Find("zz", 0, 0, backwards: false));
    }

    [Fact]
    public void Row_versions_move_only_for_changed_rows()
    {
        var t = Term(10, 4);
        t.Feed("a\r\nb\r\nc");
        var before = Enumerable.Range(0, 4).Select(y => (t.Buffer[y], t.Buffer[y].Version)).ToArray();
        t.Feed("\e[2;1Hx");
        var changed = Enumerable.Range(0, 4).Where(y => !ReferenceEquals(t.Buffer[y], before[y].Item1) || t.Buffer[y].Version != before[y].Version).ToArray();
        Assert.Equal([1], changed);
    }

    [Fact]
    public void Finds_text_in_the_history_and_selects_words()
    {
        var t = Term(20, 3, scrollback: 50);
        for (var i = 0; i < 10; i++) t.Feed($"row {i} needle\r\n");
        var first = t.Find("NEEDLE", t.Buffer.Dropped, -1, backwards: false);
        Assert.Equal((t.Buffer.Dropped + 0, 6, 6), first);
        var next = t.Find("needle", first!.Value.Line, first.Value.Column, backwards: false);
        Assert.Equal(first.Value.Line + 1, next!.Value.Line);
        var last = t.Find("needle", first.Value.Line, first.Value.Column, backwards: true); // wraps around to the end
        Assert.Equal(t.Buffer.Dropped + 9, last!.Value.Line);
        Assert.Null(t.Find("absent", 0, 0, backwards: false));
        Assert.Equal((6, 11), t.WordAt(t.Buffer.Line(0), 8));
        Assert.Equal((9, 18), TerminalText.UrlAt("see: (at https://a.io/x?q=1).", 12));
        Assert.Equal((0, 35), TerminalText.UrlAt("https://en.wikipedia.org/wiki/F_(x)", 3));
        Assert.Null(TerminalText.UrlAt("no link here", 3));
    }

    [Fact]
    public void Keys_encode_as_xterm_does()
    {
        Assert.Equal("\e[A", TerminalInput.Key(TerminalKey.Up, TerminalModifiers.None, applicationCursor: false));
        Assert.Equal("\eOA", TerminalInput.Key(TerminalKey.Up, TerminalModifiers.None, applicationCursor: true));
        Assert.Equal("\e[1;5C", TerminalInput.Key(TerminalKey.Right, TerminalModifiers.Control, applicationCursor: true));
        Assert.Equal("\e[1;2H", TerminalInput.Key(TerminalKey.Home, TerminalModifiers.Shift, false));
        Assert.Equal("\e[3~", TerminalInput.Key(TerminalKey.Delete, TerminalModifiers.None, false));
        Assert.Equal("\e[5;3~", TerminalInput.Key(TerminalKey.PageUp, TerminalModifiers.Alt, false));
        Assert.Equal("\eOP", TerminalInput.Key(TerminalKey.F1, TerminalModifiers.None, false));
        Assert.Equal("\e[1;6Q", TerminalInput.Key(TerminalKey.F2, TerminalModifiers.Control | TerminalModifiers.Shift, false));
        Assert.Equal("\e[24~", TerminalInput.Key(TerminalKey.F12, TerminalModifiers.None, false));
        Assert.Equal("\e[15;2~", TerminalInput.Key(TerminalKey.F5, TerminalModifiers.Shift, false));
        Assert.Equal("\x7f", TerminalInput.Key(TerminalKey.Backspace, TerminalModifiers.None, false));
        Assert.Equal("\e\x7f", TerminalInput.Key(TerminalKey.Backspace, TerminalModifiers.Alt, false));
        Assert.Equal("\e[Z", TerminalInput.Key(TerminalKey.Tab, TerminalModifiers.Shift, false));
        Assert.Equal("\r", TerminalInput.Key(TerminalKey.Enter, TerminalModifiers.None, false));

        Assert.Equal("\x03", TerminalInput.Char('c', TerminalModifiers.Control));
        Assert.Equal("\x01", TerminalInput.Char('A', TerminalModifiers.Control | TerminalModifiers.Shift));
        Assert.Equal("\0", TerminalInput.Char(' ', TerminalModifiers.Control));
        Assert.Equal("\e", TerminalInput.Char('[', TerminalModifiers.Control));
        Assert.Equal("\x1f", TerminalInput.Char('_', TerminalModifiers.Control));
        Assert.Equal("\eb", TerminalInput.Char('b', TerminalModifiers.Alt)); // Meta
        Assert.Equal("\e\x18", TerminalInput.Char('x', TerminalModifiers.Alt | TerminalModifiers.Control));
        Assert.Null(TerminalInput.Char('é', TerminalModifiers.Control));
        Assert.Null(TerminalInput.Char('a', TerminalModifiers.None));

        Assert.Equal("a\rb\r", TerminalInput.Paste("a\r\nb\n", bracketed: false));
        Assert.Equal("\e[200~x\rrm\e[201~", TerminalInput.Paste("x\nrm\e[201~", bracketed: true));
        Assert.Equal("\e[<0;3;2M", TerminalInput.Mouse(TerminalMouseButton.Left, 2, 1, TerminalModifiers.None, false, false, sgr: true));
        Assert.Equal("\e[<0;3;2m", TerminalInput.Mouse(TerminalMouseButton.Left, 2, 1, TerminalModifiers.None, true, false, sgr: true));
        Assert.Equal("\e[<64;1;1M", TerminalInput.Mouse(TerminalMouseButton.WheelUp, 0, 0, TerminalModifiers.None, false, false, sgr: true));
        Assert.Equal("\e[<48;1;1M", TerminalInput.Mouse(TerminalMouseButton.Left, 0, 0, TerminalModifiers.Control, false, motion: true, sgr: true));
        Assert.Equal("\e[M #!", TerminalInput.Mouse(TerminalMouseButton.Left, 2, 0, TerminalModifiers.None, false, false, sgr: false));
        Assert.Equal("\e[M##!", TerminalInput.Mouse(TerminalMouseButton.Left, 2, 0, TerminalModifiers.None, true, false, sgr: false));
        Assert.Null(TerminalInput.Mouse(TerminalMouseButton.Left, 200, 0, TerminalModifiers.None, false, false, sgr: false));
        Assert.Equal("\e[I", TerminalInput.Focus(true));
    }

    [Fact]
    public void Shell_profiles_merge_and_pick()
    {
        ShellProfile[] custom = [new("Mine", "/bin/mine", [])];
        ShellProfile[] detected = [new("bash", "/bin/bash", []), new("MINE", "/x", [])];
        var all = ShellProfiles.Merge(custom, detected);
        Assert.Equal(["Mine", "bash"], all.Select(p => p.Name));
        Assert.Equal("bash", ShellProfiles.Pick(all, "BASH")?.Name);
        Assert.Equal("Mine", ShellProfiles.Pick(all, "gone")?.Name);
        Assert.Equal("""C:\x\a.exe "b c" "d\"e" f\""", LocalPty.CommandLine(@"C:\x\a.exe", ["b c", "d\"e", @"f\"]));
    }

    /// <summary>An in-memory connection: what is written comes back as output (an echoing shell).</summary>
    sealed class EchoConnection : ITerminalConnection
    {
        readonly System.Threading.Channels.Channel<byte[]> _out = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        readonly TaskCompletionSource<int?> _exit = new();
        byte[]? _pending;
        int _offset;

        public List<TerminalSize> Sizes { get; } = [];
        public Task<int?> Completion => _exit.Task;

        public int Read(Span<byte> buffer)
        {
            if (_pending is null || _offset >= _pending.Length)
            {
                if (!_out.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult() || !_out.Reader.TryRead(out _pending)) return 0;
                _offset = 0;
            }
            var n = Math.Min(buffer.Length, _pending.Length - _offset);
            _pending.AsSpan(_offset, n).CopyTo(buffer);
            _offset += n;
            return n;
        }

        public void Write(ReadOnlySpan<byte> data)
        {
            if (data.SequenceEqual("exit\r"u8))
            {
                _exit.TrySetResult(3);
                _out.Writer.TryComplete();
                return;
            }
            _out.Writer.TryWrite(data.ToArray());
        }

        public void Resize(int columns, int rows) => Sizes.Add(new(columns, rows));

        public void Dispose() => _out.Writer.TryComplete();
    }

    [Fact]
    public async Task Session_parses_output_off_the_caller_and_reports_the_exit()
    {
        var connection = new EchoConnection();
        using var session = new TerminalSession(connection, new TerminalSize(20, 4));
        var changed = new TaskCompletionSource();
        var exited = new TaskCompletionSource<int?>();
        session.Changed += () =>
        {
            lock (session.Sync)
                if (session.Emulator.LineText(session.Emulator.Buffer[0]).StartsWith("hi", StringComparison.Ordinal)) changed.TrySetResult();
        };
        session.Exited += code => exited.TrySetResult(code);
        session.Start();
        session.Send("hi \e[6n"); // the device status reply goes back through the connection too
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        session.Resize(30, 5);
        Assert.Equal([new TerminalSize(30, 5)], connection.Sizes);
        session.Send("exit\r");
        Assert.Equal(3, await exited.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.True(session.HasExited);
    }

    [Fact]
    public async Task Local_shell_runs_on_a_pseudo_console()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("The Windows ConPTY test; the POSIX pty runs on macOS / Linux CI.");
        var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var dir = Path.GetTempPath();
        using var session = new TerminalSession(LocalPty.Start(new ShellProfile("cmd", cmd, ["/c", "echo pty-ok %CD% & exit /b 7"]), dir, new(100, 10)), new(100, 10));
        var exited = new TaskCompletionSource<int?>();
        session.Exited += code => exited.TrySetResult(code);
        session.Start();
        Assert.Equal(7, await exited.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
        string screen;
        lock (session.Sync) screen = string.Join("\n", Enumerable.Range(0, 10).Select(y => session.Emulator.LineText(session.Emulator.Buffer[y]).TrimEnd()));
        Assert.Contains("pty-ok " + dir.TrimEnd('\\'), screen, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parser throughput: a few MB of typical output (plain lines, SGR-coloured lines, UTF-8, cursor moves) through a 200×50 screen
    /// with a 10,000-line history. Run: dotnet test --project tests/PostFree.Core.Tests -c Release -- --explicit only --filter-class *TerminalTests
    /// </summary>
    [Fact(Explicit = true)]
    public void Parser_throughput()
    {
        var sb = new StringBuilder();
        var i = 0;
        while (sb.Length < 4 * 1024 * 1024)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{i,8} plain output line with some words in it, like a build log or cat of a file\r\n");
            sb.Append(CultureInfo.InvariantCulture, $"\e[1;32m{i,8}\e[0m \e[38;5;208mcoloured\e[0m \e[38;2;10;200;30mtrue colour\e[0m ls -la output \e[34mdirectory/\e[0m\r\n");
            sb.Append("UTF-8: héllo wörld — ünïcödé ✓ 中文字符 🚀\r\n");
            if (i % 50 == 0) sb.Append("\e[H\e[2J\e[10;20Hprogress \e[K50%\e[0K\r\n");
            i++;
        }
        var data = Encoding.UTF8.GetBytes(sb.ToString());
        var t = new TerminalEmulator(200, 50, 10_000);
        for (var w = 0; w < 3; w++) Feed(t, data); // warm-up: past tiered JIT, history full
        var best = double.MaxValue;
        long bytes = 0;
        for (var run = 0; run < 5; run++)
        {
            GC.Collect();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var sw = Stopwatch.StartNew();
            Feed(t, data);
            var ms = sw.Elapsed.TotalMilliseconds;
            if (ms < best) (best, bytes) = (ms, GC.GetTotalAllocatedBytes(precise: true) - before);
        }
        var line = string.Create(CultureInfo.InvariantCulture,
            $"PERF terminal parse {data.Length / 1048576.0:0.0} MB: {best:0.0} ms ({data.Length / 1048576.0 / (best / 1000):0} MB/s), {bytes / 1024.0:0} KB allocated");
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        Console.WriteLine(line);

        static void Feed(TerminalEmulator t, byte[] data)
        {
            for (var o = 0; o < data.Length; o += 64 * 1024) t.Feed(data.AsSpan(o, Math.Min(64 * 1024, data.Length - o)));
        }
    }
}
