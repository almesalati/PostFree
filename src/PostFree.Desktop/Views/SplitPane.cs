using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace PostFree.Desktop.Views;

/// <summary>
/// Two panes and a splitter: stacked (first above second) or side by side (<see cref="IsHorizontal"/>).
/// Switching only re-assigns grid rows/columns, so the panes keep their visuals (no re-templating).
/// The split ratio is remembered per orientation under <see cref="Key"/> in AppSettings.
/// </summary>
public sealed class SplitPane : Grid
{
    public static readonly DependencyProperty IsHorizontalProperty = DependencyProperty.Register(
        nameof(IsHorizontal), typeof(bool), typeof(SplitPane), new PropertyMetadata(false, (d, _) => ((SplitPane)d).Arrange()));

    readonly GridSplitter _splitter = new() { Background = System.Windows.Media.Brushes.Transparent, Focusable = false };

    public SplitPane()
    {
        _splitter.DragCompleted += (_, _) => SaveRatio();
        Loaded += (_, _) => Arrange();
    }

    public bool IsHorizontal
    {
        get => (bool)GetValue(IsHorizontalProperty);
        set => SetValue(IsHorizontalProperty, value);
    }

    /// <summary>Settings key; ratios are stored as "key:stacked" / "key:side".</summary>
    public string Key { get; set; } = "split";
    public double MinFirst { get; set; } = 140;
    public double MinSecond { get; set; } = 120;

    string SettingsKey => Key + (IsHorizontal ? ":side" : ":stacked");

    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        Children.Insert(Math.Min(1, Children.Count), _splitter);
        Arrange();
    }

    void Arrange()
    {
        if (Children.Count < 3) return;
        var saved = AppSettings.Current?.Splits.GetValueOrDefault(SettingsKey);
        var (a, b) = saved is [> 0 and var x, > 0 and var y] ? (x, y) : (1.0, 1.0);
        RowDefinitions.Clear();
        ColumnDefinitions.Clear();
        UIElement first = Children[0], second = Children[2];
        if (IsHorizontal)
        {
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(a, GridUnitType.Star), MinWidth = MinFirst });
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(b, GridUnitType.Star), MinWidth = MinSecond });
            (_splitter.Width, _splitter.Height) = (6, double.NaN);
            (_splitter.HorizontalAlignment, _splitter.VerticalAlignment) = (HorizontalAlignment.Center, VerticalAlignment.Stretch);
            _splitter.ResizeDirection = GridResizeDirection.Columns;
        }
        else
        {
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(a, GridUnitType.Star), MinHeight = MinFirst });
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition { Height = new GridLength(b, GridUnitType.Star), MinHeight = MinSecond });
            (_splitter.Width, _splitter.Height) = (double.NaN, 6);
            (_splitter.HorizontalAlignment, _splitter.VerticalAlignment) = (HorizontalAlignment.Stretch, VerticalAlignment.Center);
            _splitter.ResizeDirection = GridResizeDirection.Rows;
        }
        _splitter.Cursor = IsHorizontal ? System.Windows.Input.Cursors.SizeWE : System.Windows.Input.Cursors.SizeNS;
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
