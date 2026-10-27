using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;

namespace PostFree.Desktop.Views;

/// <summary>
/// Two panes and a splitter: stacked (first above second) or side by side (<see cref="IsHorizontal"/>).
/// Switching only re-assigns grid rows/columns, so the panes keep their visuals (no re-templating).
/// The split ratio is remembered per orientation under <see cref="Key"/> in AppSettings (same keys as the WPF app).
/// </summary>
public sealed class SplitPane : Grid
{
    public static readonly StyledProperty<bool> IsHorizontalProperty = AvaloniaProperty.Register<SplitPane, bool>(nameof(IsHorizontal));

    static SplitPane() => IsHorizontalProperty.Changed.AddClassHandler<SplitPane>((p, _) => p.Place());

    readonly GridSplitter _splitter = new() { Focusable = false, Theme = AppThemes.Get("PaneSplitterTheme") };

    public SplitPane()
    {
        _splitter.DragCompleted += (_, _) => SaveRatio();
        Loaded += (_, _) => Place();
    }

    public bool IsHorizontal
    {
        get => GetValue(IsHorizontalProperty);
        set => SetValue(IsHorizontalProperty, value);
    }

    /// <summary>Settings key; ratios are stored as "key:stacked" / "key:side".</summary>
    public string Key { get; set; } = "split";
    public double MinFirst { get; set; } = 140;
    public double MinSecond { get; set; } = 120;

    string SettingsKey => Key + (IsHorizontal ? ":side" : ":stacked");

    protected override void OnInitialized()
    {
        base.OnInitialized();
        Children.Insert(Math.Min(1, Children.Count), _splitter);
        Place();
    }

    void Place()
    {
        if (Children.Count < 3) return;
        var saved = AppSettings.Current?.Splits.GetValueOrDefault(SettingsKey);
        var (a, b) = saved is [> 0 and var x, > 0 and var y] ? (x, y) : (1.0, 1.0);
        RowDefinitions.Clear();
        ColumnDefinitions.Clear();
        Control first = Children[0], second = Children[2];
        if (IsHorizontal)
        {
            ColumnDefinitions.Add(new ColumnDefinition(a, GridUnitType.Star) { MinWidth = MinFirst });
            ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            ColumnDefinitions.Add(new ColumnDefinition(b, GridUnitType.Star) { MinWidth = MinSecond });
            (_splitter.Width, _splitter.Height) = (6, double.NaN);
            (_splitter.HorizontalAlignment, _splitter.VerticalAlignment) = (HorizontalAlignment.Center, VerticalAlignment.Stretch);
            _splitter.ResizeDirection = GridResizeDirection.Columns;
            _splitter.Classes.Set("columns", true);
            _splitter.Classes.Set("rows", false);
            _splitter.Cursor = new Cursor(StandardCursorType.SizeWestEast);
        }
        else
        {
            RowDefinitions.Add(new RowDefinition(a, GridUnitType.Star) { MinHeight = MinFirst });
            RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            RowDefinitions.Add(new RowDefinition(b, GridUnitType.Star) { MinHeight = MinSecond });
            (_splitter.Width, _splitter.Height) = (double.NaN, 6);
            (_splitter.HorizontalAlignment, _splitter.VerticalAlignment) = (HorizontalAlignment.Stretch, VerticalAlignment.Center);
            _splitter.ResizeDirection = GridResizeDirection.Rows;
            _splitter.Classes.Set("rows", true);
            _splitter.Classes.Set("columns", false);
            _splitter.Cursor = new Cursor(StandardCursorType.SizeNorthSouth);
        }
        var horizontal = IsHorizontal ? 1 : 0;
        SetRow(first, 0); SetColumn(first, 0);
        SetRow(_splitter, 1 - horizontal); SetColumn(_splitter, horizontal);
        SetRow(second, 2 - 2 * horizontal); SetColumn(second, 2 * horizontal);
    }

    void SaveRatio()
    {
        if (AppSettings.Current is not { } settings) return;
        settings.Splits[SettingsKey] = IsHorizontal
            ? [ColumnDefinitions[0].ActualWidth, ColumnDefinitions[2].ActualWidth]
            : [RowDefinitions[0].ActualHeight, RowDefinitions[2].ActualHeight];
    }
}
