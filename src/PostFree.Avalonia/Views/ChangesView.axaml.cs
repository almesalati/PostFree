using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Changed files plus the selected file's diff. DataContext: a <see cref="ChangesViewModel"/>.</summary>
public partial class ChangesView : UserControl
{
    public ChangesView() => InitializeComponent();
}

/// <summary>
/// A changed-file row, drawn: the change letter (A / M / D / R in the kind's brush), the item's name, its location below in caption
/// size. One element per row: a row of icon + TextBlock with runs cost ~3.5 ms to realize and style.
/// </summary>
public sealed class ChangedFileRow : Control
{
    public static readonly StyledProperty<ChangedFile?> FileProperty = AvaloniaProperty.Register<ChangedFileRow, ChangedFile?>(nameof(File));

    const double LetterWidth = 20;

    static ChangedFileRow() => AffectsMeasure<ChangedFileRow>(FileProperty);

    public ChangedFileRow() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    public ChangedFile? File
    {
        get => GetValue(FileProperty);
        set => SetValue(FileProperty, value);
    }

    FormattedText? _name, _location, _letter;

    IBrush? Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var value) ? value as IBrush : null;

    FormattedText Text(string text, double size, IBrush? brush, FontWeight weight = FontWeight.Normal) =>
        new(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(TextElement.GetFontFamily(this), FontStyle.Normal, weight), size, brush);

    protected override Size MeasureOverride(Size availableSize)
    {
        if (File is not { } file) return default;
        var size = TextElement.GetFontSize(this);
        var caption = this.TryFindResource("CaptionTextBlockFontSize", out var c) && c is double d ? d : size - 2;
        _letter = Text(file.Kind.ToString()[..1], size, Brush(file.Brush), FontWeight.SemiBold);
        _name = Text(file.Name, size, Brush("TextFillColorPrimaryBrush"));
        _location = Text(file.Location, caption, Brush("TextFillColorSecondaryBrush"));
        return new Size(0, Math.Ceiling(_name.Height + _location.Height));
    }

    public override void Render(DrawingContext context)
    {
        if (_name is null || _location is null || _letter is null) return;
        var width = Math.Max(0, Bounds.Width - LetterWidth);
        _name.MaxTextWidth = _location.MaxTextWidth = width;
        _name.Trimming = _location.Trimming = TextTrimming.CharacterEllipsis;
        _name.MaxLineCount = _location.MaxLineCount = 1;
        context.DrawText(_letter, new Point((LetterWidth - 6 - _letter.Width) / 2, 0));
        context.DrawText(_name, new Point(LetterWidth, 0));
        context.DrawText(_location, new Point(LetterWidth, _name.Height));
    }
}
