using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using PostFree.Core.Text;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The diff of two texts (DataContext: a <see cref="DiffViewModel"/>): field mode for item files, else side-by-side or inline line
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
        (vm.Inline ? InlineRows : SideRows).ScrollIntoView(vm.CurrentIndex);
    }
}

/// <summary>
/// One diff line drawn directly, without child controls (a row of TextBlocks cost ~2.5 ms to realize; this draws in a fraction):
/// side by side (old | new) or inline (old no., new no., sign, line), tinted with the diff tokens (the Border.diffRemoved /
/// diffAdded brushes, DiffRemovedWordBrush / DiffAddedWordBrush for the changed words), font from the list (MonoFont, caption size).
/// </summary>
public sealed class DiffLineView : Control
{
    public static readonly StyledProperty<DiffTextRow?> RowProperty = AvaloniaProperty.Register<DiffLineView, DiffTextRow?>(nameof(Row));
    public static readonly StyledProperty<bool> InlineProperty = AvaloniaProperty.Register<DiffLineView, bool>(nameof(Inline));

    // Same as TextBlock.lineNo (44 wide, 8 right padding) and TextBlock.diffSign (16).
    const double NumberWidth = 44, NumberPadding = 8, SignWidth = 16;

    static DiffLineView() => AffectsRender<DiffLineView>(RowProperty, InlineProperty);

    public DiffLineView() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    public DiffTextRow? Row
    {
        get => GetValue(RowProperty);
        set => SetValue(RowProperty, value);
    }

    public bool Inline
    {
        get => GetValue(InlineProperty);
        set => SetValue(InlineProperty, value);
    }

    Typeface Typeface => new(TextElement.GetFontFamily(this));
    double FontSize => TextElement.GetFontSize(this);

    static (Typeface, double, double) _lineHeight; // last font → line height, so measuring a row doesn't lay out text

    protected override Size MeasureOverride(Size availableSize)
    {
        var (typeface, size) = (Typeface, FontSize);
        if (_lineHeight.Item1 != typeface || _lineHeight.Item2 != size) _lineHeight = (typeface, size, Math.Ceiling(Text("0", null).Height));
        return new(0, _lineHeight.Item3);
    }

    IBrush? Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var value) ? value as IBrush : null;

    FormattedText Text(string text, IBrush? brush) =>
        new(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface, FontSize, brush);

    public override void Render(DrawingContext context)
    {
        if (Row is not { } row) return;
        var (w, h) = (Bounds.Width, Bounds.Height);
        var removed = Brush("SystemFillColorCriticalBackgroundBrush");
        var added = Brush("SystemFillColorSuccessBackgroundBrush");
        var removedWord = Brush("DiffRemovedWordBrush");
        var addedWord = Brush("DiffAddedWordBrush");
        var number = Brush("TextFillColorTertiaryBrush");
        var foreground = Brush("TextFillColorPrimaryBrush");
        if (Inline)
        {
            if (row.IsOld && removed is not null) context.FillRectangle(removed, new Rect(0, 0, w, h));
            if (row.IsNew && added is not null) context.FillRectangle(added, new Rect(0, 0, w, h));
            Number(context, row.LeftNo, 0, h, number);
            Number(context, row.RightNo, NumberWidth, h, number);
            if (row.Sign.Length > 0)
            {
                var sign = Text(row.Sign, Brush("TextFillColorSecondaryBrush"));
                context.DrawText(sign, new Point(2 * NumberWidth + (SignWidth - sign.Width) / 2, (h - sign.Height) / 2));
            }
            var x = 2 * NumberWidth + SignWidth;
            Line(context, row.Text, row.TextWords, x, w - x, h, foreground, row.IsNew ? addedWord : removedWord);
            return;
        }
        var half = Math.Floor((w - 1) / 2);
        if (row.IsOld && removed is not null) context.FillRectangle(removed, new Rect(0, 0, half, h));
        if (row.IsNew && added is not null) context.FillRectangle(added, new Rect(half + 1, 0, w - half - 1, h));
        if (Brush("DividerStrokeColorDefaultBrush") is { } divider) context.FillRectangle(divider, new Rect(half, 0, 1, h));
        Number(context, row.LeftNo, 0, h, number);
        Line(context, row.Left, row.LeftWords, NumberWidth, half - NumberWidth, h, foreground, removedWord);
        Number(context, row.RightNo, half + 1, h, number);
        Line(context, row.Right, row.RightWords, half + 1 + NumberWidth, w - half - 1 - NumberWidth, h, foreground, addedWord);
    }

    void Number(DrawingContext context, int? no, double x, double h, IBrush? brush)
    {
        if (no is not { } n) return;
        var text = Text(n.ToString(System.Globalization.CultureInfo.InvariantCulture), brush);
        context.DrawText(text, new Point(x + NumberWidth - NumberPadding - text.Width, (h - text.Height) / 2));
    }

    void Line(DrawingContext context, string line, IReadOnlyList<TextSpan> words, double x, double width, double h, IBrush? brush, IBrush? wordBrush)
    {
        if (line.Length == 0 || width <= 0) return;
        // Clipped to the column, not trimmed: hit testing a trimmed FormattedText for the highlights can spin.
        var text = Text(line, brush);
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
