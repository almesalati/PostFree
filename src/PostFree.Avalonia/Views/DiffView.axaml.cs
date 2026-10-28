using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Media;
using PostFree.Core.Text;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The diff of two texts (DataContext: a <see cref="DiffViewModel"/>): Changes (field by field) for item files, else side-by-side or inline line
/// rows in a virtualized list with collapsible unchanged runs; F7 / Shift+F7 move between changes.
/// </summary>
public partial class DiffView : UserControl
{
    DiffViewModel? _vm;

    public DiffView()
    {
        InitializeComponent();
        // The rows aren't focusable: a click anywhere in the view focuses it, so F7 / Shift+F7 reach its key bindings.
        AddHandler(PointerPressedEvent, (_, _) => { if (!IsKeyboardFocusWithin) Focus(); }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        // Folds are drawn rows, not buttons: Enter expands the first one in view.
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && _vm is { ShowFields: false } && Lines.ExpandFoldInView()) e.Handled = true;
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.PropertyChanged -= OnVmChanged;
        _vm = DataContext as DiffViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnVmChanged;
    }

    void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DiffViewModel.CurrentIndex) || _vm is not { CurrentIndex: >= 0 } vm) return;
        Lines.Select(vm.CurrentIndex);
    }
}

/// <summary>
/// The diff rows, drawn: one control for the whole list inside a ScrollViewer, painting only the rows in the viewport (side by side:
/// old | new; inline: old no., new no., sign, line), tinted with the diff tokens (SystemFillColorCritical/SuccessBackgroundBrush,
/// DiffRemovedWordBrush / DiffAddedWordBrush for the changed words), font from TextElement (MonoFont, caption size). Rows have no
/// container, template or style: a list of row controls cost ~1 ms per realized row; a repaint of the viewport is a few ms.
/// Folds and merge hunk bars (any other <see cref="DiffItem"/>) are real controls from the DataTemplates in scope, created while near view.
/// Keyboard: a current row (click, Up / Down / Home / End / Page Up / Page Down, F7) with a focus outline; Enter on a fold expands it.
/// Screen readers see a List of the rows in view (<see cref="DrawnRowsPeer"/>): line number, added / removed / unchanged and the text.
/// </summary>
public sealed class DiffLines : Control, IDrawnRows
{
    public static readonly StyledProperty<IReadOnlyList<DiffItem>?> ItemsProperty =
        AvaloniaProperty.Register<DiffLines, IReadOnlyList<DiffItem>?>(nameof(Items));
    public static readonly StyledProperty<bool> InlineProperty = AvaloniaProperty.Register<DiffLines, bool>(nameof(Inline));
    /// <summary>Runs with a clicked <see cref="DiffFold"/>.</summary>
    public static readonly StyledProperty<System.Windows.Input.ICommand?> ExpandCommandProperty =
        AvaloniaProperty.Register<DiffLines, System.Windows.Input.ICommand?>(nameof(ExpandCommand));

    // Same as TextBlock.lineNo (44 wide, 8 right padding) and TextBlock.diffSign (16).
    const double NumberWidth = 44, NumberPadding = 8, SignWidth = 16;

    /// <summary>Row tops (one more than rows: the last is the total height); null = recompute.</summary>
    double[]? _tops;
    double _line;
    /// <summary>Height of a control row by item type, learned from the first one measured.</summary>
    readonly Dictionary<Type, double> _heights = [];
    /// <summary>Control rows in or near the viewport, by row index.</summary>
    readonly Dictionary<int, Control> _controls = [];
    ScrollViewer? _scroller;
    DrawnRowsPeer? _peer;
    /// <summary>The keyboard's row (selected for automation), or -1.</summary>
    int _current = -1;

    static DiffLines()
    {
        FocusableProperty.OverrideDefaultValue<DiffLines>(true);
        AffectsRender<DiffLines>(InlineProperty);
    }

    public DiffLines() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    public IReadOnlyList<DiffItem>? Items
    {
        get => GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public bool Inline
    {
        get => GetValue(InlineProperty);
        set => SetValue(InlineProperty, value);
    }

    public System.Windows.Input.ICommand? ExpandCommand
    {
        get => GetValue(ExpandCommandProperty);
        set => SetValue(ExpandCommandProperty, value);
    }

    /// <summary>The row at <paramref name="y"/> (control coordinates), or -1.</summary>
    int RowAt(double y) => Tops() is { Length: > 1 } tops && y >= 0 && y < tops[^1] ? Range(tops, y, y).First : -1;

    static readonly Cursor FoldCursor = new(StandardCursorType.Hand);

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Cursor = RowAt(e.GetPosition(this).Y) is var i and >= 0 && Items![i] is DiffFold ? FoldCursor : null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || RowAt(e.GetPosition(this).Y) is not (var i and >= 0)) return;
        Focus(NavigationMethod.Pointer);
        Current(i);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || Items is not { Count: > 0 } items || e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key == Key.Enter)
        {
            if (_current >= 0 && _current < items.Count && items[_current] is DiffFold fold)
            {
                Expand(fold);
                e.Handled = true;
            }
            return;
        }
        var page = Math.Max(1, (int)((_scroller?.Viewport.Height ?? Bounds.Height) / Math.Max(1, _line)) - 1);
        var at = _current < 0 ? FirstInView() : _current;
        int? to = e.Key switch
        {
            Key.Down => _current < 0 ? at : at + 1,
            Key.Up => _current < 0 ? at : at - 1,
            Key.Home => 0,
            Key.End => items.Count - 1,
            Key.PageDown => at + page,
            Key.PageUp => at - page,
            _ => null,
        };
        if (to is not { } index) return;
        Current(Math.Clamp(index, 0, items.Count - 1));
        ScrollIntoView(_current, nearest: true);
        e.Handled = true;
    }

    int FirstInView()
    {
        if (Tops() is not { Length: > 1 } tops) return 0;
        var (top, bottom) = Viewport();
        return Range(tops, top, bottom).First;
    }

    /// <summary>Makes row <paramref name="index"/> the current one and scrolls it into view (F7, automation).</summary>
    public void Select(int index)
    {
        Current(index);
        ScrollIntoView(index);
    }

    void Current(int index)
    {
        if (index == _current) return;
        var old = _current;
        _current = index;
        InvalidateVisual();
        _peer?.SelectionChanged(old, index);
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

    // ---- Automation ----

    protected override Avalonia.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => _peer = new DrawnRowsPeer(this, this);

    (int First, int Last) IDrawnRows.VisibleRows()
    {
        if (Tops() is not { Length: > 1 } tops) return (0, -1);
        var (top, bottom) = Viewport();
        return Range(tops, top, bottom);
    }

    string IDrawnRows.RowName(int index) => Items![index] switch
    {
        DiffTextRow { Kind: DiffKind.Changed } r => $"Line {r.LeftNo} removed: {r.Left}; line {r.RightNo} added: {r.Right}",
        DiffTextRow { Kind: DiffKind.Added } r => $"Line {r.RightNo} added: {r.Right}",
        DiffTextRow { Kind: DiffKind.Removed } r => $"Line {r.LeftNo} removed: {r.Left}",
        DiffTextRow r => $"Line {r.RightNo} unchanged: {r.Right}",
        DiffFold f => $"{f.Text}, Enter shows them",
        var other => other.ToString() ?? "",
    };

    Rect IDrawnRows.RowBounds(int index) => Tops() is { } tops ? new Rect(0, tops[index], Bounds.Width, tops[index + 1] - tops[index]) : default;
    int IDrawnRows.SelectedRow => _current;
    void IDrawnRows.SelectRow(int index) => Select(index);
    Control? IDrawnRows.RowControl(int index) => _controls.GetValueOrDefault(index);

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.InitialPressMouseButton != MouseButton.Left || RowAt(e.GetPosition(this).Y) is not (var i and >= 0) || Items![i] is not DiffFold fold) return;
        Expand(fold);
        e.Handled = true;
    }

    void Expand(DiffFold fold)
    {
        if (ExpandCommand?.CanExecute(fold) == true) ExpandCommand.Execute(fold);
    }

    /// <summary>Expands the first fold in view (Enter in the diff away from a current fold row). False if there is none.</summary>
    public bool ExpandFoldInView()
    {
        if (Items is not { } items || Tops() is not { Length: > 1 } tops) return false;
        var (top, bottom) = Viewport();
        var (first, last) = Range(tops, top, bottom);
        for (var i = first; i <= last; i++)
            if (items[i] is DiffFold fold)
            {
                Expand(fold);
                return true;
            }
        return false;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ItemsProperty) return;
        if (change.OldValue is INotifyCollectionChanged old) old.CollectionChanged -= OnItemsChanged;
        if (change.NewValue is INotifyCollectionChanged @new) @new.CollectionChanged += OnItemsChanged;
        _current = -1; // another diff
        OnItemsChanged(null, null);
    }

    void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs? e)
    {
        _tops = null;
        foreach (var c in _controls.Values) Remove(c);
        _controls.Clear();
        // An expanded fold is replaced in place: the current row stays put (now the fold's first line).
        if (_current >= (Items?.Count ?? 0)) _current = -1;
        InvalidateMeasure();
        InvalidateVisual();
        _peer?.RowsChanged(reset: true);
    }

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
        InvalidateMeasure(); // control rows coming into view
        InvalidateVisual();
        _peer?.RowsChanged(reset: false);
    }

    /// <summary>
    /// Scrolls row <paramref name="index"/> into view unless it is already in view: a third down the viewport, or with
    /// <paramref name="nearest"/> by the least amount (arrow keys).
    /// </summary>
    public void ScrollIntoView(int index, bool nearest = false)
    {
        if (_scroller is not { } scroller || Tops() is not { } tops || index < 0 || index >= tops.Length - 1) return;
        var (y, h, top, viewport) = (tops[index], tops[index + 1] - tops[index], scroller.Offset.Y, scroller.Viewport.Height);
        if (y >= top && y + h <= top + viewport) return;
        var to = !nearest ? y - viewport / 3 : y < top ? y : y + h - viewport;
        scroller.Offset = new Vector(scroller.Offset.X, Math.Max(0, to));
    }

    Typeface Typeface => new(TextElement.GetFontFamily(this));
    double FontSize => TextElement.GetFontSize(this);

    double[]? Tops()
    {
        if (_tops is not null || Items is not { } items) return _tops;
        var tops = new double[items.Count + 1];
        for (var i = 0; i < items.Count; i++)
            tops[i + 1] = tops[i] + (items[i] is DiffTextRow or DiffFold ? _line : _heights.GetValueOrDefault(items[i].GetType(), _line + 6));
        return _tops = tops;
    }

    /// <summary>First and last row index intersecting [top, bottom).</summary>
    static (int First, int Last) Range(double[] tops, double top, double bottom)
    {
        var first = Array.BinarySearch(tops, top);
        first = Math.Clamp(first >= 0 ? first : ~first - 1, 0, tops.Length - 2);
        var last = first;
        while (last + 1 < tops.Length - 1 && tops[last + 1] < bottom) last++;
        return (first, last);
    }

    (double Top, double Bottom) Viewport() =>
        _scroller is { } s ? (s.Offset.Y, s.Offset.Y + s.Viewport.Height) : (0, Bounds.Height);

    protected override Size MeasureOverride(Size availableSize)
    {
        var line = Math.Ceiling(Text("0", null).Height);
        if (line != _line)
        {
            (_line, _tops) = (line, null);
            _texts.Clear(); // a font change
        }
        if (Items is not { Count: > 0 } items || Tops() is not { } tops) return default;
        // Control rows in the viewport (plus a screen above and below): created from the templates in scope, the rest dropped.
        var (top, bottom) = Viewport();
        var extra = Math.Max(bottom - top, 200);
        var (first, last) = Range(tops, top - extra, bottom + extra);
        foreach (var (index, control) in _controls.ToList())
            if (index < first || index > last)
            {
                Remove(control);
                _controls.Remove(index);
            }
        var relayout = false;
        for (var i = first; i <= last; i++)
        {
            if (items[i] is DiffTextRow or DiffFold) continue;
            if (!_controls.TryGetValue(i, out var control))
            {
                if (this.FindDataTemplate(items[i])?.Build(items[i]) is not { } built) continue;
                built.DataContext = items[i];
                _controls[i] = control = built;
                LogicalChildren.Add(control);
                VisualChildren.Add(control);
            }
            control.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            var height = control.DesiredSize.Height;
            if (Math.Abs(height - (tops[i + 1] - tops[i])) > 0.5)
            {
                _heights[items[i].GetType()] = height;
                relayout = true;
            }
        }
        if (relayout)
        {
            _tops = null;
            tops = Tops()!;
            InvalidateVisual();
        }
        return new Size(0, tops[^1]);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Tops() is { } tops)
            foreach (var (index, control) in _controls)
                control.Arrange(new Rect(0, tops[index], finalSize.Width, tops[index + 1] - tops[index]));
        return finalSize;
    }

    void Remove(Control control)
    {
        VisualChildren.Remove(control);
        LogicalChildren.Remove(control);
    }

    IBrush? Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var value) ? value as IBrush : null;

    FormattedText Text(string text, IBrush? brush) =>
        new(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface, FontSize, brush);

    /// <summary>
    /// Shaped texts of the rows painted lately, by text and brush: a scroll or the inline / side-by-side toggle (both layouts share the
    /// line strings) repaints mostly from here. Shaping is ~0.05 ms a line, the bulk of a repaint.
    /// </summary>
    readonly Dictionary<(string, IBrush?), FormattedText> _texts = [];
    readonly HashSet<(string, IBrush?)> _painted = [];

    FormattedText Shaped(string text, IBrush? brush)
    {
        _painted.Add((text, brush));
        if (!_texts.TryGetValue((text, brush), out var shaped)) _texts[(text, brush)] = shaped = Text(text, brush);
        return shaped;
    }

    public override void Render(DrawingContext context)
    {
        if (Items is not { Count: > 0 } items || Tops() is not { } tops) return;
        var (top, bottom) = Viewport();
        // Hit-testable everywhere in view (a click focuses the DiffView for F7).
        context.FillRectangle(Brushes.Transparent, new Rect(0, top, Bounds.Width, Math.Max(0, bottom - top)));
        var palette = new Palette(Brush("SystemFillColorCriticalBackgroundBrush"), Brush("SystemFillColorSuccessBackgroundBrush"),
            Brush("DiffRemovedWordBrush"), Brush("DiffAddedWordBrush"), Brush("TextFillColorTertiaryBrush"), Brush("TextFillColorPrimaryBrush"),
            Brush("TextFillColorSecondaryBrush"), Brush("DividerStrokeColorDefaultBrush"));
        var (first, last) = Range(tops, top, bottom);
        _painted.Clear();
        for (var i = first; i <= last; i++)
        {
            if (items[i] is not (DiffTextRow or DiffFold)) continue;
            using (context.PushTransform(Matrix.CreateTranslation(0, tops[i])))
            {
                if (items[i] is DiffTextRow row) Draw(context, row, Bounds.Width, tops[i + 1] - tops[i], palette);
                else Fold(context, (DiffFold)items[i], Bounds.Width, tops[i + 1] - tops[i]);
            }
        }
        if (IsFocused && _current >= first && _current <= last && Brush("FocusStrokeColorOuterBrush") is { } focus)
            context.DrawRectangle(null, new Pen(focus, 1), new Rect(0, tops[_current], Bounds.Width, tops[_current + 1] - tops[_current]).Deflate(0.5));
        // Keep what this paint used and a few screens more (scrolling back), drop the rest.
        if (_texts.Count > 8 * _painted.Count + 256)
            foreach (var key in _texts.Keys.Where(k => !_painted.Contains(k)).ToList()) _texts.Remove(key);
    }

    /// <summary>A folded run: a full-width band (the Button.diffFold look) with an up/down chevron and the line count; click expands.</summary>
    void Fold(DrawingContext context, DiffFold fold, double w, double h)
    {
        if (Brush("SubtleFillColorSecondaryBrush") is { } band) context.FillRectangle(band, new Rect(0, 0, w, h));
        var brush = Brush("TextFillColorSecondaryBrush");
        var (x, y) = (2 * NumberWidth - 18, h / 2);
        var chevrons = new StreamGeometry();
        using (var g = chevrons.Open())
        {
            g.BeginFigure(new Point(x, y - 2), false);
            g.LineTo(new Point(x + 4, y - 6));
            g.LineTo(new Point(x + 8, y - 2));
            g.EndFigure(false);
            g.BeginFigure(new Point(x, y + 2), false);
            g.LineTo(new Point(x + 4, y + 6));
            g.LineTo(new Point(x + 8, y + 2));
            g.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(brush, 1.2), chevrons);
        var text = Shaped(fold.Text, brush);
        context.DrawText(text, new Point(2 * NumberWidth, (h - text.Height) / 2));
    }

    readonly record struct Palette(IBrush? Removed, IBrush? Added, IBrush? RemovedWord, IBrush? AddedWord, IBrush? Number, IBrush? Foreground,
        IBrush? Sign, IBrush? Divider);

    void Draw(DrawingContext context, DiffTextRow row, double w, double h, Palette p)
    {
        if (Inline)
        {
            if (row.IsOld && p.Removed is not null) context.FillRectangle(p.Removed, new Rect(0, 0, w, h));
            if (row.IsNew && p.Added is not null) context.FillRectangle(p.Added, new Rect(0, 0, w, h));
            Number(context, row.LeftNo, 0, h, p.Number);
            Number(context, row.RightNo, NumberWidth, h, p.Number);
            if (row.Sign.Length > 0)
            {
                var sign = Shaped(row.Sign, p.Sign);
                context.DrawText(sign, new Point(2 * NumberWidth + (SignWidth - sign.Width) / 2, (h - sign.Height) / 2));
            }
            var x = 2 * NumberWidth + SignWidth;
            Line(context, row.Text, row.TextWords, x, w - x, h, p.Foreground, row.IsNew ? p.AddedWord : p.RemovedWord);
            return;
        }
        var half = Math.Floor((w - 1) / 2);
        if (row.IsOld && p.Removed is not null) context.FillRectangle(p.Removed, new Rect(0, 0, half, h));
        if (row.IsNew && p.Added is not null) context.FillRectangle(p.Added, new Rect(half + 1, 0, w - half - 1, h));
        if (p.Divider is not null) context.FillRectangle(p.Divider, new Rect(half, 0, 1, h));
        Number(context, row.LeftNo, 0, h, p.Number);
        Line(context, row.Left, row.LeftWords, NumberWidth, half - NumberWidth, h, p.Foreground, p.RemovedWord);
        Number(context, row.RightNo, half + 1, h, p.Number);
        Line(context, row.Right, row.RightWords, half + 1 + NumberWidth, w - half - 1 - NumberWidth, h, p.Foreground, p.AddedWord);
    }

    void Number(DrawingContext context, int? no, double x, double h, IBrush? brush)
    {
        if (no is not { } n) return;
        var text = Shaped(n.ToString(System.Globalization.CultureInfo.InvariantCulture), brush);
        context.DrawText(text, new Point(x + NumberWidth - NumberPadding - text.Width, (h - text.Height) / 2));
    }

    void Line(DrawingContext context, string line, IReadOnlyList<TextSpan> words, double x, double width, double h, IBrush? brush, IBrush? wordBrush)
    {
        if (line.Length == 0 || width <= 0) return;
        // Clipped to the column, not trimmed: hit testing a trimmed FormattedText for the highlights can spin.
        var text = Shaped(line, brush);
        var origin = new Point(x, (h - text.Height) / 2);
        using var clip = context.PushClip(new Rect(x, 0, width, h));
        if (wordBrush is not null)
            foreach (var word in words)
            {
                var start = Math.Clamp(word.Start, 0, line.Length);
                var length = Math.Clamp(word.Length, 0, line.Length - start);
                if (length > 0 && text.BuildHighlightGeometry(origin, start, length) is { } box) context.DrawGeometry(wordBrush, null, box);
            }
        context.DrawText(text, origin);
    }
}
