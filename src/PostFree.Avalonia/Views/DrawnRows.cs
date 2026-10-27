using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace PostFree.Desktop.Views;

/// <summary>
/// A list drawn by one control inside a ScrollViewer, painting only the rows in view (<see cref="ChangedFileList"/>,
/// <see cref="RunResultList"/>): no container, template or style per row. Hover and selection look like the sidebar list (fill, accent
/// pill). Click selects; Up / Down / Home / End / Page Up / Page Down move the selection; the tooltip is the row under the pointer's.
/// Screen readers see a List of the rows in view (<see cref="DrawnRowsPeer"/>), selectable and focusable. A subclass measures one row,
/// paints a row's content and names it.
/// </summary>
public abstract class DrawnRowList : Control, IDrawnRows
{
    // Row padding as ListBox.compact (6,2); the selection pill as the sidebar list.
    protected const double PadX = 6, PadY = 2;
    const double PillHeight = 14;

    double _row = 1;
    int _hover = -1;
    ScrollViewer? _scroller;
    DrawnRowsPeer? _peer;

    static DrawnRowList() => FocusableProperty.OverrideDefaultValue<DrawnRowList>(true);

    protected DrawnRowList()
    {
        ActualThemeVariantChanged += (_, _) =>
        {
            ClearTexts();
            InvalidateVisual();
        };
    }

    protected abstract int Count { get; }
    public abstract int SelectedRow { get; }
    /// <summary>Makes the row the selected one; the subclass then calls <see cref="SelectionMoved"/>.</summary>
    public abstract void SelectRow(int index);
    public abstract string RowName(int index);
    protected abstract object? RowTip(int index);
    /// <summary>One row's height in the current font.</summary>
    protected abstract double MeasureRow();
    /// <summary>Drops shaped text: the items, font or theme changed.</summary>
    protected abstract void ClearTexts();
    /// <summary>Paints the content of row <paramref name="index"/> in <paramref name="box"/> (the background is already drawn).</summary>
    protected abstract void RenderRow(DrawingContext context, int index, Rect box);
    /// <summary>After the rows in view are painted (trim caches).</summary>
    protected virtual void OnRowsRendered() { }

    /// <summary>The items were replaced or reset.</summary>
    protected void ItemsReset()
    {
        _hover = -1;
        ClearTexts();
        InvalidateMeasure();
        InvalidateVisual();
        _peer?.RowsChanged(reset: true);
    }

    /// <summary>Rows were appended from <paramref name="first"/> on: the extent grows; only rows landing in view repaint.</summary>
    protected void RowsAdded(int first)
    {
        InvalidateMeasure();
        if (first * _row > Viewport().Bottom) return;
        InvalidateVisual();
        _peer?.RowsChanged(reset: false);
    }

    protected void SelectionMoved(int old, int now)
    {
        if (now >= 0) ScrollIntoView(now);
        InvalidateVisual();
        _peer?.SelectionChanged(old, now);
    }

    // ---- Automation ----

    protected override AutomationPeer OnCreateAutomationPeer() => _peer = new DrawnRowsPeer(this, this);

    (int First, int Last) IDrawnRows.VisibleRows()
    {
        var (top, bottom) = Viewport();
        return Count == 0 ? (0, -1) : (Math.Clamp((int)(top / _row), 0, Count - 1), Math.Clamp((int)Math.Ceiling(bottom / _row) - 1, 0, Count - 1));
    }

    Rect IDrawnRows.RowBounds(int index) => new(0, index * _row, Bounds.Width, _row);
    Control? IDrawnRows.RowControl(int index) => null;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _scroller = this.FindAncestorOfType<ScrollViewer>();
        if (_scroller is not null) _scroller.ScrollChanged += OnScrolled;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_scroller is not null) _scroller.ScrollChanged -= OnScrolled;
        _scroller = null;
    }

    void OnScrolled(object? sender, ScrollChangedEventArgs e)
    {
        InvalidateVisual();
        _peer?.RowsChanged(reset: false);
    }

    (double Top, double Bottom) Viewport() => _scroller is { } s ? (s.Offset.Y, s.Offset.Y + s.Viewport.Height) : (0, Bounds.Height);

    /// <summary>Scrolls by the least amount that shows the whole row.</summary>
    void ScrollIntoView(int index)
    {
        if (_scroller is not { } s) return;
        var (y, top, height) = (index * _row, s.Offset.Y, s.Viewport.Height);
        if (y < top) s.Offset = s.Offset.WithY(y);
        else if (y + _row > top + height) s.Offset = s.Offset.WithY(y + _row - height);
    }

    int RowAt(double y) => y >= 0 && (int)(y / _row) is var i && i < Count ? i : -1;

    // ---- Input ----

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || RowAt(e.GetPosition(this).Y) is not (var i and >= 0)) return;
        Focus(NavigationMethod.Pointer);
        SelectRow(i);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Hover(RowAt(e.GetPosition(this).Y));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        Hover(-1);
    }

    void Hover(int index)
    {
        if (index == _hover) return;
        _hover = index;
        ToolTip.SetTip(this, index >= 0 ? RowTip(index) : null);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Count == 0 || e.KeyModifiers != KeyModifiers.None) return;
        var page = Math.Max(1, (int)((_scroller?.Viewport.Height ?? Bounds.Height) / _row) - 1);
        var at = SelectedRow;
        int? to = e.Key switch
        {
            Key.Down => at + 1,
            Key.Up => at < 0 ? 0 : at - 1,
            Key.Home => 0,
            Key.End => Count - 1,
            Key.PageDown => at + page,
            Key.PageUp => at - page,
            _ => null,
        };
        if (to is not { } index) return;
        SelectRow(Math.Clamp(index, 0, Count - 1));
        e.Handled = true;
    }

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

    // ---- Layout and paint ----

    protected double FontSize => TextElement.GetFontSize(this);

    protected double CaptionSize => this.TryFindResource("CaptionTextBlockFontSize", out var c) && c is double d ? d : FontSize - 2;

    protected IBrush? Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var value) ? value as IBrush : null;

    protected FormattedText Text(string text, double size, IBrush? brush, FontWeight weight = FontWeight.Normal) =>
        new(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(TextElement.GetFontFamily(this), FontStyle.Normal, weight), size, brush);

    protected override Size MeasureOverride(Size availableSize)
    {
        var row = MeasureRow();
        if (row != _row)
        {
            _row = row;
            ClearTexts(); // a font change
        }
        return new Size(0, Count * _row);
    }

    public override void Render(DrawingContext context)
    {
        if (Count == 0) return;
        var (top, bottom) = Viewport();
        context.FillRectangle(Brushes.Transparent, new Rect(0, top, Bounds.Width, Math.Max(0, bottom - top))); // hit-testable
        var (fill, pill, focus) = (Brush("SubtleFillColorSecondaryBrush"), Brush("AccentFillColorDefaultBrush"), Brush("FocusStrokeColorOuterBrush"));
        var selected = SelectedRow;
        var last = Math.Min(Count - 1, (int)(bottom / _row));
        for (var i = Math.Max(0, (int)(top / _row)); i <= last; i++)
        {
            var box = new Rect(0, i * _row, Bounds.Width, _row);
            if ((i == selected || i == _hover) && fill is not null) context.DrawRectangle(fill, null, box, 4, 4);
            if (i == selected && pill is not null) context.DrawRectangle(pill, null, new Rect(0, box.Y + (_row - PillHeight) / 2, 3, PillHeight), 1.5, 1.5);
            if (i == selected && focus is not null && IsFocused) context.DrawRectangle(null, new Pen(focus, 1), box.Deflate(0.5), 4, 4);
            RenderRow(context, i, box);
        }
        OnRowsRendered();
    }
}

/// <summary>What a drawn row list (<see cref="DiffLines"/>, <see cref="ChangedFileList"/>) tells its automation peer.</summary>
public interface IDrawnRows
{
    /// <summary>First and last row index in the viewport; (0, -1) when there is none.</summary>
    (int First, int Last) VisibleRows();
    string RowName(int index);
    /// <summary>The row's box in the list's coordinates.</summary>
    Rect RowBounds(int index);
    /// <summary>The selected (keyboard current) row, or -1.</summary>
    int SelectedRow { get; }
    /// <summary>Makes the row the selected one and scrolls it into view.</summary>
    void SelectRow(int index);
    /// <summary>A row that is a real control (merge hunk bar), else null.</summary>
    Control? RowControl(int index);
}

/// <summary>
/// The automation peer of a drawn row list: a List whose items are the rows in view (virtualized like the paint), each a ListItem with
/// a name, selection (one at a time) and keyboard focus (the list's focus on its selected row). The list creates it only when an
/// automation client asks, then reports scrolls, item changes and selection changes through <see cref="RowsChanged"/> and
/// <see cref="SelectionChanged"/>.
/// </summary>
public sealed class DrawnRowsPeer(Control owner, IDrawnRows rows) : ControlAutomationPeer(owner), ISelectionProvider
{
    readonly Dictionary<int, RowPeer> _peers = [];

    internal IDrawnRows Rows => rows;

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.List;

    protected override IReadOnlyList<AutomationPeer> GetChildrenCore()
    {
        var (first, last) = rows.VisibleRows();
        foreach (var index in _peers.Keys.Where(i => i < first || i > last).ToList()) _peers.Remove(index);
        var children = new List<AutomationPeer>(Math.Max(0, last - first + 1));
        for (var i = first; i <= last; i++)
            children.Add(rows.RowControl(i) is { } control ? CreatePeerForElement(control) : Row(i));
        return children;
    }

    RowPeer Row(int index)
    {
        if (!_peers.TryGetValue(index, out var peer)) _peers[index] = peer = new RowPeer(this, index);
        return peer;
    }

    /// <summary>Rows scrolled into or out of view, or (<paramref name="reset"/>) the rows themselves changed.</summary>
    public void RowsChanged(bool reset)
    {
        if (reset) _peers.Clear();
        InvalidateChildren();
    }

    public void SelectionChanged(int old, int @new)
    {
        if (_peers.TryGetValue(old, out var was)) was.RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, true, false);
        if (_peers.TryGetValue(@new, out var now)) now.RaisePropertyChangedEvent(SelectionItemPatternIdentifiers.IsSelectedProperty, false, true);
        RaisePropertyChangedEvent(SelectionPatternIdentifiers.SelectionProperty, null, null);
    }

    bool ISelectionProvider.CanSelectMultiple => false;
    bool ISelectionProvider.IsSelectionRequired => false;

    IReadOnlyList<AutomationPeer> ISelectionProvider.GetSelection() =>
        rows.SelectedRow is var i and >= 0 && rows.RowControl(i) is null ? [Row(i)] : [];

    /// <summary>One drawn row.</summary>
    sealed class RowPeer(DrawnRowsPeer list, int index) : UnrealizedElementAutomationPeer, ISelectionItemProvider
    {
        Control Owner => list.Owner;

        protected override string? GetAcceleratorKeyCore() => null;
        protected override string? GetAccessKeyCore() => null;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;
        protected override string? GetAutomationIdCore() => null;
        protected override string GetClassNameCore() => "DrawnRow";
        protected override AutomationPeer? GetLabeledByCore() => null;
        protected override string GetNameCore() => list.Rows.RowName(index);
        protected override AutomationPeer GetParentCore() => list;
        protected override bool IsContentElementCore() => true;
        protected override bool IsControlElementCore() => true;
        protected override bool IsEnabledCore() => Owner.IsEffectivelyEnabled;
        protected override bool IsKeyboardFocusableCore() => Owner.Focusable;
        protected override bool HasKeyboardFocusCore() => Owner.IsFocused && list.Rows.SelectedRow == index;

        protected override void SetFocusCore()
        {
            list.Rows.SelectRow(index);
            Owner.Focus();
        }

        protected override Rect GetBoundingRectangleCore() =>
            TopLevel.GetTopLevel(Owner) is { } root && Owner.TransformToVisual(root) is { } transform
                ? list.Rows.RowBounds(index).TransformToAABB(transform)
                : default;

        public bool IsSelected => list.Rows.SelectedRow == index;
        public ISelectionProvider SelectionContainer => list;
        public void Select() => list.Rows.SelectRow(index);
        public void AddToSelection() => Select();
        public void RemoveFromSelection() { } // single selection: there is always at most one, nothing to drop alone
    }
}
