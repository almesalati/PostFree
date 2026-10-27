using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Changed files plus the selected file's diff. DataContext: a <see cref="ChangesViewModel"/>.</summary>
public partial class ChangesView : UserControl
{
    public ChangesView() => InitializeComponent();
}

/// <summary>
/// The changed files, drawn like <see cref="DiffLines"/> (<see cref="DrawnRowList"/>): a row is the change letter (A / M / D / R in the
/// kind's brush), the item's name and its location below in caption size. A ListBox of row controls spent ~1 ms per realized row on its
/// item containers. The tooltip is the row under the pointer's. Screen readers name each row by the file, its change kind and location.
/// </summary>
public sealed class ChangedFileList : DrawnRowList
{
    public static readonly StyledProperty<IReadOnlyList<ChangedFile>?> ItemsProperty =
        AvaloniaProperty.Register<ChangedFileList, IReadOnlyList<ChangedFile>?>(nameof(Items));
    public static readonly StyledProperty<ChangedFile?> SelectedItemProperty =
        AvaloniaProperty.Register<ChangedFileList, ChangedFile?>(nameof(SelectedItem), defaultBindingMode: BindingMode.TwoWay);

    // The letter column as the old row and the sidebar list.
    const double LetterWidth = 20;

    /// <summary>Shaped letter, name and location of the rows painted lately (cleared when the items, font or theme change).</summary>
    readonly Dictionary<ChangedFile, (FormattedText Letter, FormattedText Name, FormattedText Location)> _texts = [];
    readonly HashSet<ChangedFile> _painted = [];

    static ChangedFileList()
    {
        AffectsMeasure<ChangedFileList>(ItemsProperty);
        AffectsRender<ChangedFileList>(SelectedItemProperty);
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

    protected override int Count => Items?.Count ?? 0;

    public override int SelectedRow => SelectedItem is { } selected && Items is { } items ? IndexOf(items, selected) : -1;

    public override void SelectRow(int index) => SelectedItem = Items![index];

    public override string RowName(int index)
    {
        var f = Items![index];
        return f.Location.Length > 0 ? $"{f.Name}, {f.Kind}, {f.Location}" : $"{f.Name}, {f.Kind}";
    }

    protected override object? RowTip(int index) => Items![index].Tip;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsProperty) ItemsReset();
        else if (change.Property == SelectedItemProperty)
            SelectionMoved(change.OldValue is ChangedFile old && Items is { } items ? IndexOf(items, old) : -1, SelectedRow);
    }

    static int IndexOf(IReadOnlyList<ChangedFile> items, ChangedFile file)
    {
        for (var i = 0; i < items.Count; i++) if (ReferenceEquals(items[i], file)) return i;
        return -1;
    }

    protected override double MeasureRow() => Math.Ceiling(Text("Ag", FontSize, null).Height + Text("Ag", CaptionSize, null).Height) + 2 * PadY;

    protected override void ClearTexts() => _texts.Clear();

    protected override void RenderRow(DrawingContext context, int index, Rect box)
    {
        var file = Items![index];
        _painted.Add(file);
        if (!_texts.TryGetValue(file, out var t))
        {
            t = (Text(file.Kind.ToString()[..1], FontSize, Brush(file.Brush), FontWeight.SemiBold),
                Text(file.Name, FontSize, Brush("TextFillColorPrimaryBrush")), Text(file.Location, CaptionSize, Brush("TextFillColorSecondaryBrush")));
            t.Name.Trimming = t.Location.Trimming = TextTrimming.CharacterEllipsis;
            t.Name.MaxLineCount = t.Location.MaxLineCount = 1;
            _texts[file] = t;
        }
        var width = Math.Max(0, box.Width - 2 * PadX - LetterWidth);
        if (t.Name.MaxTextWidth != width) t.Name.MaxTextWidth = t.Location.MaxTextWidth = width;
        context.DrawText(t.Letter, new Point(PadX + (LetterWidth - 6 - t.Letter.Width) / 2, box.Y + PadY));
        context.DrawText(t.Name, new Point(PadX + LetterWidth, box.Y + PadY));
        context.DrawText(t.Location, new Point(PadX + LetterWidth, box.Y + PadY + t.Name.Height));
    }

    protected override void OnRowsRendered()
    {
        // Keep what this paint used and a few screens more (scrolling back), drop the rest.
        if (_texts.Count > 8 * _painted.Count + 64)
            foreach (var key in _texts.Keys.Where(k => !_painted.Contains(k)).ToList()) _texts.Remove(key);
        _painted.Clear();
    }
}
