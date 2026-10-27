using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Changed files plus the selected file's diff. DataContext: a <see cref="ChangesViewModel"/>.</summary>
public partial class ChangesView : UserControl
{
    public ChangesView() => InitializeComponent();
}

/// <summary>
/// The changed files, drawn like <see cref="DiffLines"/>: one control inside a ScrollViewer painting only the rows in view. A row is
/// the change letter (A / M / D / R in the kind's brush), the item's name and its location below in caption size; hover and selection
/// look like the sidebar list (fill, accent pill). No container, template or style per row: a ListBox of row controls spent ~1 ms per
/// realized row on its item containers. Click selects; Up / Down / Home / End / Page Up / Page Down move the selection; the tooltip
/// is the row under the pointer's. Screen readers see a List of the rows in view (<see cref="DrawnRowsPeer"/>), each named by the
/// file, its change kind and location, selectable and focusable.
/// </summary>
public sealed class ChangedFileList : Control, IDrawnRows
{
    public static readonly StyledProperty<IReadOnlyList<ChangedFile>?> ItemsProperty =
        AvaloniaProperty.Register<ChangedFileList, IReadOnlyList<ChangedFile>?>(nameof(Items));
    public static readonly StyledProperty<ChangedFile?> SelectedItemProperty =
        AvaloniaProperty.Register<ChangedFileList, ChangedFile?>(nameof(SelectedItem), defaultBindingMode: BindingMode.TwoWay);

    // Row padding as ListBox.compact (6,2); the letter column and the selection pill as the old row and the sidebar list.
    const double LetterWidth = 20, PadX = 6, PadY = 2, PillHeight = 14;

    double _row = 1;
    int _hover = -1;
    ScrollViewer? _scroller;
    DrawnRowsPeer? _peer;
    /// <summary>Shaped letter, name and location of the rows painted lately (cleared when the items, font or theme change).</summary>
    readonly Dictionary<ChangedFile, (FormattedText Letter, FormattedText Name, FormattedText Location)> _texts = [];
    readonly HashSet<ChangedFile> _painted = [];

    static ChangedFileList()
    {
        FocusableProperty.OverrideDefaultValue<ChangedFileList>(true);
        AffectsMeasure<ChangedFileList>(ItemsProperty);
        AffectsRender<ChangedFileList>(SelectedItemProperty);
    }

    public ChangedFileList()
    {
        ActualThemeVariantChanged += (_, _) =>
        {
            _texts.Clear();
            InvalidateVisual();
        };
    }

    public IReadOnlyList<ChangedFile>? Items
    {
        get => GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public ChangedFile? SelectedItem
    {
        get => GetValue(SelectedItemProperty);
        set => SetValue(SelectedItemProperty, value);
    }

    int Count => Items?.Count ?? 0;

    int SelectedIndex => SelectedItem is { } selected && Items is { } items ? IndexOf(items, selected) : -1;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsProperty)
        {
            _texts.Clear();
            _hover = -1;
            InvalidateVisual();
            _peer?.RowsChanged(reset: true);
        }
        else if (change.Property == SelectedItemProperty)
        {
            var i = SelectedIndex;
            if (i >= 0) ScrollIntoView(i);
            _peer?.SelectionChanged(change.OldValue is ChangedFile old && Items is { } items ? IndexOf(items, old) : -1, i);
        }
    }

    static int IndexOf(IReadOnlyList<ChangedFile> items, ChangedFile file)
    {
        for (var i = 0; i < items.Count; i++) if (ReferenceEquals(items[i], file)) return i;
        return -1;
    }

    // ---- Automation ----

    protected override Avalonia.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => _peer = new DrawnRowsPeer(this, this);

    (int First, int Last) IDrawnRows.VisibleRows()
    {
        var (top, bottom) = Viewport();
        return Count == 0 ? (0, -1) : (Math.Clamp((int)(top / _row), 0, Count - 1), Math.Clamp((int)Math.Ceiling(bottom / _row) - 1, 0, Count - 1));
    }

    string IDrawnRows.RowName(int index)
    {
        var f = Items![index];
        return f.Location.Length > 0 ? $"{f.Name}, {f.Kind}, {f.Location}" : $"{f.Name}, {f.Kind}";
    }

    Rect IDrawnRows.RowBounds(int index) => new(0, index * _row, Bounds.Width, _row);
    int IDrawnRows.SelectedRow => SelectedIndex;
    void IDrawnRows.SelectRow(int index) => SelectedItem = Items![index];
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
        SelectedItem = Items![i];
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
        ToolTip.SetTip(this, index >= 0 ? Items![index].Tip : null);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Count == 0 || e.KeyModifiers != KeyModifiers.None) return;
        var page = Math.Max(1, (int)((_scroller?.Viewport.Height ?? Bounds.Height) / _row) - 1);
        var at = SelectedIndex;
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
        SelectedItem = Items![Math.Clamp(index, 0, Count - 1)];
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

    double FontSize => TextElement.GetFontSize(this);

    double CaptionSize => this.TryFindResource("CaptionTextBlockFontSize", out var c) && c is double d ? d : FontSize - 2;

    IBrush? Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var value) ? value as IBrush : null;

    FormattedText Text(string text, double size, IBrush? brush, FontWeight weight = FontWeight.Normal) =>
        new(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(TextElement.GetFontFamily(this), FontStyle.Normal, weight), size, brush);

    protected override Size MeasureOverride(Size availableSize)
    {
        var row = Math.Ceiling(Text("Ag", FontSize, null).Height + Text("Ag", CaptionSize, null).Height) + 2 * PadY;
        if (row != _row)
        {
            _row = row;
            _texts.Clear(); // a font change
        }
        return new Size(0, Count * _row);
    }

    public override void Render(DrawingContext context)
    {
        if (Items is not { Count: > 0 } items) return;
        var (top, bottom) = Viewport();
        context.FillRectangle(Brushes.Transparent, new Rect(0, top, Bounds.Width, Math.Max(0, bottom - top))); // hit-testable
        var (fill, pill, focus) = (Brush("SubtleFillColorSecondaryBrush"), Brush("AccentFillColorDefaultBrush"), Brush("FocusStrokeColorOuterBrush"));
        var (primary, secondary) = (Brush("TextFillColorPrimaryBrush"), Brush("TextFillColorSecondaryBrush"));
        var (size, caption) = (FontSize, CaptionSize);
        var width = Math.Max(0, Bounds.Width - 2 * PadX - LetterWidth);
        var selected = SelectedIndex;
        var first = Math.Max(0, (int)(top / _row));
        var last = Math.Min(items.Count - 1, (int)(bottom / _row));
        _painted.Clear();
        for (var i = first; i <= last; i++)
        {
            var file = items[i];
            var y = i * _row;
            var box = new Rect(0, y, Bounds.Width, _row);
            if ((i == selected || i == _hover) && fill is not null) context.DrawRectangle(fill, null, box, 4, 4);
            if (i == selected && pill is not null) context.DrawRectangle(pill, null, new Rect(0, y + (_row - PillHeight) / 2, 3, PillHeight), 1.5, 1.5);
            if (i == selected && focus is not null && IsFocused) context.DrawRectangle(null, new Pen(focus, 1), box.Deflate(0.5), 4, 4);
            _painted.Add(file);
            if (!_texts.TryGetValue(file, out var t))
            {
                t = (Text(file.Kind.ToString()[..1], size, Brush(file.Brush), FontWeight.SemiBold), Text(file.Name, size, primary), Text(file.Location, caption, secondary));
                t.Name.Trimming = t.Location.Trimming = TextTrimming.CharacterEllipsis;
                t.Name.MaxLineCount = t.Location.MaxLineCount = 1;
                _texts[file] = t;
            }
            if (t.Name.MaxTextWidth != width) t.Name.MaxTextWidth = t.Location.MaxTextWidth = width;
            context.DrawText(t.Letter, new Point(PadX + (LetterWidth - 6 - t.Letter.Width) / 2, y + PadY));
            context.DrawText(t.Name, new Point(PadX + LetterWidth, y + PadY));
            context.DrawText(t.Location, new Point(PadX + LetterWidth, y + PadY + t.Name.Height));
        }
        // Keep what this paint used and a few screens more (scrolling back), drop the rest.
        if (_texts.Count > 8 * _painted.Count + 64)
            foreach (var key in _texts.Keys.Where(k => !_painted.Contains(k)).ToList()) _texts.Remove(key);
    }
}
