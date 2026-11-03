using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PostFree.Core.Sql;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The results grid of the SQL client (query results and the table data editor): one drawn control that paints only the cells in
/// view, so a million rows or a hundred columns cost what fits the screen. Sticky header (name and type, sort arrow) and row numbers;
/// type-aware cells (NULL apart from empty, JSON / XML / array badges, binary as type and size, numbers right-aligned, booleans as
/// checks, pending edits tinted); columns sized from a sample and resizable by their header edge; a rectangular selection
/// (click, Shift, drag, arrows, Ctrl+A) copied with Ctrl+C. Double-click or Enter opens the value viewer, or edits a simple cell
/// in place where the source is editable.
/// </summary>
// NOTE: screen readers get the grid as one named element (no per-cell automation peers); the DrawnRowsPeer pattern is the upgrade.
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
        _vertical.ValueChanged += (_, _) => _canvas.InvalidateVisual();
        _horizontal.ValueChanged += (_, _) => _canvas.InvalidateVisual();
        _editor.Theme = (Avalonia.Styling.ControlTheme?)Application.Current?.FindResource("CellBoxTheme") ?? _editor.Theme;
        _editor.Bind(TextBox.FontFamilyProperty, _editor.GetResourceObservable("MonoFont"));
        _editor.KeyDown += Editor_KeyDown;
        _editor.LostFocus += (_, _) => CommitEdit();
        AutomationProperties.SetName(this, "Results grid");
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
        _editor.Text = value is null ? "" : SqlTypes.Text(value);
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
        if (!(before is null && text.Length == 0) && SqlTypes.Text(before) != text) s.SetValue(at.Row, at.Column, text);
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
        const double Gutter = 52, MinColumn = 48, MaxAutoWidth = 360, Pad = 6, ResizeGrip = 4;
        readonly SqlGrid _grid;
        double[] _widths = [];
        double[] _lefts = [];
        double _row = 22, _header = 38, _charWidth = 7.5;
        (int Row, int Column) _anchor = (-1, -1), _active = (-1, -1);
        int _resizing = -1;
        double _resizeStart, _resizeWidth;
        bool _dragging;
        readonly Dictionary<(int, int), FormattedText> _texts = [];
        Typeface _mono, _ui;

        static GridCanvas() => FocusableProperty.OverrideDefaultValue<GridCanvas>(true);

        public GridCanvas(SqlGrid grid)
        {
            _grid = grid;
            ClipToBounds = true;
            ActualThemeVariantChanged += (_, _) => { _texts.Clear(); InvalidateVisual(); };
        }

        ISqlGridSource? S => _grid._source;
        int Rows => S?.RowCount ?? 0;
        int Cols => S?.Columns.Count ?? 0;

        // ---- Layout ----

        public void Reset(bool columnsChanged)
        {
            _texts.Clear();
            if (columnsChanged)
            {
                _anchor = _active = (Rows > 0 && Cols > 0 ? 0 : -1, Cols > 0 ? 0 : -1);
                Measure();
                AutoWidths();
            }
            if (_active.Row >= Rows) _active = _anchor = (Rows - 1, _active.Column);
            UpdateScroll();
            InvalidateVisual();
        }

        void Measure()
        {
            var family = this.TryFindResource("MonoFont", out var f) && f is FontFamily ff ? ff : FontFamily.Default;
            _mono = new Typeface(family);
            _ui = new Typeface(Avalonia.Controls.Documents.TextElement.GetFontFamily(this));
            var size = FontSize;
            var probe = new FormattedText("0000000000", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _mono, size, null);
            _charWidth = probe.Width / 10;
            _row = Math.Ceiling(probe.Height + 6);
            _header = Math.Ceiling(probe.Height * 2 + 6);
        }

        double FontSize => Avalonia.Controls.Documents.TextElement.GetFontSize(this);

        /// <summary>Widths from the header, the type and the first 200 rows' text, capped; then the left edges.</summary>
        void AutoWidths()
        {
            if (S is not { } s) { _widths = []; _lefts = []; return; }
            _widths = new double[s.Columns.Count];
            var sample = Math.Min(s.RowCount, 200);
            for (var c = 0; c < _widths.Length; c++)
            {
                var col = s.Columns[c];
                var chars = Math.Max(col.Name.Length + 2, Math.Min(col.Type.Length, 24));
                for (var r = 0; r < sample; r++)
                {
                    var v = s.Value(r, c);
                    var len = v is null ? Options.NullText.Length : CellText(v, SqlTypes.KindOf(v, col.Kind), 60).Length + (Badge(v, col.Kind) is { } b ? b.Length + 2 : 0);
                    if (len > chars) chars = len;
                }
                _widths[c] = Math.Clamp(chars * _charWidth + Pad * 2 + 4, MinColumn, MaxAutoWidth);
            }
            Lefts();
        }

        void Lefts()
        {
            _lefts = new double[_widths.Length + 1];
            for (var c = 0; c < _widths.Length; c++) _lefts[c + 1] = _lefts[c] + _widths[c];
        }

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
                var x = p.X - Gutter + ScrollX;
                col = Array.BinarySearch(_lefts, x);
                col = col >= 0 ? Math.Min(col, Cols - 1) : Math.Min(~col - 1, Cols - 1);
            }
            return (row, col);
        }

        Rect CellRect(int row, int col) =>
            new(Gutter + _lefts[col] - ScrollX, _header + (row - FirstRow) * _row, _widths[col], _row);

        /// <summary>The column whose right edge is under the pointer (header only), or -1.</summary>
        int ResizeEdgeAt(Point p)
        {
            if (p.Y >= _header || p.X < Gutter) return -1;
            var x = p.X - Gutter + ScrollX;
            for (var c = 0; c < Cols; c++)
                if (Math.Abs(_lefts[c + 1] - x) <= ResizeGrip) return c;
            return -1;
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
                (_resizing, _resizeStart, _resizeWidth) = (edge, p.X, _widths[edge]);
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
                    _active = (row, Cols - 1);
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
                _texts.Clear();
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
                    _active = (row, col);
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

        static string? Tip(ISqlGridSource s, int row, int col)
        {
            var v = s.Value(row, col);
            var column = s.Columns[col];
            var kind = SqlTypes.KindOf(v, column.Kind);
            if (v is null) return $"NULL · {column.Type}";
            if (v is SqlTruncated) return $"Large value: only the first {SqlTypes.Size(SqlTypes.CellCap)} was read. Double-click to view it.";
            return kind switch
            {
                SqlKind.TimestampTz => SqlTypes.LocalTime(SqlTypes.Text(v)),
                SqlKind.Binary => SqlTypes.Display(v, kind) + " · double-click to view",
                SqlKind.Json or SqlKind.Xml or SqlKind.Array => "Double-click to view",
                _ => SqlTypes.Text(v) is { Length: > 60 } t ? (t.Length > 2000 ? t[..2000] + "…" : t) : null,
            };
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (S is not { } s || Rows == 0 || Cols == 0) return;
            var ctrl = e.KeyModifiers.HasFlag(ShortcutKeys.CommandModifier);
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            if (ctrl && e.Key == Key.C) { _ = Copy(s, shift ? Format.TsvWithHeader : Format.Tsv); e.Handled = true; return; }
            if (ctrl && e.Key == Key.A) { SelectAll(); e.Handled = true; return; }
            var page = Math.Max(1, (int)((Bounds.Height - _header) / _row) - 1);
            var (r, c) = _active;
            (int, int)? to = e.Key switch
            {
                Key.Down => (r + 1, c),
                Key.Up => (r - 1, c),
                Key.Left => (r, c - 1),
                Key.Right or Key.Tab when !shift || e.Key == Key.Right => (r, c + 1),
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
            _active = (row, col);
            if (!extend) _anchor = _active;
            ScrollIntoView(row, col);
            InvalidateVisual();
        }

        void SelectAll()
        {
            if (Rows == 0 || Cols == 0) return;
            (_anchor, _active) = ((0, 0), (Rows - 1, Cols - 1));
            InvalidateVisual();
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

        enum Format { Tsv, TsvWithHeader, Csv, Json }

        Task Copy(ISqlGridSource s, Format format)
        {
            var (r0, r1, c0, c1) = Range();
            if (r0 < 0 || c0 < 0) return Task.CompletedTask;
            return Ui.CopyTextAsync(format switch
            {
                Format.Csv => SqlGridCopy.Csv(s, r0, r1, c0, c1),
                Format.Json => SqlGridCopy.Json(s, r0, r1, c0, c1),
                _ => SqlGridCopy.Tsv(s, r0, r1, c0, c1, format == Format.TsvWithHeader),
            });
        }

        ContextMenu BuildMenu(ISqlGridSource s)
        {
            MenuItem Item(string header, string? gesture, Action action) =>
                new() { Header = header, InputGesture = gesture is null ? null : KeyGesture.Parse(gesture), Command = new CommunityToolkit.Mvvm.Input.RelayCommand(action) };
            var (r0, r1, c0, c1) = Range();
            var menu = new ContextMenu();
            menu.Items.Add(Item("Copy", "Ctrl+C", () => _ = Copy(s, Format.Tsv)));
            menu.Items.Add(Item("Copy with headers", "Ctrl+Shift+C", () => _ = Copy(s, Format.TsvWithHeader)));
            menu.Items.Add(Item("Copy as CSV", null, () => _ = Copy(s, Format.Csv)));
            menu.Items.Add(Item("Copy as JSON", null, () => _ = Copy(s, Format.Json)));
            if (r0 >= 0 && c0 >= 0)
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(Item("View value…", "Enter", () => s.Open(_active.Row, _active.Column)));
                if (!s.IsReadOnly)
                {
                    if (IsInlineEditable(s, _active.Row, _active.Column)) menu.Items.Add(Item("Edit cell", "F2", () => Activate(_active.Row, _active.Column)));
                    menu.Items.Add(Item("Set NULL", null, () =>
                    {
                        for (var r = r0; r <= r1; r++)
                            for (var c = c0; c <= c1; c++) s.SetValue(r, c, null);
                    }));
                    menu.Items.Add(Item(r0 == r1 ? "Delete row" : "Delete rows", "Delete", () => _grid.RequestDelete(r0, r1)));
                }
            }
            return menu;
        }

        // ---- Paint ----

        IBrush? Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var value) ? value as IBrush : null;

        FormattedText Text(string text, IBrush? brush, Typeface face, double? size = null, bool strike = false)
        {
            var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, size ?? FontSize, brush);
            if (strike) ft.SetTextDecorations(TextDecorations.Strikethrough);
            return ft;
        }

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
            var (primary, secondary, tertiary) = (Brush("TextFillColorPrimaryBrush"), Brush("TextFillColorSecondaryBrush"), Brush("TextFillColorTertiaryBrush"));
            var line = new Pen(Brush("DividerStrokeColorDefaultBrush"), 1);
            var headerFill = Brush("SubtleFillColorSecondaryBrush");
            var selection = Brush("EditorSelectionBrush");
            var accent = Brush("AccentFillColorDefaultBrush");
            var (edited, inserted, deleted) = (Brush("SystemFillColorCautionBackgroundBrush"), Brush("DiffAddedWordBrush"), Brush("DiffRemovedWordBrush"));
            var (number, keyword, str) = (Brush("SyntaxNumberBrush") ?? primary, Brush("SyntaxKeywordBrush") ?? primary, Brush("SyntaxStringBrush") ?? primary);
            var badgeFill = Brush("SubtleFillColorTertiaryBrush") ?? headerFill;
            var first = FirstRow;
            var last = Math.Min(Rows - 1, first + (int)((Bounds.Height - _header) / _row) + 1);
            var x0 = ScrollX;
            var firstCol = Math.Max(0, HitTest(new Point(Gutter, _header)).Column);
            var (r0, r1, c0, c1) = Range();
            var focused = IsFocused || _grid._editor.IsFocused;

            using (ctx.PushClip(new Rect(Gutter, _header, Math.Max(0, Bounds.Width - Gutter), Math.Max(0, Bounds.Height - _header))))
            {
                for (var r = first; r <= last; r++)
                {
                    var y = _header + (r - first) * _row;
                    for (var c = firstCol; c < Cols; c++)
                    {
                        var x = Gutter + _lefts[c] - x0;
                        if (x > Bounds.Width) break;
                        var box = new Rect(x, y, _widths[c], _row);
                        var state = s.State(r, c);
                        var fill = state switch { SqlCellState.Edited => edited, SqlCellState.Inserted => inserted, SqlCellState.Deleted => deleted, _ => null };
                        if (fill is not null) ctx.FillRectangle(fill, box);
                        if (r >= r0 && r <= r1 && c >= c0 && c <= c1 && selection is not null) ctx.FillRectangle(selection, box);
                        ctx.DrawLine(line, box.TopRight, box.BottomRight);
                        DrawCell(ctx, s, r, c, box, state, primary, tertiary, number, keyword, str, badgeFill);
                    }
                    ctx.DrawLine(line, new Point(Gutter, y + _row), new Point(Math.Min(Bounds.Width, Gutter + TotalWidth - x0), y + _row));
                }
                if (_active is var (ar, ac) && ar >= first && ar <= last && ac >= 0 && ac < Cols && accent is not null)
                    ctx.DrawRectangle(null, new Pen(accent, focused ? 2 : 1), CellRect(ar, ac).Deflate(1));
            }

            // Header (sticky): name over type, sort arrow.
            if (headerFill is not null) ctx.FillRectangle(headerFill, new Rect(0, 0, Bounds.Width, _header));
            using (ctx.PushClip(new Rect(Gutter, 0, Math.Max(0, Bounds.Width - Gutter), _header)))
                for (var c = firstCol; c < Cols; c++)
                {
                    var x = Gutter + _lefts[c] - x0;
                    if (x > Bounds.Width) break;
                    var col = s.Columns[c];
                    var arrow = s.SortColumn == c ? (s.SortDescending ? " ▼" : " ▲") : "";
                    using (ctx.PushClip(new Rect(x, 0, _widths[c] - 1, _header)))
                    {
                        var name = Text(col.Name + arrow, primary, new Typeface(_ui.FontFamily, FontStyle.Normal, FontWeight.SemiBold));
                        ctx.DrawText(name, new Point(x + Pad, 3));
                        var type = Text(col.Type, tertiary, _mono, FontSize - 2);
                        ctx.DrawText(type, new Point(x + Pad, _header - type.Height - 3));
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
                    var n = Text((r + 1).ToString(CultureInfo.CurrentCulture), r >= r0 && r <= r1 ? primary : tertiary, _mono, FontSize - 1);
                    ctx.DrawText(n, new Point(Gutter - Pad - n.Width, y + (_row - n.Height) / 2));
                }
            ctx.DrawLine(line, new Point(Gutter, 0), new Point(Gutter, Bounds.Height));
            if (_texts.Count > 4000) _texts.Clear();
        }

        void DrawCell(DrawingContext ctx, ISqlGridSource s, int r, int c, Rect box, SqlCellState state,
            IBrush? primary, IBrush? tertiary, IBrush? number, IBrush? keyword, IBrush? str, IBrush? badgeFill)
        {
            var v = s.Value(r, c);
            var columnKind = s.Columns[c].Kind;
            var kind = SqlTypes.KindOf(v, columnKind);
            if (!_texts.TryGetValue((r, c), out var text))
            {
                var max = Math.Max(4, (int)(box.Width / _charWidth) + 2);
                var brush = v is null ? tertiary : kind switch
                {
                    SqlKind.Number or SqlKind.Money => number,
                    SqlKind.Bool => keyword,
                    SqlKind.Json or SqlKind.Xml or SqlKind.Binary or SqlKind.Array => str,
                    _ => primary,
                };
                var face = v is null ? new Typeface(_mono.FontFamily, FontStyle.Italic) : _mono;
                text = Text(CellText(v, kind, max), brush, face, strike: state == SqlCellState.Deleted);
                _texts[(r, c)] = text;
            }
            using (ctx.PushClip(box.Deflate(new Thickness(Pad, 0, 2, 0))))
            {
                var badge = Badge(v, columnKind);
                var left = box.X + Pad;
                if (badge is not null)
                {
                    var b = Text(badge, tertiary, _ui, FontSize - 3);
                    var pill = new Rect(left, box.Y + (box.Height - b.Height - 2) / 2, b.Width + 8, b.Height + 2);
                    if (badgeFill is not null) ctx.DrawRectangle(badgeFill, null, pill, 3, 3);
                    ctx.DrawText(b, new Point(pill.X + 4, pill.Y + 1));
                    left = pill.Right + 4;
                }
                var x = SqlTypes.IsRightAligned(kind) && v is not null ? Math.Max(left, box.Right - Pad - text.Width) : left;
                ctx.DrawText(text, new Point(x, box.Y + (box.Height - text.Height) / 2));
            }
        }
    }
}
