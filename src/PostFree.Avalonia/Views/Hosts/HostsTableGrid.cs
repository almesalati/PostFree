using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public enum HostsTableCell { Text, Status, Environment, Labels }

/// <summary>A column of the hosts table: its id (saved, and the key of <see cref="HostsTableRow.Comparers"/>), title, width, and what its cells show.</summary>
public sealed class HostsTableColumn(string id, string title, double width, Func<HostsTableRow, string> text, HostsTableCell kind = HostsTableCell.Text)
{
    public string Id { get; } = id;
    public string Title { get; } = title;
    public double Width { get; set; } = width;
    public bool IsVisible { get; set; } = true;
    public Func<HostsTableRow, string> Text { get; } = text;
    public HostsTableCell Kind { get; } = kind;
}

/// <summary>
/// The hosts table's rows: one drawn control painting only the cells in view, with no control per row or cell, so opening, sorting and
/// filtering cost what fits the screen. Selection is by row object in the view-model, so it survives sorts and reloads at no cost. Text
/// is shaped once per value and column: the same user or folder down a column, or the same rows after a sort, shape nothing.
/// Ctrl+click toggles, Shift+click and Shift+arrows extend from the last plain click, Ctrl+A selects all. Screen readers get the
/// list and its rows from <see cref="DrawnRowsPeer"/>, each row read with its column values.
/// </summary>
public sealed class HostsTableGrid : DrawnRowList, IDrawnRows
{
    /// <summary>The pill's tint over its text colour, as PillTheme.</summary>
    const double PillTint = 0.14;

    readonly Dictionary<(string Text, string Column), TextLayout> _texts = [];
    readonly Dictionary<(string Text, string Brush, bool Pill), TextLayout> _captions = [];
    readonly Dictionary<string, IBrush?> _brushes = [];
    readonly Dictionary<string, IBrush?> _tints = [];
    HostsTableTabViewModel? _tab;
    HostsTableRow? _current, _anchor;
    int _currentIndex = -1;
    double[] _lefts = [];
    List<HostsTableColumn> _shown = [];
    (int Row, int Column) _tipFor = (-1, -1);

    public HostsTableGrid()
    {
        Columns =
        [
            new("status", "Status", 72, r => r.Node.ReachText, HostsTableCell.Status),
            new("name", "Name", 170, r => r.Name),
            new("address", "Address", 150, r => r.Address),
            new("port", "Port", 64, r => r.Port),
            new("user", "User", 90, r => r.User),
            new("signin", "Sign-in", 125, r => r.SignIn),
            new("environment", "Environment", 112, r => r.Environment, HostsTableCell.Environment),
            new("labels", "Labels", 130, r => r.LabelsText, HostsTableCell.Labels),
            new("folder", "Folder", 130, r => r.Folder),
            new("os", "OS", 84, r => r.Os),
            new("protocols", "Protocols", 96, r => r.Protocols),
            new("jumps", "Jump hosts", 100, r => r.JumpHosts),
            new("lastused", "Last used", 130, r => r.LastUsed),
        ];
        ColumnsUpdated();
        ResourcesChanged += (_, _) => InvalidateMeasure(); // the density
    }

    /// <summary>Every column, in the order they show in.</summary>
    public List<HostsTableColumn> Columns { get; }

    internal IReadOnlyList<HostsTableColumn> Shown => _shown;
    internal double[] Lefts => _lefts;
    internal double RowHeightShown => RowExtent;

    /// <summary>Column widths, order or visibility changed (the header follows).</summary>
    public event Action? ColumnsChanged;

    void ColumnsUpdated()
    {
        _shown = [.. Columns.Where(c => c.IsVisible)];
        _lefts = DrawnColumns.Lefts([.. _shown.Select(c => c.Width)]);
        InvalidateMeasure();
        InvalidateVisual();
        ColumnsChanged?.Invoke();
    }

    public void SetVisible(HostsTableColumn column, bool visible)
    {
        column.IsVisible = visible;
        ColumnsUpdated();
    }

    /// <summary>A header's edge was dragged: the shaped text of that column is cut to another width.</summary>
    public void Resize(HostsTableColumn column, double width)
    {
        column.Width = Math.Max(DrawnColumns.MinWidth, width);
        foreach (var key in _texts.Keys.Where(k => k.Column == column.Id).ToList())
        {
            _texts[key].Dispose();
            _texts.Remove(key);
        }
        ColumnsUpdated();
    }

    /// <summary>A header was dragged onto another column's place.</summary>
    public void Move(HostsTableColumn column, HostsTableColumn to)
    {
        var at = Columns.IndexOf(to);
        Columns.Remove(column);
        Columns.Insert(at, column);
        ColumnsUpdated();
    }

    public HostsTableTabViewModel? Tab
    {
        get => _tab;
        set
        {
            if (_tab == value) return;
            if (_tab is { } old)
            {
                old.RowsChanged -= OnRowsChanged;
                old.CellsChanged -= InvalidateVisual;
                old.SelectionChanged -= SelectionReplaced;
            }
            _tab = value;
            if (value is not null)
            {
                value.RowsChanged += OnRowsChanged;
                value.CellsChanged += InvalidateVisual;
                value.SelectionChanged += SelectionReplaced;
            }
            OnRowsChanged();
        }
    }

    IReadOnlyList<HostsTableRow> Rows => _tab?.Rows ?? [];

    void OnRowsChanged()
    {
        _currentIndex = _current is null ? -1 : IndexOf(_current);
        if (_currentIndex < 0) _current = _anchor = null;
        RowsReplaced();
    }

    int IndexOf(HostsTableRow row)
    {
        var rows = Rows;
        for (var i = 0; i < rows.Count; i++)
            if (ReferenceEquals(rows[i], row)) return i;
        return -1;
    }

    /// <summary>The row the keyboard is on, and what Enter, F2 and Ctrl+D act on.</summary>
    public HostsTableRow? CurrentRow => _current;

    /// <summary>The row at a point of this control, or null.</summary>
    public HostsTableRow? RowAtPoint(Point p) => RowAt(p.Y) is var i and >= 0 ? Rows[i] : null;

    /// <summary>Scrolls the row into view.</summary>
    public void ShowRow(HostsTableRow row)
    {
        if (IndexOf(row) is var i and >= 0) ScrollIntoView(i);
    }

    /// <summary>Exactly these rows selected, the last one current.</summary>
    public void SelectRows(IReadOnlyList<HostsTableRow> rows)
    {
        var old = _currentIndex;
        _tab?.Select(rows);
        _current = _anchor = rows.Count > 0 ? rows[^1] : null;
        _currentIndex = _current is null ? -1 : IndexOf(_current);
        SelectionMoved(old, _currentIndex);
    }

    public void SelectAll()
    {
        _tab?.Select(Rows);
        InvalidateVisual();
    }

    // ---- The list ----

    protected override int Count => Rows.Count;
    public override int SelectedRow => _currentIndex;
    public override bool IsRowSelected(int index) => _tab is { } tab && index >= 0 && index < Rows.Count && tab.IsSelected(Rows[index]);

    public override void SelectRow(int index)
    {
        if (index >= 0 && index < Rows.Count) SelectRows([Rows[index]]);
    }

    protected override object? RowTip(int index) => null; // by cell: OnPointerMoved

    /// <summary>What a screen reader says for a row: the columns that show, each with its title, empty ones left out.</summary>
    public override string RowName(int index)
    {
        if (index < 0 || index >= Rows.Count) return "";
        var row = Rows[index];
        return string.Join(", ", _shown.Where(c => c.Text(row).Length > 0).Select(c => c.Id == "name" ? c.Text(row) : $"{c.Title} {c.Text(row)}"));
    }

    protected override void RowPressed(int index, PointerPressedEventArgs e)
    {
        var row = Rows[index];
        var old = _currentIndex;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _anchor is not null) Extend(index);
        else if (e.KeyModifiers.HasFlag(ShortcutKeys.CommandModifier))
        {
            _tab?.Toggle(row);
            (_current, _anchor, _currentIndex) = (row, row, index);
            SelectionMoved(old, index);
        }
        else SelectRow(index);
    }

    /// <summary>From the anchor to the row, and only those.</summary>
    void Extend(int to)
    {
        var old = _currentIndex;
        var from = _anchor is null ? to : IndexOf(_anchor);
        if (from < 0) from = to;
        var (first, last) = from <= to ? (from, to) : (to, from);
        _tab?.Select(Rows.Skip(first).Take(last - first + 1));
        (_current, _currentIndex) = (Rows[to], to);
        SelectionMoved(old, to);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.A && e.KeyModifiers == ShortcutKeys.CommandModifier)
        {
            SelectAll();
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers == KeyModifiers.Shift && MoveTarget(e.Key) is { } to)
        {
            _anchor ??= _current ?? Rows[to];
            Extend(to);
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.Left or Key.Right && Scroller is { } s)
        {
            s.Offset = s.Offset.WithX(Math.Max(0, s.Offset.X + (e.Key == Key.Right ? 1 : -1) * RowExtent * 2));
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    // ---- Tooltips: the status in words, the labels, and text the column cuts ----

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        var (row, c) = (RowAt(p.Y), p.X < _lefts[^1] && _shown.Count > 0 ? DrawnColumns.At(_lefts, p.X) : -1);
        if ((row, c) == _tipFor) return;
        _tipFor = (row, c);
        ToolTip.SetTip(this, row >= 0 && c >= 0 ? CellTip(Rows[row], _shown[c]) : null);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _tipFor = (-1, -1);
    }

    string? CellTip(HostsTableRow row, HostsTableColumn column)
    {
        var text = column.Text(row);
        if (text.Length == 0) return null;
        if (column.Kind != HostsTableCell.Text) return text;
        using var whole = new TextLayout(text, Face, FontSize, null);
        return whole.Width > column.Width - 2 * Pad ? text : null;
    }

    // ---- Layout and paint ----

    Typeface Face => new(Avalonia.Controls.Documents.TextElement.GetFontFamily(this));

    double Pad => this.TryFindResource("DataGridCellPadding", ActualThemeVariant, out var v) && v is Thickness t ? t.Left : PadX;

    protected override double MeasureRow() => this.TryFindResource("RowHeight", ActualThemeVariant, out var v) && v is double h ? h : FontSize * 2;

    protected override Size MeasureOverride(Size availableSize) => base.MeasureOverride(availableSize).WithWidth(_lefts[^1]);

    protected override void ClearTexts()
    {
        foreach (var t in _texts.Values) t.Dispose();
        _texts.Clear();
        foreach (var t in _captions.Values) t.Dispose();
        _captions.Clear();
        _brushes.Clear();
        _tints.Clear();
    }

    IBrush? Cached(string key) => _brushes.TryGetValue(key, out var b) ? b : _brushes[key] = Brush(key);

    IBrush? Tint(string key) => _tints.TryGetValue(key, out var b) ? b
        : _tints[key] = Cached(key) is ISolidColorBrush s ? new ImmutableSolidColorBrush(s.Color, PillTint) : null;

    TextLayout CellText(string text, HostsTableColumn column, double room)
    {
        if (!_texts.TryGetValue((text, column.Id), out var layout))
            _texts[(text, column.Id)] = layout = new TextLayout(text, Face, FontSize, Cached("TextFillColorPrimaryBrush"), textTrimming: TextTrimming.CharacterEllipsis, maxWidth: Math.Max(1, room));
        return layout;
    }

    TextLayout Caption(string text, string brush, bool pill)
    {
        if (!_captions.TryGetValue((text, brush, pill), out var layout))
        {
            var face = pill ? new Typeface(Face.FontFamily, FontStyle.Normal, FontWeight.SemiBold) : Face;
            _captions[(text, brush, pill)] = layout = new TextLayout(text, face, CaptionSize, Cached(brush));
        }
        return layout;
    }

    protected override void RenderRow(DrawingContext context, int index, Rect box)
    {
        var row = Rows[index];
        var (from, to) = Scroller is { } s ? (s.Offset.X, s.Offset.X + s.Viewport.Width) : (0, Bounds.Width);
        var pad = Pad;
        for (var c = 0; c < _shown.Count; c++)
        {
            if (_lefts[c] >= to) break;
            if (_lefts[c + 1] <= from) continue;
            var column = _shown[c];
            var cell = new Rect(_lefts[c], box.Y, column.Width, box.Height);
            switch (column.Kind)
            {
                case HostsTableCell.Status:
                    var radius = CaptionSize * 0.3;
                    context.DrawEllipse(Cached(row.Node.ReachBrush), null, cell.Center, radius, radius);
                    break;
                case HostsTableCell.Environment:
                    if (row.Node.Environment is { } env) DrawPill(context, env, cell, pad);
                    break;
                case HostsTableCell.Labels:
                    DrawLabels(context, row, cell, pad);
                    break;
                default:
                    var text = column.Text(row);
                    if (text.Length == 0) break;
                    var layout = CellText(text, column, column.Width - 2 * pad);
                    layout.Draw(context, new Point(cell.X + pad, cell.Y + (cell.Height - layout.Height) / 2));
                    break;
            }
        }
    }

    void DrawPill(DrawingContext context, LabelPill env, Rect cell, double pad)
    {
        var text = Caption(env.Name, env.Brush, pill: true);
        var (inX, inY) = (FontSize * 0.6, 2.0);
        var height = text.Height + 2 * inY;
        var pill = new Rect(cell.X + pad, cell.Y + (cell.Height - height) / 2, text.Width + 2 * inX, height);
        using (pill.Right > cell.Right ? context.PushClip(cell) : default(DrawingContext.PushedState?))
        {
            context.DrawRectangle(Tint(env.Brush), null, pill, height / 2, height / 2);
            text.Draw(context, new Point(pill.X + inX, pill.Y + inY));
        }
    }

    void DrawLabels(DrawingContext context, HostsTableRow row, Rect cell, double pad)
    {
        var labels = row.Node.Labels;
        if (labels.Count == 0) return;
        var spacing = this.TryFindResource("Spacing6", out var v) && v is double d ? d : pad;
        var x = cell.X + pad;
        using (context.PushClip(cell.Deflate(new Thickness(pad, 0))))
            foreach (var label in labels)
            {
                if (x >= cell.Right - pad) break;
                var text = Caption(label.Name, label.Brush, pill: false);
                text.Draw(context, new Point(x, cell.Y + (cell.Height - text.Height) / 2));
                x += text.Width + spacing;
            }
    }

    /// <summary>Scrolled far or searched a lot: what was shaped before is out of view.</summary>
    protected override void OnRowsRendered()
    {
        if (_texts.Count + _captions.Count > 4000) ClearTexts();
    }

    bool IDrawnRows.CanSelectMultiple => true;

    void IDrawnRows.AddRowToSelection(int index)
    {
        if (_tab is { } tab && index >= 0 && index < Rows.Count && !tab.IsSelected(Rows[index])) tab.Toggle(Rows[index]);
    }

    void IDrawnRows.RemoveRowFromSelection(int index)
    {
        if (_tab is { } tab && index >= 0 && index < Rows.Count && tab.IsSelected(Rows[index])) tab.Toggle(Rows[index]);
    }
}

/// <summary>
/// The hosts table's column headers, over its rows and scrolled with them: click to sort (the arrow says which way), drag an edge to
/// resize, drag a header onto another column's place to move it. Screen readers see a header per column, invoked to sort.
/// </summary>
public sealed class HostsTableHeader : Control
{
    readonly Dictionary<string, TextLayout> _titles = [];
    HostsTableGrid? _grid;
    ScrollViewer? _scroller;
    HostsTableColumn? _resizing, _pressed;
    double _pressX, _resizeWidth;
    bool _moved;
    HeaderPeer? _peer;

    public HostsTableHeader()
    {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => Refresh();
        ResourcesChanged += (_, _) => InvalidateMeasure(); // the density
    }

    /// <summary>The rows this heads, and what scrolls them.</summary>
    public void Attach(HostsTableGrid grid, ScrollViewer scroller)
    {
        (_grid, _scroller) = (grid, scroller);
        grid.ColumnsChanged += Refresh;
        scroller.ScrollChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>The sort or the columns changed.</summary>
    internal void Refresh()
    {
        foreach (var t in _titles.Values) t.Dispose();
        _titles.Clear();
        InvalidateVisual();
        _peer?.Refresh();
    }

    internal HostsTableGrid? Grid => _grid;
    double ScrollX => _scroller?.Offset.X ?? 0;
    double Pad => this.TryFindResource("DataGridCellPadding", ActualThemeVariant, out var v) && v is Thickness t ? t.Left : 6;
    IBrush? Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var value) ? value as IBrush : null;

    protected override Size MeasureOverride(Size availableSize) =>
        new(0, this.TryFindResource("RowHeight", ActualThemeVariant, out var v) && v is double h ? h : 28);

    internal string Title(HostsTableColumn column)
    {
        var tab = _grid?.Tab;
        return tab?.SortColumn == column.Id ? column.Title + (tab.SortDescending ? " ▼" : " ▲") : column.Title;
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.FillRectangle(Brush("SubtleFillColorSecondaryBrush") ?? Brushes.Transparent, bounds); // hit-testable too
        if (_grid is not { } grid) return;
        var (line, brush, pad, scroll) = (new Pen(Brush("DividerStrokeColorDefaultBrush"), 1), Brush("TextFillColorSecondaryBrush"), Pad, ScrollX);
        var face = new Typeface(Avalonia.Controls.Documents.TextElement.GetFontFamily(this));
        var size = Avalonia.Controls.Documents.TextElement.GetFontSize(this);
        var lefts = grid.Lefts;
        for (var c = 0; c < grid.Shown.Count; c++)
        {
            var (x, column) = (lefts[c] - scroll, grid.Shown[c]);
            if (x >= bounds.Width) break;
            if (x + column.Width <= 0) continue;
            if (!_titles.TryGetValue(column.Id, out var title))
                _titles[column.Id] = title = new TextLayout(Title(column), face, size, brush, textTrimming: TextTrimming.CharacterEllipsis, maxWidth: Math.Max(1, column.Width - 2 * pad));
            title.Draw(context, new Point(x + pad, (bounds.Height - title.Height) / 2));
            context.DrawLine(line, new Point(x + column.Width, 0), new Point(x + column.Width, bounds.Height));
        }
        context.DrawLine(line, new Point(0, bounds.Height - 0.5), new Point(bounds.Width, bounds.Height - 0.5));
    }

    HostsTableColumn? ColumnAt(double x) =>
        _grid is { Shown.Count: > 0 } g && x < g.Lefts[^1] ? g.Shown[DrawnColumns.At(g.Lefts, x)] : null;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_grid is not { } grid || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var x = e.GetPosition(this).X + ScrollX;
        _pressX = x;
        _moved = false;
        if (DrawnColumns.EdgeAt(grid.Lefts, x) is var edge and >= 0)
        {
            _resizing = grid.Shown[edge];
            _resizeWidth = _resizing.Width;
        }
        else _pressed = ColumnAt(x);
        if (_resizing is not null || _pressed is not null) e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_grid is not { } grid) return;
        var x = e.GetPosition(this).X + ScrollX;
        if (_resizing is { } resizing)
        {
            grid.Resize(resizing, _resizeWidth + x - _pressX);
            return;
        }
        if (_pressed is { } pressed)
        {
            if (Math.Abs(x - _pressX) >= DrawnColumns.ResizeGrip) _moved = true;
            if (_moved && ColumnAt(x) is { } over && over != pressed) grid.Move(pressed, over);
            return;
        }
        Cursor = DrawnColumns.EdgeAt(grid.Lefts, x) >= 0 ? new Cursor(StandardCursorType.SizeWestEast) : Cursor.Default;
        ToolTip.SetTip(this, ColumnAt(x) is { } column && Trimmed(column) ? column.Title : null);
    }

    bool Trimmed(HostsTableColumn column)
    {
        using var whole = new TextLayout(Title(column), new Typeface(Avalonia.Controls.Documents.TextElement.GetFontFamily(this)), Avalonia.Controls.Documents.TextElement.GetFontSize(this), null);
        return whole.Width > column.Width - 2 * Pad;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_resizing is not null || _pressed is not null) e.Pointer.Capture(null);
        if (_pressed is { } pressed && !_moved) Sort(pressed);
        (_resizing, _pressed) = (null, null);
    }

    internal void Sort(HostsTableColumn column)
    {
        _grid?.Tab?.SortBy(column.Id);
        Refresh();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => _peer = new HeaderPeer(this);

    /// <summary>A header per column that shows, sorted state in its name; invoking one sorts by it.</summary>
    sealed class HeaderPeer(HostsTableHeader owner) : ControlAutomationPeer(owner)
    {
        internal HostsTableHeader Header => owner;

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Header;
        protected override string GetClassNameCore() => "HostsTableHeader";

        protected override IReadOnlyList<AutomationPeer> GetChildrenCore() =>
            owner.Grid is { } grid ? [.. grid.Shown.Select(c => new ColumnPeer(this, c))] : [];

        internal void Refresh() => InvalidateChildren();
    }

    sealed class ColumnPeer(HeaderPeer header, HostsTableColumn column) : UnrealizedElementAutomationPeer, IInvokeProvider
    {
        HostsTableHeader Owner => header.Header;

        protected override string? GetAcceleratorKeyCore() => null;
        protected override string? GetAccessKeyCore() => null;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.HeaderItem;
        protected override string? GetAutomationIdCore() => column.Id;
        protected override string GetClassNameCore() => "DrawnColumnHeader";
        protected override AutomationPeer? GetLabeledByCore() => null;
        protected override AutomationPeer GetParentCore() => header;
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;
        protected override bool IsEnabledCore() => Owner.IsEffectivelyEnabled;
        protected override bool IsKeyboardFocusableCore() => false;
        protected override bool HasKeyboardFocusCore() => false;
        protected override void SetFocusCore() { }

        protected override string GetNameCore()
        {
            var tab = Owner.Grid?.Tab;
            return tab?.SortColumn == column.Id ? $"{column.Title}, sorted {(tab.SortDescending ? "descending" : "ascending")}" : column.Title;
        }

        protected override string? GetHelpTextCore() => "Sorts by this column";

        protected override Rect GetBoundingRectangleCore()
        {
            if (Owner.Grid is not { } grid || grid.Shown.ToList().IndexOf(column) is not (var c and >= 0) || TopLevel.GetTopLevel(Owner) is not { } root || Owner.TransformToVisual(root) is not { } transform) return default;
            return new Rect(grid.Lefts[c] - Owner.ScrollX, 0, column.Width, Owner.Bounds.Height).TransformToAABB(transform);
        }

        public void Invoke() => Owner.Sort(column);
    }
}
