using System.Collections.Specialized;
using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using PostFree.Desktop.Converters;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class CollectionRunnerWindow : ToolWindow
{
    public CollectionRunnerWindow() => InitializeComponent();
}

/// <summary>
/// The runner's results drawn by one control (<see cref="DrawnRowList"/>), in the header grid's columns: #, method, request, status (in
/// the status brush), time, passed, failed, problem (its first line; the tooltip has it all). Double-click or Enter opens the request. A ListBox spent ~4 ms per realized row on its container,
/// eight text blocks and their styles: the first rows of a run were a 60-180 ms UI step. Rows are only appended during a run (and the
/// list is cleared before the next), so a row's shaped text is cached by its index.
/// </summary>
public sealed class RunResultList : DrawnRowList
{
    public static readonly StyledProperty<IReadOnlyList<RunRow>?> ItemsProperty =
        AvaloniaProperty.Register<RunResultList, IReadOnlyList<RunRow>?>(nameof(Items));

    // The header's ColumnDefinitions="40,80,*,130,80,60,60,*": fixed width or star share, and the side margin of status and error.
    // Status is fixed so "404 Not Found" fits at the default width; the error column gives way (its tooltip has the whole text).
    static readonly (double Width, double Star, double Margin)[] Columns =
        [(40, 0, 0), (80, 0, 0), (0, 1, 0), (130, 0, 12), (80, 0, 0), (60, 0, 0), (60, 0, 0), (0, 1, 12)];
    const double FixedWidth = 450, Stars = 2;

    /// <summary>Shaped cells of the rows painted lately, by row index.</summary>
    readonly Dictionary<int, FormattedText[]> _texts = [];
    int _first = int.MaxValue, _last = -1;
    int _selected = -1;

    public IReadOnlyList<RunRow>? Items
    {
        get => GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public static readonly StyledProperty<ICommand?> OpenCommandProperty = AvaloniaProperty.Register<RunResultList, ICommand?>(nameof(OpenCommand));

    /// <summary>Double-click or Enter on a row; its parameter is the <see cref="RunRow"/>.</summary>
    public ICommand? OpenCommand
    {
        get => GetValue(OpenCommandProperty);
        set => SetValue(OpenCommandProperty, value);
    }

    public RunResultList() => DoubleTapped += (_, e) => Open(RowAt(e.GetPosition(this).Y));

    void Open(int index)
    {
        if (index >= 0 && index < Count) OpenCommand?.Execute(Items![index]);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None || _selected < 0) return;
        Open(_selected);
        e.Handled = true; // not the window's default button, Run
    }

    protected override int Count => Items?.Count ?? 0;

    public override int SelectedRow => _selected;

    public override void SelectRow(int index)
    {
        var old = _selected;
        _selected = index;
        SelectionMoved(old, index);
    }

    public override string RowName(int index)
    {
        var r = Items![index];
        return $"{r.Iteration}, {r.Method} {r.Name}, {r.Status}, {r.Time}, {r.Passed} passed, {r.Failed} failed{(r.Problem is null ? "" : ", " + r.Problem)}";
    }

    protected override object? RowTip(int index) => Items![index].Problem;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ItemsProperty) return;
        if (change.OldValue is INotifyCollectionChanged old) old.CollectionChanged -= OnItemsChanged;
        if (change.NewValue is INotifyCollectionChanged now) now.CollectionChanged += OnItemsChanged;
        Reset();
    }

    void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewStartingIndex + e.NewItems!.Count == Count) RowsAdded(e.NewStartingIndex);
        else Reset();
    }

    void Reset()
    {
        _selected = -1;
        ItemsReset();
    }

    protected override double MeasureRow() => Math.Ceiling(Text("Ag", FontSize, null).Height) + 2 * PadY;

    protected override void ClearTexts() => _texts.Clear();

    protected override void RenderRow(DrawingContext context, int index, Rect box)
    {
        (_first, _last) = (Math.Min(_first, index), Math.Max(_last, index));
        if (!_texts.TryGetValue(index, out var cells))
        {
            var r = Items![index];
            var (primary, critical) = (Brush("TextFillColorPrimaryBrush"), Brush("SystemFillColorCriticalBrush"));
            string[] text = [r.Iteration.ToString(CultureInfo.CurrentCulture), r.Method, r.Name, r.Status, r.Time,
                r.Passed.ToString(CultureInfo.CurrentCulture), r.Failed.ToString(CultureInfo.CurrentCulture), r.Problem?.Split('\n')[0].TrimEnd() ?? ""];
            _texts[index] = cells = new FormattedText[Columns.Length];
            for (var c = 0; c < cells.Length; c++)
            {
                cells[c] = Text(text[c], FontSize, c == 3 ? Brush(StatusBrushConverter.Key(r.StatusCode)) : c == 7 || c == 6 && r.Failed > 0 ? critical : primary);
                cells[c].Trimming = TextTrimming.CharacterEllipsis;
                cells[c].MaxLineCount = 1;
            }
        }
        var star = Math.Max(0, box.Width - 2 * PadX - FixedWidth) / Stars;
        var x = PadX;
        for (var c = 0; c < cells.Length; c++)
        {
            var (width, share, margin) = Columns[c];
            var column = width + share * star;
            var max = Math.Max(0, column - 2 * margin);
            if (cells[c].MaxTextWidth != max) cells[c].MaxTextWidth = max;
            if (max > 0) context.DrawText(cells[c], new Point(x + margin, box.Y + PadY));
            x += column;
        }
    }

    protected override void OnRowsRendered()
    {
        // Keep a few screens around the rows in view (scrolling back), drop the rest.
        if (_texts.Count > 4 * (_last - _first + 1) + 64)
            foreach (var key in _texts.Keys.Where(k => k < _first || k > _last).ToList()) _texts.Remove(key);
        (_first, _last) = (int.MaxValue, -1);
    }
}
