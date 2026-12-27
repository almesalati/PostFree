using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using PostFree.Core.Sql;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The results grid of the SQL client (query results and the table data editor): one drawn control that paints only the cells in
/// view, so a million rows or a hundred columns cost what fits the screen. Sticky header (name and type, sort arrow) and row numbers;
/// type-aware cells (NULL apart from empty, JSON / XML / array badges, binary as type and size, numbers right-aligned, booleans as
/// checks, pending edits tinted); columns sized from the first rows (again when the first rows arrive after the columns), resizable
/// by their header edge and fitted to their content by a double-click on it; a rectangular selection (click, Shift, drag, arrows,
/// Ctrl+A) copied with Ctrl+C. Double-click or Enter opens the value viewer, or edits a simple cell in place where the source is
/// editable. Screen readers see a data grid: column headers, the rows and cells in view, the focused cell.
/// </summary>
public sealed class SqlGrid : Grid
{
    public static readonly StyledProperty<ISqlGridSource?> SourceProperty = AvaloniaProperty.Register<SqlGrid, ISqlGridSource?>(nameof(Source));

    readonly GridCanvas _canvas;
    readonly ScrollBar _vertical = new() { Orientation = Orientation.Vertical, AllowAutoHide = true };
    readonly ScrollBar _horizontal = new() { Orientation = Orientation.Horizontal, AllowAutoHide = true };
    readonly TextBox _editor = new() { IsVisible = false, MinHeight = 0, Padding = new Thickness(4, 0), VerticalContentAlignment = VerticalAlignment.Center };
    readonly Canvas _overlay = new();
    ISqlGridSource? _source;
    (int Row, int Column)? _editing;

    public SqlGrid()
    {
        _canvas = new GridCanvas(this);
        ColumnDefinitions = new ColumnDefinitions("*,Auto");
        RowDefinitions = new RowDefinitions("*,Auto");
        Children.Add(_canvas);
        _overlay.Children.Add(_editor);
        Children.Add(_overlay);
        SetColumn(_vertical, 1);
        SetRow(_horizontal, 1);
        Children.Add(_vertical);
        Children.Add(_horizontal);
        _vertical.ValueChanged += (_, _) => _canvas.Scrolled();
        _horizontal.ValueChanged += (_, _) => _canvas.Scrolled();
        _editor.Theme = (Avalonia.Styling.ControlTheme?)Application.Current?.FindResource("CellBoxTheme") ?? _editor.Theme;
        _editor.Bind(TextBox.FontFamilyProperty, _editor.GetResourceObservable("MonoFont"));
        _editor.KeyDown += Editor_KeyDown;
        _editor.LostFocus += (_, _) => CommitEdit();
        AutomationProperties.SetName(_editor, "Cell value");
        AutomationProperties.SetName(_canvas, "Results grid");
    }

    public ISqlGridSource? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>Delete on rows of an editable source (the data editor marks them deleted): first and last row.</summary>
    public event Action<int, int>? DeleteRowsRequested;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SourceProperty) return;
        if (_source is not null) _source.Changed -= OnSourceChanged;
        _source = change.GetNewValue<ISqlGridSource?>();
        if (_source is not null && VisualRoot is not null) _source.Changed += OnSourceChanged;
        CancelEdit();
        _canvas.Reset(columnsChanged: true);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_source is not null)
        {
            _source.Changed -= OnSourceChanged;
            _source.Changed += OnSourceChanged;
        }
        _canvas.Reset(columnsChanged: true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_source is not null) _source.Changed -= OnSourceChanged; // a closed tab's source doesn't keep the view alive
    }

    void OnSourceChanged(bool columnsChanged)
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(() => OnSourceChanged(columnsChanged)); return; }
        _canvas.Reset(columnsChanged);
    }

    /// <summary>First and last row of the selection (-1 when nothing is selected).</summary>
    public (int First, int Last) SelectedRows => _canvas.RowRange;

    internal ScrollBar Vertical => _vertical;
    internal ScrollBar Horizontal => _horizontal;

    // ---- In-place editing ----

    internal void BeginEdit(int row, int column, Rect cell)
    {
        if (_source is not { IsReadOnly: false } s) return;
        _editing = (row, column);
        var value = s.Value(row, column);
        _editor.Text = value is null ? "" : SqlTypes.Text(value, SqlTypes.KindOf(value, s.Columns[column].Kind));
        _editor.Width = Math.Max(cell.Width, 80);
        _editor.Height = cell.Height;
        Canvas.SetLeft(_editor, cell.X);
        Canvas.SetTop(_editor, cell.Y);
        _editor.IsVisible = true;
        _editor.Focus();
        _editor.SelectAll();
    }

    void Editor_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { CancelEdit(); e.Handled = true; }
        else if (e.Key is Key.Enter or Key.Tab) { CommitEdit(); e.Handled = true; }
    }

    void CommitEdit()
    {
        if (_editing is not { } at || _source is not { } s) return;
        _editing = null;
        _editor.IsVisible = false;
        var before = s.Value(at.Row, at.Column);
        var text = _editor.Text ?? "";
        if (!(before is null && text.Length == 0) && SqlTypes.Text(before, SqlTypes.KindOf(before, s.Columns[at.Column].Kind)) != text) s.SetValue(at.Row, at.Column, text);
        _canvas.Focus();
    }

    void CancelEdit()
    {
        _editing = null;
        _editor.IsVisible = false;
        if (_editor.IsFocused) _canvas.Focus();
    }

    internal void RequestDelete(int first, int last) => DeleteRowsRequested?.Invoke(first, last);

    // ---- The drawn part ----

    sealed class GridCanvas : Control
    {
        const double Gutter = 52, MinColumn = DrawnColumns.MinWidth, Pad = 6;
        /// <summary>Auto widths: from this many rows, at most this many characters (longer values ellipsize; hover or the viewer shows them).</summary>
        const int SampleRows = 100, MaxAutoChars = 40, MaxFitChars = 120;
        readonly SqlGrid _grid;
        double[] _widths = [];
        double[] _lefts = [];
        bool[] _userSized = [];
        int _sampled;
        GridPeer? _peer;
        double _row = 22, _header = 38, _charWidth = 7.5;
        (int Row, int Column) _anchor = (-1, -1), _active = (-1, -1);
        int _resizing = -1;
        double _resizeStart, _resizeWidth;
        bool _dragging;
        /// <summary>
        /// Laid-out text, kept across frames (shaping is most of a frame's cost): each cell's text and badge, the row numbers (in and
        /// out of the selection), the headers (for the sort they show). Dropped when the rows, widths or theme change.
        /// </summary>
        readonly Dictionary<(int, int), Cell> _texts = [];
        readonly Dictionary<string, TextLayout> _badges = [];
        readonly Dictionary<(int, bool), TextLayout> _rowNumbers = [];
        (TextLayout Name, TextLayout Type)?[] _headers = [];
        (int Column, bool Descending) _headerSort;
        Typeface _mono, _ui, _uiBold, _monoItalic;

        /// <summary>A cell's laid-out text and badge; <see cref="Width"/>: both together, as drawn; its source's cue (tone, bar, trend).</summary>
        readonly record struct Cell(TextLayout Text, TextLayout? Badge, bool RightAligned, double Width, SqlCellCue Cue);

        /// <summary>This frame's cue brushes: tones by <see cref="SqlTone"/>, the data bar, the trend line.</summary>
        IBrush?[] _tones = new IBrush?[5];
        IBrush? _barFill;
        IPen? _trendPen;

        void ClearTexts()
        {
            ClearCells();
            foreach (var b in _badges.Values) b.Dispose();
            _badges.Clear();
            ClearRowNumbers();
            ClearHeaders();
        }

        void ClearHeaders()
        {
            foreach (var h in _headers) if (h is var (name, type)) { name.Dispose(); type.Dispose(); }
            Array.Clear(_headers);
        }

        /// <summary>Drops the cells' laid-out text (their badges are shared, kept in <see cref="_badges"/>).</summary>
        void ClearCells()
        {
            foreach (var cell in _texts.Values) cell.Text.Dispose();
            _texts.Clear();
        }

        void ClearRowNumbers()
        {
            foreach (var n in _rowNumbers.Values) n.Dispose();
            _rowNumbers.Clear();
        }

        static GridCanvas() => FocusableProperty.OverrideDefaultValue<GridCanvas>(true);

        public GridCanvas(SqlGrid grid)
        {
            _grid = grid;
            ClipToBounds = true;
            ActualThemeVariantChanged += (_, _) => { ClearTexts(); InvalidateVisual(); };
        }

        ISqlGridSource? S => _grid._source;
        int Rows => S?.RowCount ?? 0;
        int Cols => S?.Columns.Count ?? 0;

        // ---- Layout ----

        public void Reset(bool columnsChanged)
        {
            ClearTexts();
            if (columnsChanged)
            {
                _anchor = _active = (Rows > 0 && Cols > 0 ? 0 : -1, Cols > 0 ? 0 : -1);
                Measure();
                AutoWidths();
            }
            else Remeasure();
            if (_active.Row >= Rows) _active = _anchor = (Rows - 1, _active.Column);
            if (_active.Row < 0 && Rows > 0 && Cols > 0) _active = _anchor = (0, Math.Max(0, _active.Column)); // the first rows arrived
            UpdateScroll();
            InvalidateVisual();
            _peer?.Reset();
        }

        /// <summary>The view scrolled: repaint; the cells screen readers see change.</summary>
        public void Scrolled()
        {
            InvalidateVisual();
            _peer?.Scrolled();
        }

        void Measure()
        {
            var family = this.TryFindResource("MonoFont", out var f) && f is FontFamily ff ? ff : FontFamily.Default;
            _mono = new Typeface(family);
            _monoItalic = new Typeface(family, FontStyle.Italic);
            _ui = new Typeface(Avalonia.Controls.Documents.TextElement.GetFontFamily(this));
            _uiBold = new Typeface(_ui.FontFamily, FontStyle.Normal, FontWeight.SemiBold);
            var size = FontSize;
            var probe = new FormattedText("0000000000", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _mono, size, null);
            _charWidth = probe.Width / 10;
            _row = Math.Ceiling(probe.Height + 6);
            _header = Math.Ceiling(probe.Height * 2 + 6);
        }

        double FontSize => Avalonia.Controls.Documents.TextElement.GetFontSize(this);

        /// <summary>Widths from the header, the type and the first rows' one-line text (badge included), capped; then the left edges.</summary>
        void AutoWidths()
        {
            if (S is not { } s) { _widths = []; _lefts = []; _userSized = []; return; }
            _widths = new double[s.Columns.Count];
            _userSized = new bool[_widths.Length];
            _sampled = Math.Min(s.RowCount, SampleRows);
            for (var c = 0; c < _widths.Length; c++) _widths[c] = Fit(s, c, 0, _sampled - 1, MaxAutoChars);
            Lefts();
        }

        /// <summary>
        /// The first rows arrived after the columns (a query's result starts empty): widen the auto-sized columns to them, once; a column
        /// the user sized keeps its width, and none shrinks.
        /// </summary>
        void Remeasure()
        {
            if (S is not { } s || _widths.Length != Cols || Math.Min(Rows, SampleRows) is var sample && sample <= _sampled) return;
            for (var c = 0; c < _widths.Length; c++)
                if (!_userSized[c]) _widths[c] = Math.Max(_widths[c], Fit(s, c, _sampled, sample - 1, MaxAutoChars));
            _sampled = sample;
            Lefts();
        }

        /// <summary>A column's width for its header and rows <paramref name="first"/>..<paramref name="last"/>, at most <paramref name="maxChars"/> characters.</summary>
        double Fit(ISqlGridSource s, int c, int first, int last, int maxChars)
        {
            var col = s.Columns[c];
            var chars = Math.Max(col.Name.Length + 2, Math.Min(col.Type.Length, 24));
            for (var r = Math.Max(0, first); r <= last && r < s.RowCount && chars < maxChars; r++)
            {
                var v = s.Value(r, c);
                var len = v is null ? Options.NullText.Length : CellText(v, SqlTypes.KindOf(v, col.Kind), maxChars + 1).Length + (Badge(v, col.Kind) is { } b ? b.Length + 2 : 0)
                    + (s.Cue(r, c).Dot ? 2 : 0); // the status dot
                if (len > chars) chars = len;
            }
            return Math.Max(MinColumn, Math.Min(chars, maxChars) * _charWidth + Pad * 2 + 4);
        }

        /// <summary>Double-click on a header's right edge: the column fits the first rows and those in view (up to a wide cap).</summary>
        void FitColumn(int c)
        {
            if (S is not { } s || c < 0 || c >= _widths.Length) return;
            var (first, last) = VisibleRows();
            var width = Math.Max(Fit(s, c, 0, SampleRows - 1, MaxFitChars), Fit(s, c, first, last, MaxFitChars));
            _widths[c] = Math.Min(width, Math.Max(MinColumn, Bounds.Width - Gutter));
            _userSized[c] = true;
            Lefts();
            UpdateScroll();
            ClearTexts();
            InvalidateVisual();
        }

        void Lefts() => _lefts = DrawnColumns.Lefts(_widths);

        double TotalWidth => _lefts.Length > 0 ? _lefts[^1] : 0;

        protected override void OnSizeChanged(SizeChangedEventArgs e)
        {
            base.OnSizeChanged(e);
            UpdateScroll();
        }

        void UpdateScroll()
        {
            var (v, h) = (_grid._vertical, _grid._horizontal);
            var viewRows = Math.Max(1, (Bounds.Height - _header) / _row);
            v.Maximum = Math.Max(0, Rows - Math.Floor(viewRows) + 1);
            v.ViewportSize = viewRows;
            v.LargeChange = Math.Max(1, viewRows - 1);
            v.SmallChange = 1;
            v.IsVisible = v.Maximum > 0;
            if (v.Value > v.Maximum) v.Value = v.Maximum;
            var viewWidth = Math.Max(1, Bounds.Width - Gutter);
            h.Maximum = Math.Max(0, TotalWidth - viewWidth);
            h.ViewportSize = viewWidth;
            h.LargeChange = viewWidth * 0.9;
            h.SmallChange = 40;
            h.IsVisible = h.Maximum > 0;
            if (h.Value > h.Maximum) h.Value = h.Maximum;
        }

        int FirstRow => (int)_grid._vertical.Value;
        double ScrollX => _grid._horizontal.Value;

        // ---- Hit testing ----

        /// <summary>Row (-1: header), column (-1: gutter) at a point; row may be past the end.</summary>
        (int Row, int Column) HitTest(Point p)
        {
            var row = p.Y < _header ? -1 : FirstRow + (int)((p.Y - _header) / _row);
            var col = -1;
            if (p.X >= Gutter)
            {
                col = DrawnColumns.At(_lefts, p.X - Gutter + ScrollX);
            }
            return (row, col);
        }

        Rect CellRect(int row, int col) =>
            new(Gutter + _lefts[col] - ScrollX, _header + (row - FirstRow) * _row, _widths[col], _row);

        Rect HeaderRect(int col) => new(Gutter + _lefts[col] - ScrollX, 0, _widths[col], _header);

        Rect RowRect(int row) => new(0, _header + (row - FirstRow) * _row, Math.Min(Bounds.Width, Gutter + TotalWidth - ScrollX), _row);

        /// <summary>First and last row at least partly in view; (0, -1) when none.</summary>
        (int First, int Last) VisibleRows() =>
            Rows == 0 ? (0, -1) : (Math.Min(FirstRow, Rows - 1), Math.Min(Rows - 1, FirstRow + (int)Math.Ceiling(Math.Max(0, Bounds.Height - _header) / _row) - 1));

        /// <summary>First and last column at least partly in view; (0, -1) when none.</summary>
        (int First, int Last) VisibleColumns()
        {
            if (Cols == 0 || _widths.Length != Cols) return (0, -1);
            var first = Math.Max(0, HitTest(new Point(Gutter, _header)).Column);
            var last = first;
            while (last + 1 < Cols && Gutter + _lefts[last + 1] - ScrollX < Bounds.Width) last++;
            return (first, last);
        }

        /// <summary>The column whose right edge is under the pointer (header only), or -1.</summary>
        int ResizeEdgeAt(Point p)
        {
            if (p.Y >= _header || p.X < Gutter) return -1;
            return DrawnColumns.EdgeAt(_lefts, p.X - Gutter + ScrollX);
        }

        // ---- Input ----

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (S is not { } s) return;
            Focus(NavigationMethod.Pointer);
            var point = e.GetCurrentPoint(this);
            var p = point.Position;
            if (point.Properties.IsRightButtonPressed)
            {
                var (r, c) = HitTest(p);
                if (r >= 0 && r < Rows && c >= 0 && !InSelection(r, c)) Select(r, c, extend: false);
                BuildMenu(s).Open(this);
                e.Handled = true;
                return;
            }
            if (!point.Properties.IsLeftButtonPressed) return;
            if (ResizeEdgeAt(p) is var edge and >= 0)
            {
                if (e.ClickCount == 2)
                {
                    FitColumn(edge);
                    e.Handled = true;
                    return;
                }
                (_resizing, _resizeStart, _resizeWidth) = (edge, p.X, _widths[edge]);
                _userSized[edge] = true;
                e.Pointer.Capture(this);
                e.Handled = true;
                return;
            }
            var (row, col) = HitTest(p);
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            if (row == -1 && col == -1) SelectAll();
            else if (row == -1 && col >= 0) s.Sort(col);
            else if (row >= 0 && row < Rows)
            {
                if (col == -1)
                {
                    // The gutter: whole rows.
                    if (!shift) _anchor = (row, 0);
                    MoveActive((row, Cols - 1));
                    InvalidateVisual();
                }
                else if (e.ClickCount == 2) Activate(row, col);
                else Select(row, col, shift);
                _dragging = true;
                e.Pointer.Capture(this);
            }
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var p = e.GetPosition(this);
            if (_resizing >= 0)
            {
                _widths[_resizing] = Math.Max(MinColumn, _resizeWidth + p.X - _resizeStart);
                Lefts();
                UpdateScroll();
                ClearTexts();
                InvalidateVisual();
                return;
            }
            Cursor = ResizeEdgeAt(p) >= 0 ? new Cursor(StandardCursorType.SizeWestEast) : Cursor.Default;
            if (_dragging)
            {
                var (row, col) = HitTest(p);
                row = Math.Clamp(row, 0, Math.Max(0, Rows - 1));
                if (_anchor.Column == 0 && _active.Column == Cols - 1 && p.X < Gutter) col = Cols - 1;
                col = Math.Clamp(col, 0, Math.Max(0, Cols - 1));
                if ((row, col) != _active)
                {
                    MoveActive((row, col));
                    ScrollIntoView(row, col);
                    InvalidateVisual();
                }
                return;
            }
            UpdateTip(p);
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_resizing >= 0 || _dragging) e.Pointer.Capture(null);
            _resizing = -1;
            _dragging = false;
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            var (v, h) = (_grid._vertical, _grid._horizontal);
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) || Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y))
                h.Value = Math.Clamp(h.Value - (e.Delta.X != 0 ? e.Delta.X : e.Delta.Y) * 60, 0, h.Maximum);
            else v.Value = Math.Clamp(v.Value - e.Delta.Y * 3, 0, v.Maximum);
            e.Handled = true;
        }

        object? _tipFor;

        void UpdateTip(Point p)
        {
            var (row, col) = HitTest(p);
            object? key = row >= 0 && row < Rows && col >= 0 ? (row, col) : null;
            if (Equals(key, _tipFor)) return;
            _tipFor = key;
            ToolTip.SetTip(this, key is null || S is not { } s ? null : Tip(s, row, col));
        }

        /// <summary>The cell's tooltip: NULL and its type, a large value's note, a JSON / binary hint, or a text cut by the column's width.</summary>
        string? Tip(ISqlGridSource s, int row, int col)
        {
            var v = s.Value(row, col);
            var column = s.Columns[col];
            var kind = SqlTypes.KindOf(v, column.Kind);
            if (v is null) return $"NULL · {column.Type}";
            if (v is SqlTruncated) return $"Large value: only the first {SqlTypes.Size(SqlTypes.CellCap)} was read. Double-click to view it{(s.CanLoadFull(row, col) ? ", or right-click to load it whole" : "")}.";
            if (kind == SqlKind.Json && Badge(v, column.Kind) is { } badge && (CellText(v, kind, 2000).Length + badge.Length + 2) * _charWidth > _widths[col] - Pad * 2)
                return SqlTypes.Compact(SqlTypes.Text(v), 2000);
            return kind switch
            {
                SqlKind.TimestampTz => SqlTypes.LocalTime(SqlTypes.Text(v)),
                SqlKind.Binary => SqlTypes.Display(v, kind) + " · double-click to view",
                SqlKind.Json or SqlKind.Xml or SqlKind.Array => "Double-click to view",
                // A value wider than its column (auto widths stop at 40 characters) shows whole on hover.
                _ => SqlTypes.Text(v, kind) is var t && CellText(v, kind, 2000).Length * _charWidth > _widths[col] - Pad * 2 - 2 ? (t.Length > 2000 ? t[..2000] + "…" : t) : null,
            };
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (S is not { } s || Rows == 0 || Cols == 0) return;
            var ctrl = e.KeyModifiers.HasFlag(ShortcutKeys.CommandModifier);
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            if (ctrl && e.Key == Key.C) { _ = Copy(s, shift ? SqlCopyFormat.TsvWithHeader : SqlCopyFormat.Tsv); e.Handled = true; return; }
            if (ctrl && e.Key == Key.A) { SelectAll(); e.Handled = true; return; }
            if (ctrl && shift && e.Key == Key.U) { SetNewUuids(s); e.Handled = true; return; }
            if (e.Key == Key.Apps || shift && e.Key == Key.F10)
            {
                // The context menu from the keyboard, at the focused cell.
                if (_active is var (ar, ac) && ar >= 0 && ac >= 0) ScrollIntoView(ar, ac);
                BuildMenu(s).Open(this);
                e.Handled = true;
                return;
            }
            var page = Math.Max(1, (int)((Bounds.Height - _header) / _row) - 1);
            var (r, c) = _active;
            (int, int)? to = e.Key switch
            {
                Key.Down => ctrl ? (Rows - 1, c) : (r + 1, c),
                Key.Up => ctrl ? (0, c) : (r - 1, c),
                Key.Left => ctrl ? (r, 0) : (r, c - 1),
                Key.Right => ctrl ? (r, Cols - 1) : (r, c + 1),
                Key.Tab when !shift && c < Cols - 1 => (r, c + 1), // past the last column Tab leaves the grid

                Key.Home => ctrl ? (0, 0) : (r, 0),
                Key.End => ctrl ? (Rows - 1, Cols - 1) : (r, Cols - 1),
                Key.PageDown => (r + page, c),
                Key.PageUp => (r - page, c),
                _ => null,
            };
            if (to is { } t)
            {
                Select(Math.Clamp(t.Item1, 0, Rows - 1), Math.Clamp(t.Item2, 0, Cols - 1), shift && e.Key != Key.Tab);
                e.Handled = true;
                return;
            }
            if (e.Key is Key.Enter or Key.F2 && r >= 0) { Activate(r, c); e.Handled = true; }
            else if (e.Key == Key.Delete && !s.IsReadOnly) { var (r0, r1, _, _) = Range(); _grid.RequestDelete(r0, r1); e.Handled = true; }
        }

        protected override void OnTextInput(TextInputEventArgs e)
        {
            base.OnTextInput(e);
            // Typing on a simple cell of an editable grid starts editing it with that text.
            if (S is not { IsReadOnly: false } s || _active.Row < 0 || string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0])) return;
            if (!IsInlineEditable(s, _active.Row, _active.Column)) return;
            _grid.BeginEdit(_active.Row, _active.Column, CellRect(_active.Row, _active.Column));
            _grid._editor.Text = e.Text;
            _grid._editor.CaretIndex = e.Text.Length;
            e.Handled = true;
        }

        static bool IsInlineEditable(ISqlGridSource s, int row, int col)
        {
            var v = s.Value(row, col);
            return v is not SqlTruncated && SqlTypes.KindOf(v, s.Columns[col].Kind) is not (SqlKind.Json or SqlKind.Xml or SqlKind.Binary or SqlKind.Array or SqlKind.Hstore)
                && SqlTypes.Text(v) is { } t && t.Length < 500 && !t.Contains('\n');
        }

        void Activate(int row, int col)
        {
            if (S is not { } s) return;
            if (!s.IsReadOnly && IsInlineEditable(s, row, col))
            {
                ScrollIntoView(row, col);
                _grid.BeginEdit(row, col, CellRect(row, col));
            }
            else s.Open(row, col);
        }

        void Select(int row, int col, bool extend)
        {
            if (!extend) _anchor = (row, col);
            ScrollIntoView(row, col);
            MoveActive((row, col));
            InvalidateVisual();
        }

        void SelectAll()
        {
            if (Rows == 0 || Cols == 0) return;
            _anchor = (0, 0);
            MoveActive((Rows - 1, Cols - 1));
            InvalidateVisual();
        }

        /// <summary>The focused cell moved (keyboard, pointer, automation): screen readers hear the new one.</summary>
        void MoveActive((int Row, int Column) to)
        {
            var old = _active;
            _active = to;
            _peer?.ActiveMoved(old, to);
        }

        /// <summary>"Set new UUID" (Ctrl+Shift+U): each selected cell of a UUID column of an editable grid gets a new random UUID.</summary>
        void SetNewUuids(ISqlGridSource s)
        {
            var (r0, r1, c0, c1) = Range();
            if (s.IsReadOnly || r0 < 0 || c0 < 0) return;
            for (var c = c0; c <= c1; c++)
                if (s.Columns[c].Kind == SqlKind.Uuid)
                    for (var r = r0; r <= r1; r++) s.SetValue(r, c, Guid.NewGuid().ToString());
        }

        public (int, int) RowRange => Range() is var (r0, r1, _, _) ? (r0, r1) : (-1, -1);

        (int R0, int R1, int C0, int C1) Range() =>
            (Math.Min(_anchor.Row, _active.Row), Math.Max(_anchor.Row, _active.Row), Math.Min(_anchor.Column, _active.Column), Math.Max(_anchor.Column, _active.Column));

        bool InSelection(int r, int c)
        {
            var (r0, r1, c0, c1) = Range();
            return r >= r0 && r <= r1 && c >= c0 && c <= c1;
        }

        void ScrollIntoView(int row, int col)
        {
            var (v, h) = (_grid._vertical, _grid._horizontal);
            var visible = Math.Max(1, (int)((Bounds.Height - _header) / _row));
            if (row < v.Value) v.Value = row;
            else if (row >= v.Value + visible) v.Value = Math.Min(v.Maximum, row - visible + 1);
            if (col < 0 || col >= _widths.Length) return;
            var viewWidth = Bounds.Width - Gutter;
            if (_lefts[col] < h.Value) h.Value = _lefts[col];
            else if (_lefts[col + 1] > h.Value + viewWidth) h.Value = Math.Min(h.Maximum, _lefts[col + 1] - viewWidth);
        }

        // ---- Copy and the context menu ----

        Task Copy(ISqlGridSource s, SqlCopyFormat format)
        {
            var (r0, r1, c0, c1) = Range();
            return r0 < 0 || c0 < 0 ? Task.CompletedTask : SqlGridCopy.CopyAsync(s, r0, r1, c0, c1, format);
        }

        ContextMenu BuildMenu(ISqlGridSource s)
        {
            MenuItem Item(string header, string? gesture, Action action, FluentIcons.Common.Symbol? icon = null) => new()
            {
                Header = header, InputGesture = gesture is null ? null : KeyGesture.Parse(gesture), Command = new CommunityToolkit.Mvvm.Input.RelayCommand(action),
                Icon = icon is { } i ? new FluentIcons.Avalonia.SymbolIcon { Symbol = i, Theme = AppThemes.Get("InlineIconTheme") } : null,
            };
            var (r0, r1, c0, c1) = Range();
            var menu = new ContextMenu();
            if (r0 >= 0 && s.MenuItems is { Count: > 0 } own)
            {
                foreach (var i in own)
                    menu.Items.Add(new MenuItem
                    {
                        Header = i.Header, Command = i.Command, InputGesture = i.Gesture is null ? null : KeyGesture.Parse(i.Gesture),
                        Icon = new FluentIcons.Avalonia.SymbolIcon { Symbol = Enum.TryParse<FluentIcons.Common.Symbol>(i.Icon, out var icon) ? icon : default, Theme = AppThemes.Get("InlineIconTheme") },
                    });
                menu.Items.Add(new Separator());
            }
            menu.Items.Add(Item("Copy", "Ctrl+C", () => _ = Copy(s, SqlCopyFormat.Tsv), FluentIcons.Common.Symbol.Copy));
            menu.Items.Add(Item("Copy with headers", "Ctrl+Shift+C", () => _ = Copy(s, SqlCopyFormat.TsvWithHeader)));
            var copyAs = Item("Copy as", null, () => { }, FluentIcons.Common.Symbol.ClipboardCode);
            copyAs.Items.Add(Item("CSV", null, () => _ = Copy(s, SqlCopyFormat.Csv)));
            copyAs.Items.Add(Item("JSON", null, () => _ = Copy(s, SqlCopyFormat.Json)));
            if (s.SqlOrigin is not null)
            {
                copyAs.Items.Add(Item("SQL INSERT", null, () => _ = Copy(s, SqlCopyFormat.Insert)));
                copyAs.Items.Add(Item("SQL IN list", null, () => _ = Copy(s, SqlCopyFormat.InList)));
            }
            if (c0 >= 0) copyAs.Items.Add(Item(c0 == c1 ? "Column name" : "Column names", null, () => _ = Ui.CopyTextAsync(string.Join(", ", s.Columns.Skip(c0).Take(c1 - c0 + 1).Select(c => c.Name)))));
            menu.Items.Add(copyAs);
            menu.Items.Add(Item("Select all", "Ctrl+A", SelectAll));
            if (r0 >= 0 && c0 >= 0)
            {
                menu.Items.Add(new Separator());
                var (ar, ac) = _active;
                menu.Items.Add(Item("View value…", "Enter", () => s.Open(ar, ac), FluentIcons.Common.Symbol.Eye));
                if (s.FilterByCell is { } filter) menu.Items.Add(Item("Filter by this value", null, () => filter(ar, ac), FluentIcons.Common.Symbol.Filter));
                if (s.SortColumn != ac) menu.Items.Add(Item($"Sort by {s.Columns[ac].Name}", null, () => s.Sort(ac), FluentIcons.Common.Symbol.ArrowSort));
                if (s.CanLoadFull(ar, ac)) menu.Items.Add(Item("Load full value", null, () => _ = s.LoadFullAsync(ar, ac)));
                if (!s.IsReadOnly)
                {
                    if (IsInlineEditable(s, ar, ac)) menu.Items.Add(Item("Edit cell", "F2", () => Activate(ar, ac), FluentIcons.Common.Symbol.Edit));
                    if (Enumerable.Range(c0, c1 - c0 + 1).Any(c => s.Columns[c].Kind == SqlKind.Uuid))
                        menu.Items.Add(Item("Set new UUID", "Ctrl+Shift+U", () => SetNewUuids(s)));
                    menu.Items.Add(Item("Set NULL", null, () =>
                    {
                        for (var r = r0; r <= r1; r++)
                            for (var c = c0; c <= c1; c++) s.SetValue(r, c, null);
                    }));
                    menu.Items.Add(Item(r0 == r1 ? "Delete row" : "Delete rows", "Delete", () => _grid.RequestDelete(r0, r1), FluentIcons.Common.Symbol.Delete));
                }
            }
            return menu;
        }

        // ---- Paint ----

        IBrush? Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var value) ? value as IBrush : null;

        /// <summary>A line laid out once (a TextLayout keeps its shaped lines; drawing a FormattedText lays it out again every frame).</summary>
        TextLayout Text(string text, IBrush? brush, Typeface face, double? size = null, bool strike = false) =>
            new(text, face, size ?? FontSize, brush, textDecorations: strike ? TextDecorations.Strikethrough : null);

        /// <summary>Preferences → SQL: the NULL text, the date format, the preview length.</summary>
        static SqlClientOptions Options => AppSettings.Current?.Preferences.Sql ?? DefaultOptions;
        static readonly SqlClientOptions DefaultOptions = new();

        static string CellText(object? v, SqlKind kind, int max)
        {
            if (v is null) return Options.NullText;
            if (kind is SqlKind.Timestamp or SqlKind.TimestampTz or SqlKind.Date && Options.FormatDate(SqlTypes.Text(v)) is { } formatted) return formatted;
            return SqlTypes.Display(v, kind, Math.Min(max, Options.MaxCellPreview));
        }

        static string? Badge(object? v, SqlKind columnKind) => SqlTypes.Badge(v, SqlTypes.KindOf(v, columnKind));

        public override void Render(DrawingContext ctx)
        {
            var bounds = new Rect(Bounds.Size);
            ctx.FillRectangle(Brushes.Transparent, bounds); // hit-testable everywhere
            if (S is not { } s || Cols == 0) return;
            if (_widths.Length != Cols) { Measure(); AutoWidths(); UpdateScroll(); }
            if (_texts.Count > 4000) ClearCells(); // scrolled far: what was laid out before is out of view
            if (_rowNumbers.Count > 1000) ClearRowNumbers();
            var (primary, secondary, tertiary) = (Brush("TextFillColorPrimaryBrush"), Brush("TextFillColorSecondaryBrush"), Brush("TextFillColorTertiaryBrush"));
            var line = new Pen(Brush("DividerStrokeColorDefaultBrush"), 1);
            var headerFill = Brush("SubtleFillColorSecondaryBrush");
            var selection = Brush("EditorSelectionBrush");
            var accent = Brush("AccentFillColorDefaultBrush");
            var (edited, inserted, deleted) = (Brush("SystemFillColorCautionBackgroundBrush"), Brush("DiffAddedWordBrush"), Brush("DiffRemovedWordBrush"));
            var (number, keyword, str) = (Brush("SyntaxNumberBrush") ?? primary, Brush("SyntaxKeywordBrush") ?? primary, Brush("SyntaxStringBrush") ?? primary);
            var badgeFill = Brush("SubtleFillColorTertiaryBrush") ?? headerFill;
            _tones = [primary, Brush("SystemFillColorSuccessBrush"), Brush("SystemFillColorCautionBrush"), Brush("SystemFillColorCriticalBrush"), tertiary];
            if (accent is ISolidColorBrush a)
            {
                _barFill = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(a.Color, 0.2);
                _trendPen = new Pen(accent, 1.25, lineJoin: PenLineJoin.Round);
            }
            var first = FirstRow;
            var last = Math.Min(Rows - 1, first + (int)((Bounds.Height - _header) / _row) + 1);
            var x0 = ScrollX;
            var firstCol = Math.Max(0, HitTest(new Point(Gutter, _header)).Column);
            var (r0, r1, c0, c1) = Range();
            var focused = IsFocused || _grid._editor.IsFocused;

            using (ctx.PushClip(new Rect(Gutter, _header, Math.Max(0, Bounds.Width - Gutter), Math.Max(0, Bounds.Height - _header))))
            {
                // Few draw calls per frame: pending-edit tints per cell, then the selection as one rectangle, the grid lines once per
                // row and column, the texts last.
                var lastCol = firstCol;
                while (lastCol + 1 < Cols && Gutter + _lefts[lastCol + 1] - x0 <= Bounds.Width) lastCol++;
                var rowsBottom = _header + (last - first + 1) * _row;
                var right = Math.Min(Bounds.Width, Gutter + TotalWidth - x0);
                if (!s.IsReadOnly)
                    for (var r = first; r <= last; r++)
                        for (var c = firstCol; c <= lastCol; c++)
                            if (s.State(r, c) switch { SqlCellState.Edited => edited, SqlCellState.Inserted => inserted, SqlCellState.Deleted => deleted, _ => null } is { } fill)
                                ctx.FillRectangle(fill, new Rect(Gutter + _lefts[c] - x0, _header + (r - first) * _row, _widths[c], _row));
                if (selection is not null && r0 >= 0 && c0 >= 0 && r1 >= first && r0 <= last)
                {
                    var (top, bottom) = (_header + (Math.Max(r0, first) - first) * _row, _header + (Math.Min(r1, last) - first + 1) * _row);
                    ctx.FillRectangle(selection, new Rect(Gutter + _lefts[c0] - x0, top, _lefts[c1 + 1] - _lefts[c0], bottom - top));
                }
                for (var c = firstCol; c <= lastCol; c++)
                {
                    var x = Gutter + _lefts[c + 1] - x0;
                    ctx.DrawLine(line, new Point(x, _header), new Point(x, rowsBottom));
                }
                for (var r = first; r <= last; r++)
                {
                    var y = _header + (r - first) * _row;
                    ctx.DrawLine(line, new Point(Gutter, y + _row), new Point(right, y + _row));
                    for (var c = firstCol; c <= lastCol; c++)
                        DrawCell(ctx, s, r, c, new Rect(Gutter + _lefts[c] - x0, y, _widths[c], _row), primary, tertiary, number, keyword, str, badgeFill);
                }
                if (_active is var (ar, ac) && ar >= first && ar <= last && ac >= 0 && ac < Cols && accent is not null)
                    ctx.DrawRectangle(null, new Pen(accent, focused ? 2 : 1), CellRect(ar, ac).Deflate(1));
            }

            // Header (sticky): name over type, sort arrow.
            if (headerFill is not null) ctx.FillRectangle(headerFill, new Rect(0, 0, Bounds.Width, _header));
            if (_headers.Length != Cols || _headerSort != (s.SortColumn, s.SortDescending))
            {
                ClearHeaders();
                (_headers, _headerSort) = (new (TextLayout, TextLayout)?[Cols], (s.SortColumn, s.SortDescending));
            }
            using (ctx.PushClip(new Rect(Gutter, 0, Math.Max(0, Bounds.Width - Gutter), _header)))
                for (var c = firstCol; c < Cols; c++)
                {
                    var x = Gutter + _lefts[c] - x0;
                    if (x > Bounds.Width) break;
                    if (_headers[c] is not var (name, type))
                    {
                        var col = s.Columns[c];
                        var arrow = s.SortColumn == c ? (s.SortDescending ? " ▼" : " ▲") : "";
                        (name, type) = (Text(col.Name + arrow, primary, _uiBold), Text(col.Type, tertiary, _mono, FontSize - 2));
                        _headers[c] = (name, type);
                    }
                    using (ctx.PushClip(new Rect(x, 0, _widths[c] - 1, _header)))
                    {
                        name.Draw(ctx, new Point(x + Pad, 3));
                        type.Draw(ctx, new Point(x + Pad, _header - type.Height - 3));
                    }
                    ctx.DrawLine(line, new Point(x + _widths[c], 0), new Point(x + _widths[c], _header));
                }
            ctx.DrawLine(line, new Point(0, _header), new Point(Bounds.Width, _header));

            // Row numbers (sticky).
            if (headerFill is not null) ctx.FillRectangle(headerFill, new Rect(0, _header, Gutter, Math.Max(0, Bounds.Height - _header)));
            using (ctx.PushClip(new Rect(0, _header, Gutter, Math.Max(0, Bounds.Height - _header))))
                for (var r = first; r <= last; r++)
                {
                    var y = _header + (r - first) * _row;
                    var selected = r >= r0 && r <= r1;
                    if (!_rowNumbers.TryGetValue((r, selected), out var n))
                        _rowNumbers[(r, selected)] = n = Text((r + 1).ToString(CultureInfo.CurrentCulture), selected ? primary : tertiary, _mono, FontSize - 1);
                    n.Draw(ctx, new Point(Gutter - Pad - n.Width, y + (_row - n.Height) / 2));
                }
            ctx.DrawLine(line, new Point(Gutter, 0), new Point(Gutter, Bounds.Height));
        }

        void DrawCell(DrawingContext ctx, ISqlGridSource s, int r, int c, Rect box,
            IBrush? primary, IBrush? tertiary, IBrush? number, IBrush? keyword, IBrush? str, IBrush? badgeFill)
        {
            if (!_texts.TryGetValue((r, c), out var cell))
            {
                var state = s.State(r, c);
                var v = s.Value(r, c);
                var columnKind = s.Columns[c].Kind;
                var kind = SqlTypes.KindOf(v, columnKind);
                var max = Math.Max(4, (int)(box.Width / _charWidth) + 2);
                var cue = s.Cue(r, c);
                var brush = cue.Tone != SqlTone.None ? _tones[(int)cue.Tone] : v is null ? tertiary : kind switch
                {
                    SqlKind.Number or SqlKind.Money => number,
                    SqlKind.Bool => keyword,
                    SqlKind.Json or SqlKind.Xml or SqlKind.Binary or SqlKind.Array => str,
                    _ => primary,
                };
                TextLayout? badge = null;
                if (Badge(v, columnKind) is { } b && !_badges.TryGetValue(b, out badge)) _badges[b] = badge = Text(b, tertiary, _ui, FontSize - 3);
                var text = Text(CellText(v, kind, max), brush, v is null ? _monoItalic : _mono, strike: state == SqlCellState.Deleted);
                var width = text.Width + (badge is null ? 0 : badge.Width + 12) + (cue.Dot ? Dot + 4 : 0);
                _texts[(r, c)] = cell = new Cell(text, badge, SqlTypes.IsRightAligned(kind) && v is not null, width, cue);
            }
            if (cell.Cue.Bar > 0 && _barFill is not null)
                ctx.FillRectangle(_barFill, new Rect(box.X + 1, box.Y + 2, Math.Max(2, (box.Width - 2) * Math.Min(1, cell.Cue.Bar)), box.Height - 4));
            if (cell.Cue.Trend is { Count: > 1 } trend && _trendPen is not null) DrawTrend(ctx, trend, box.Deflate(new Thickness(Pad, 4)));
            // Only a cell whose content overflows it is clipped (most fit: one draw call, no clip).
            using (cell.Width > box.Width - Pad - 2 ? ctx.PushClip(box.Deflate(new Thickness(Pad, 0, 2, 0))) : default(DrawingContext.PushedState?))
            {
                var left = box.X + Pad;
                if (cell.Cue.Dot && _tones[(int)cell.Cue.Tone] is { } dot)
                {
                    ctx.DrawEllipse(dot, null, new Point(left + Dot / 2, box.Y + box.Height / 2), Dot / 2, Dot / 2);
                    left += Dot + 4;
                }
                if (cell.Badge is { } b)
                {
                    var pill = new Rect(left, box.Y + (box.Height - b.Height - 2) / 2, b.Width + 8, b.Height + 2);
                    if (badgeFill is not null) ctx.DrawRectangle(badgeFill, null, pill, 3, 3);
                    b.Draw(ctx, new Point(pill.X + 4, pill.Y + 1));
                    left = pill.Right + 4;
                }
                var text = cell.Text;
                var x = cell.RightAligned ? Math.Max(left, box.Right - Pad - text.Width) : left;
                text.Draw(ctx, new Point(x, box.Y + (box.Height - text.Height) / 2));
            }
        }

        const double Dot = 7;

        /// <summary>A sparkline across the cell: the values from zero to their own maximum, oldest at the left.</summary>
        void DrawTrend(DrawingContext ctx, IReadOnlyList<double> values, Rect box)
        {
            var max = 0d;
            foreach (var v in values) max = Math.Max(max, v);
            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
                for (var i = 0; i < values.Count; i++)
                {
                    var p = new Point(box.X + box.Width * i / (values.Count - 1), box.Bottom - (max > 0 ? box.Height * values[i] / max : 0));
                    if (i == 0) g.BeginFigure(p, false);
                    else g.LineTo(p);
                }
            ctx.DrawGeometry(null, _trendPen, geometry);
        }

        // ---- Automation ----

        protected override AutomationPeer OnCreateAutomationPeer() => _peer = new GridPeer(this);

        protected override void OnGotFocus(FocusChangedEventArgs e)
        {
            base.OnGotFocus(e);
            InvalidateVisual();
        }

        protected override void OnLostFocus(FocusChangedEventArgs e)
        {
            base.OnLostFocus(e);
            InvalidateVisual();
        }

        /// <summary>What a screen reader says for a cell: its one-line text, NULL as "null", binary as type and size, JSON on one line.</summary>
        string Speech(int row, int col)
        {
            if (S is not { } s || row >= Rows || col >= Cols) return "";
            var v = s.Value(row, col);
            var kind = SqlTypes.KindOf(v, s.Columns[col].Kind);
            if (v is null) return "null";
            if (kind == SqlKind.Bool && SqlTypes.Bool(v) is { } b) return b ? "true" : "false";
            var text = CellText(v, kind, 200);
            return v is SqlTruncated ? text.TrimEnd(' ', '…') + ", value cut, open the viewer for the rest" : text.Length == 0 ? "empty" : text;
        }

        /// <summary>A column header for screen readers: name, type and sort order.</summary>
        string HeaderSpeech(int col)
        {
            if (S is not { } s || col >= Cols) return "";
            var c = s.Columns[col];
            var sort = s.SortColumn == col ? s.SortDescending ? ", sorted descending" : ", sorted ascending" : "";
            return c.Type.Length > 0 ? $"{c.Name}, {c.Type}{sort}" : c.Name + sort;
        }

        Rect ToRoot(Rect box) =>
            TopLevel.GetTopLevel(this) is { } root && this.TransformToVisual(root) is { } transform ? box.TransformToAABB(transform) : default;

        /// <summary>
        /// The grid as screen readers see it: a DataGrid ("1,500 rows, 5 columns") whose children are the column headers (name and
        /// type) and the rows in view, each with its cells in view, plus the focused cell wherever it is; peers exist only for those
        /// (virtualized like the paint). Cells are selectable (the rectangular selection) and focusable (the focused cell); moving the
        /// focused cell raises its selection change, so the reader says the new cell's value.
        /// </summary>
        sealed class GridPeer(GridCanvas canvas) : ControlAutomationPeer(canvas), ISelectionProvider
        {
            readonly Dictionary<int, RowPeer> _rows = [];
            HeaderPeer? _header;

            internal GridCanvas Canvas => canvas;

            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.DataGrid;
            protected override string GetClassNameCore() => "SqlGrid";

            protected override string? GetHelpTextCore() => base.GetHelpTextCore() is { Length: > 0 } help ? help
                : $"{canvas.Rows.ToString("N0", CultureInfo.CurrentCulture)} row{(canvas.Rows == 1 ? "" : "s")}, {canvas.Cols} column{(canvas.Cols == 1 ? "" : "s")}";

            protected override IReadOnlyList<AutomationPeer> GetChildrenCore()
            {
                if (canvas.Cols == 0 || canvas._widths.Length != canvas.Cols) return [];
                var (first, last) = canvas.VisibleRows();
                var active = canvas._active.Row;
                foreach (var r in _rows.Keys.Where(r => (r < first || r > last) && r != active).ToList()) _rows.Remove(r);
                List<AutomationPeer> children = [_header ??= new HeaderPeer(this)];
                if (active >= 0 && active < first) children.Add(Row(active));
                for (var r = first; r <= last; r++) children.Add(Row(r));
                if (active > last && active < canvas.Rows) children.Add(Row(active));
                return children;
            }

            RowPeer Row(int row)
            {
                if (!_rows.TryGetValue(row, out var peer)) _rows[row] = peer = new RowPeer(this, row);
                return peer;
            }

            internal CellPeer? Cell(int row, int col) =>
                row >= 0 && row < canvas.Rows && col >= 0 && col < canvas.Cols ? Row(row).Cell(col) : null;

            /// <summary>The rows or columns themselves changed: every peer is dropped.</summary>
            public void Reset()
            {
                _rows.Clear();
                _header = null;
                InvalidateChildren();
            }

            public void Scrolled() => InvalidateChildren();

            public void ActiveMoved((int Row, int Column) old, (int Row, int Column) now)
            {
                if (old == now) return;
                InvalidateChildren(); // the focused cell's row may be one out of view
                if (Cell(old.Row, old.Column) is { } was && !canvas.InSelection(old.Row, old.Column))
                    was.RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, true, false);
                Cell(now.Row, now.Column)?.RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, false, true);
                RaisePropertyChangedEvent(SelectionPatternIdentifiers.SelectionProperty, null, null);
            }

            bool ISelectionProvider.CanSelectMultiple => true;
            bool ISelectionProvider.IsSelectionRequired => false;

            /// <summary>The selected cells among those in view (a selection of a million cells isn't listed), the focused one first.</summary>
            IReadOnlyList<AutomationPeer> ISelectionProvider.GetSelection()
            {
                List<AutomationPeer> selected = [];
                if (Cell(canvas._active.Row, canvas._active.Column) is { } focused) selected.Add(focused);
                var (r0, r1) = canvas.VisibleRows();
                var (c0, c1) = canvas.VisibleColumns();
                for (var r = r0; r <= r1; r++)
                    for (var c = c0; c <= c1; c++)
                        if ((r, c) != canvas._active && canvas.InSelection(r, c) && Cell(r, c) is { } cell) selected.Add(cell);
                return selected;
            }
        }

        /// <summary>A part of the drawn grid (header row, header, row, cell): no control of its own; the canvas holds focus.</summary>
        abstract class PartPeer(GridPeer grid) : UnrealizedElementAutomationPeer
        {
            protected GridPeer Grid => grid;
            protected GridCanvas Canvas => grid.Canvas;
            protected override string? GetAcceleratorKeyCore() => null;
            protected override string? GetAccessKeyCore() => null;
            protected override string? GetAutomationIdCore() => null;
            protected override AutomationPeer? GetLabeledByCore() => null;
            protected override AutomationPeer GetParentCore() => grid;
            protected override bool IsContentElementCore() => true;
            protected override bool IsControlElementCore() => true;
            protected override bool IsEnabledCore() => Canvas.IsEffectivelyEnabled;
            protected override string GetClassNameCore() => "SqlGridPart";
            protected abstract Rect Box();
            protected override Rect GetBoundingRectangleCore() => Canvas.ToRoot(Box());
        }

        sealed class HeaderPeer(GridPeer grid) : PartPeer(grid)
        {
            readonly Dictionary<int, HeaderItemPeer> _items = [];
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Header;
            protected override string GetNameCore() => "Column headers";
            protected override Rect Box() => new(0, 0, Canvas.Bounds.Width, Canvas._header);

            protected override IReadOnlyList<AutomationPeer> GetOrCreateChildrenCore()
            {
                var (first, last) = Canvas.VisibleColumns();
                var active = Canvas._active.Column;
                foreach (var c in _items.Keys.Where(c => (c < first || c > last) && c != active).ToList()) _items.Remove(c);
                List<AutomationPeer> items = [];
                if (active >= 0 && active < first) items.Add(Item(active));
                for (var c = first; c <= last; c++) items.Add(Item(c));
                if (active > last && active < Canvas.Cols) items.Add(Item(active));
                return items;
            }

            HeaderItemPeer Item(int col)
            {
                if (!_items.TryGetValue(col, out var peer)) _items[col] = peer = new HeaderItemPeer(Grid, this, col);
                return peer;
            }
        }

        sealed class HeaderItemPeer(GridPeer grid, HeaderPeer header, int col) : PartPeer(grid)
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.HeaderItem;
            protected override string GetNameCore() => Canvas.HeaderSpeech(col);
            protected override string? GetHelpTextCore() => "Click to sort by this column";
            protected override AutomationPeer GetParentCore() => header;
            protected override Rect Box() => col < Canvas._widths.Length ? Canvas.HeaderRect(col) : default;
        }

        sealed class RowPeer(GridPeer grid, int row) : PartPeer(grid)
        {
            readonly Dictionary<int, CellPeer> _cells = [];
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.DataItem;
            protected override string GetNameCore() => $"Row {(row + 1).ToString("N0", CultureInfo.CurrentCulture)}";
            protected override Rect Box() => Canvas.RowRect(row);

            protected override IReadOnlyList<AutomationPeer> GetOrCreateChildrenCore()
            {
                var (first, last) = Canvas.VisibleColumns();
                var active = Canvas._active.Row == row ? Canvas._active.Column : -1;
                foreach (var c in _cells.Keys.Where(c => (c < first || c > last) && c != active).ToList()) _cells.Remove(c);
                List<AutomationPeer> cells = [];
                if (active >= 0 && active < first) cells.Add(Cell(active));
                for (var c = first; c <= last; c++) cells.Add(Cell(c));
                if (active > last && active < Canvas.Cols) cells.Add(Cell(active));
                return cells;
            }

            public CellPeer Cell(int col)
            {
                if (!_cells.TryGetValue(col, out var peer)) _cells[col] = peer = new CellPeer(Grid, this, row, col);
                return peer;
            }
        }

        /// <summary>One cell: its value as the name, the column and row as help text; selectable and focusable.</summary>
        sealed class CellPeer(GridPeer grid, RowPeer rowPeer, int row, int col) : PartPeer(grid), ISelectionItemProvider
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Custom;
            protected override string GetLocalizedControlTypeCore() => "cell";
            protected override string GetNameCore() => Canvas.Speech(row, col);
            protected override string? GetHelpTextCore() => Canvas.S is { } s && col < s.Columns.Count
                ? $"{s.Columns[col].Name}, row {(row + 1).ToString("N0", CultureInfo.CurrentCulture)}" : null;
            protected override AutomationPeer GetParentCore() => rowPeer;
            protected override Rect Box() => col < Canvas._widths.Length ? Canvas.CellRect(row, col) : default;
            protected override bool IsKeyboardFocusableCore() => Canvas.Focusable;
            protected override bool HasKeyboardFocusCore() => Canvas.IsFocused && Canvas._active == (row, col);

            protected override void SetFocusCore()
            {
                Canvas.Select(row, col, extend: false);
                Canvas.Focus();
            }

            protected override void BringIntoViewCore() => Canvas.ScrollIntoView(row, col);

            public bool IsSelected => Canvas.InSelection(row, col);
            public ISelectionProvider SelectionContainer => Grid;
            public void Select() => Canvas.Select(row, col, extend: false);
            public void AddToSelection() => Canvas.Select(row, col, extend: true); // the selection is a rectangle: it grows to the cell
            public void RemoveFromSelection() { } // a rectangle can't lose one cell
        }
    }
}
