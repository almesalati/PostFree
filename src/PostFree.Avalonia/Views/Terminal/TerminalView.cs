using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PostFree.Core.Terminal;

namespace PostFree.Desktop.Views;

/// <summary>
/// The terminal screen: a monospace grid drawn by one child visual per row, each holding glyph runs per style span, rebuilt only
/// when its row's <see cref="TerminalRow.Version"/> moves (scrolled rows keep theirs: the cache follows the row object). Output is
/// parsed on the session's thread; this view coalesces it into one update per animation frame, so a flood (<c>yes</c>, <c>cat</c> of a
/// big file) costs one short UI step per frame. Cursor (its own visual: blinking redraws nothing else), selection, find match and
/// link hover are overlays; colours are the Terminal* theme keys (Themes/Colors.axaml), the font is the code font.
/// </summary>
public sealed partial class TerminalView : Control
{
    public static readonly StyledProperty<TerminalSession?> SessionProperty = AvaloniaProperty.Register<TerminalView, TerminalSession?>(nameof(Session));

    // The code font and size as resources (Preferences sets them app-wide): a change restyles the terminal.
    static readonly StyledProperty<object?> CodeFontProperty = AvaloniaProperty.Register<TerminalView, object?>("CodeFont");
    static readonly StyledProperty<object?> CodeFontSizeProperty = AvaloniaProperty.Register<TerminalView, object?>("CodeFontSize");

    const double Padding = 4, ScrollBarWidth = 12;

    readonly List<RowVisual> _rows = [];
    readonly CursorVisual _cursor = new();
    readonly ScrollBar _scrollBar = new() { Orientation = Avalonia.Layout.Orientation.Vertical, Minimum = 0, SmallChange = 1, AllowAutoHide = true };
    readonly DispatcherTimer _blink = new() { Interval = TimeSpan.FromMilliseconds(530) };
    TerminalSession? _session;
    int _framePending;
    int _columns, _visibleRows;
    int _scrollOffset; // lines scrolled back from the live screen
    long _lastPushed;
    bool _stale = true; // fonts or colours changed: rebuild every row

    public TerminalView()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);
        VisualChildren.Add(_cursor);
        VisualChildren.Add(_scrollBar);
        LogicalChildren.Add(_scrollBar);
        _scrollBar.Scroll += (_, e) => ScrollTo((int)Math.Round(_scrollBar.Maximum - e.NewValue));
        _blink.Tick += (_, _) => _cursor.Opacity = _cursor.Opacity > 0 ? 0 : 1;
        ActualThemeVariantChanged += (_, _) => Restyle();
        AddHandler(ContextRequestedEvent, OnContextRequested, RoutingStrategies.Tunnel);
        Bind(CodeFontProperty, this.GetResourceObservable("MonoFont"));
        Bind(CodeFontSizeProperty, this.GetResourceObservable("EditorFontSize"));
    }

    public TerminalSession? Session { get => GetValue(SessionProperty); set => SetValue(SessionProperty, value); }

    /// <summary>The grid in cells changed (UI thread): columns, rows.</summary>
    public event Action<int, int>? GridSizeChanged;

    /// <summary>Ctrl+Shift+F: the host shows its find bar.</summary>
    public event Action? FindRequested;

    public int Columns => _columns;
    public int VisibleRows => _visibleRows;

    /// <summary>Frames applied and rows rebuilt so far, and the last frame's UI time (tests, --perf).</summary>
    internal int FramesApplied { get; private set; }
    internal int RowsBuilt { get; private set; }
    internal double LastFrameMs { get; private set; }
    internal double WorstFrameMs { get; private set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SessionProperty) Attach(change.GetNewValue<TerminalSession?>());
        else if ((change.Property == CodeFontProperty || change.Property == CodeFontSizeProperty) && TopLevel.GetTopLevel(this) is not null) Restyle();
    }

    void Attach(TerminalSession? session)
    {
        if (_session is not null) _session.Changed -= OnOutput;
        _session = session;
        (_scrollOffset, _lastPushed, _selection, _match, _hover) = (0, 0, null, null, null);
        foreach (var row in _rows) row.Row = null;
        if (session is not null)
        {
            session.Changed += OnOutput;
            ApplyDefaultColours(session);
        }
        RequestFrame();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        FontSizeChanged += OnFontSizeChanged;
        Restyle();
        if (IsFocused) StartBlink();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        FontSizeChanged -= OnFontSizeChanged;
        _blink.Stop();
    }

    // ---- Frames ----

    /// <summary>Reader thread: output was parsed. At most one frame request in flight.</summary>
    void OnOutput()
    {
        if (Interlocked.Exchange(ref _framePending, 1) == 0) Dispatcher.UIThread.Post(RequestFrame, DispatcherPriority.Render);
    }

    void RequestFrame()
    {
        Volatile.Write(ref _framePending, 1);
        if (TopLevel.GetTopLevel(this) is { } top) top.RequestAnimationFrame(_ => ApplyFrame());
        else Volatile.Write(ref _framePending, 0);
    }

    /// <summary>Once per frame: rows whose content or overlays changed get rebuilt and invalidated; nothing else is touched.</summary>
    void ApplyFrame()
    {
        Volatile.Write(ref _framePending, 0);
        var start = Perf.Now;
        if (_session is not { } session || _faces[0] is null)
        {
            foreach (var row in _rows) row.Clear();
            _cursor.IsVisible = false;
            return;
        }
        int scrollback;
        lock (session.Sync)
        {
            var emu = session.Emulator;
            var buffer = emu.Buffer;
            if (emu.SynchronizedOutput)
            {
                // The program is mid-frame (DECSET 2026): show it when it's done, or after 150 ms if it never says so.
                if (_syncSince == 0) _syncSince = Environment.TickCount64;
                if (Environment.TickCount64 - _syncSince < 150)
                {
                    Dispatcher.UIThread.Post(RequestFrame, DispatcherPriority.Background);
                    return;
                }
            }
            else _syncSince = 0;
            // Scrolled back: stay on the same lines while output pushes more into the history.
            var pushed = buffer.Pushed;
            if (_scrollOffset > 0) _scrollOffset += (int)(pushed - _lastPushed);
            _lastPushed = pushed;
            _scrollOffset = emu.IsAlternateScreen ? 0 : Math.Clamp(_scrollOffset, 0, buffer.ScrollbackCount);
            scrollback = buffer.ScrollbackCount;
            var top = buffer.LineCount - emu.Rows - _scrollOffset;
            var columns = Math.Min(_columns, emu.Columns);
            for (var y = 0; y < _rows.Count; y++)
            {
                var visual = _rows[y];
                var index = top + y;
                if (index < 0 || index >= buffer.LineCount || y >= emu.Rows)
                {
                    visual.Clear();
                    continue;
                }
                var row = buffer.Line(index);
                var line = buffer.Dropped + index;
                var content = !ReferenceEquals(visual.Row, row) || visual.Version != row.Version || visual.Reverse != emu.ReverseVideo || _stale;
                if (content)
                {
                    Build(visual, row, emu, columns);
                    RowsBuilt++;
                }
                var overlay = Overlay(line, emu.Columns);
                if (content || overlay != visual.Overlay)
                {
                    visual.Overlay = overlay;
                    visual.InvalidateVisual();
                }
            }
            _stale = false;
            PlaceCursor(emu, buffer);
        }
        _scrollBar.Maximum = scrollback;
        _scrollBar.ViewportSize = _visibleRows;
        _scrollBar.LargeChange = Math.Max(1, _visibleRows - 1);
        _scrollBar.Value = scrollback - _scrollOffset;
        _scrollBar.IsVisible = scrollback > 0;
        FramesApplied++;
        LastFrameMs = Stopwatch(start);
        WorstFrameMs = Math.Max(WorstFrameMs, LastFrameMs);
        if (LastFrameMs > 8) Perf.Log("terminal frame (rows rebuilt)", LastFrameMs);
    }

    static double Stopwatch(long start) => System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    long _syncSince;

    void PlaceCursor(TerminalEmulator emu, TerminalBuffer buffer)
    {
        var y = emu.CursorY + _scrollOffset;
        var show = emu.CursorVisible && y < _visibleRows && emu.CursorX < _columns;
        _cursor.IsVisible = show;
        if (!show) return;
        var cell = buffer[emu.CursorY].Cells[emu.CursorX];
        var wide = (cell.Flags & CellFlags.Wide) != 0;
        _cursor.Shape = emu.CursorShape;
        _cursor.Focused = IsFocused;
        _cursor.Brush = Brush(_cursorColor);
        _cursor.TextBrush = Brush(_background);
        _cursor.Glyph?.Dispose();
        _cursor.Glyph = cell.Code is not 0 and not ' ' && (cell.Flags & CellFlags.Invisible) == 0 ? CellGlyph(cell, emu, wide ? 2 : 1) : null;
        var rect = new Rect(Padding + emu.CursorX * _cellWidth, Padding + y * _cellHeight, _cellWidth * (wide ? 2 : 1), _cellHeight);
        if (_cursorRect != rect)
        {
            _cursorRect = rect;
            InvalidateArrange();
        }
        _cursor.InvalidateVisual();
        _cursorBlinks = emu.CursorBlink;
        if (!_cursorBlinks) _cursor.Opacity = 1;
    }

    bool _cursorBlinks = true;
    Rect _cursorRect;

    void StartBlink()
    {
        _cursor.Opacity = 1;
        _blink.Stop();
        if (_cursorBlinks) _blink.Start();
    }

    // ---- Layout ----

    protected override Size MeasureOverride(Size availableSize)
    {
        _scrollBar.Measure(new Size(ScrollBarWidth, availableSize.Height));
        var w = double.IsInfinity(availableSize.Width) ? 80 * _cellWidth + 2 * Padding + ScrollBarWidth : availableSize.Width;
        var h = double.IsInfinity(availableSize.Height) ? 24 * _cellHeight + 2 * Padding : availableSize.Height;
        return new Size(w, h);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _scrollBar.Arrange(new Rect(finalSize.Width - ScrollBarWidth, 0, ScrollBarWidth, finalSize.Height));
        if (_cellWidth <= 0 || _cellHeight <= 0) return finalSize;
        var columns = Math.Max(2, (int)((finalSize.Width - 2 * Padding - ScrollBarWidth) / _cellWidth));
        var rows = Math.Max(1, (int)((finalSize.Height - 2 * Padding) / _cellHeight));
        if (rows != _rows.Count)
        {
            while (_rows.Count < rows)
            {
                var visual = new RowVisual(this);
                _rows.Add(visual);
                VisualChildren.Insert(_rows.Count - 1, visual); // under the cursor and the scroll bar
            }
            while (_rows.Count > rows)
            {
                VisualChildren.Remove(_rows[^1]);
                _rows[^1].Clear();
                _rows.RemoveAt(_rows.Count - 1);
            }
        }
        _cursor.Arrange(_cursorRect);
        for (var y = 0; y < _rows.Count; y++) _rows[y].Arrange(new Rect(Padding, Padding + y * _cellHeight, columns * _cellWidth, _cellHeight));
        if (columns != _columns || rows != _visibleRows)
        {
            (_columns, _visibleRows) = (columns, rows);
            foreach (var row in _rows) row.Row = null;
            Dispatcher.UIThread.Post(() => GridSizeChanged?.Invoke(columns, rows)); // not from inside layout
            RequestFrame();
        }
        return finalSize;
    }

    public override void Render(DrawingContext context) => context.FillRectangle(Brush(_background), new Rect(Bounds.Size));

    /// <summary>The cell under a point (clamped to the grid) and its absolute line.</summary>
    (long Line, int Column) CellAt(Point p, TerminalEmulator emu)
    {
        var x = Math.Clamp((int)((p.X - Padding) / _cellWidth), 0, Math.Max(0, Math.Min(_columns, emu.Columns) - 1));
        var y = (int)Math.Floor((p.Y - Padding) / _cellHeight);
        var buffer = emu.Buffer;
        var index = buffer.LineCount - emu.Rows - _scrollOffset + y;
        return (buffer.Dropped + Math.Clamp(index, 0, buffer.LineCount - 1), x);
    }

    /// <summary>The screen cell (0-based column and row) under a point, for mouse reporting.</summary>
    (int Column, int Row) ScreenCellAt(Point p, TerminalEmulator emu) =>
        (Math.Clamp((int)((p.X - Padding) / _cellWidth), 0, emu.Columns - 1), Math.Clamp((int)((p.Y - Padding) / _cellHeight), 0, emu.Rows - 1));

    // ---- Scrolling ----

    void ScrollTo(int offset)
    {
        if (_session is not { } session) return;
        int max;
        lock (session.Sync) max = session.Emulator.IsAlternateScreen ? 0 : session.Emulator.Buffer.ScrollbackCount;
        offset = Math.Clamp(offset, 0, max);
        if (offset == _scrollOffset) return;
        _scrollOffset = offset;
        RequestFrame();
    }

    void ScrollBy(int lines) => ScrollTo(_scrollOffset + lines);

    /// <summary>Shows the live screen (typing scrolls back down).</summary>
    void ScrollToBottom() => ScrollTo(0);

    // ---- Font size ----

    /// <summary>Terminal text size changed (zoom in any terminal): every terminal follows.</summary>
    static event Action? FontSizeChanged;

    void OnFontSizeChanged() => Restyle();

    static void Zoom(int step)
    {
        if (AppSettings.Current is not { } settings) return;
        var current = settings.Terminal.FontSize > 0 ? settings.Terminal.FontSize : settings.Preferences.EditorFontSize > 0 ? settings.Preferences.EditorFontSize : 13;
        var next = step == 0 ? 0 : Math.Clamp(current + step, 6, 48);
        if (next == settings.Terminal.FontSize) return;
        settings.Terminal.FontSize = next;
        settings.Save();
        FontSizeChanged?.Invoke();
    }
}
