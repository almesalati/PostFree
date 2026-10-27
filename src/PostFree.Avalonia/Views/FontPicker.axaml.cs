using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace PostFree.Desktop.Views;

/// <summary>
/// Font picker for Preferences: <see cref="Value"/> is the stored family name ("" = Default, the bundled JetBrains Mono). The
/// installed families come from <see cref="Fonts.All"/> (enumerated once, on the pool); until then the list holds the default and
/// bundled rows. Search filters as you type; Up/Down move, Enter or a click picks and closes.
/// </summary>
public partial class FontPicker : UserControl
{
    public static readonly StyledProperty<string> ValueProperty =
        AvaloniaProperty.Register<FontPicker, string>(nameof(Value), "", defaultBindingMode: BindingMode.TwoWay);

    /// <summary>Initial state of the flyout's Monospace only filter (on for the editor font).</summary>
    public static readonly StyledProperty<bool> MonospaceOnlyProperty = AvaloniaProperty.Register<FontPicker, bool>(nameof(MonospaceOnly));

    IReadOnlyList<FontEntry> _all = Fonts.Head;
    List<FontEntry> _rows = [];

    public FontPicker()
    {
        InitializeComponent();
        Toggle.Flyout!.Opened += (_, _) =>
        {
            SearchBox.Text = "";
            MonoBox.IsChecked = MonospaceOnly;
            Refresh();
            SearchBox.Focus();
        };
        SearchBox.TextChanged += (_, _) => Refresh();
        MonoBox.IsCheckedChanged += (_, _) => Refresh();
        SearchBox.KeyDown += OnSearchKey;
        List.AddHandler(TappedEvent, (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is FontEntry row) Pick(row);
        });
        List.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || List.SelectedItem is not FontEntry row) return;
            Pick(row);
            e.Handled = true;
        };
        UpdateLabel();
    }

    public string Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public bool MonospaceOnly
    {
        get => GetValue(MonospaceOnlyProperty);
        set => SetValue(MonospaceOnlyProperty, value);
    }

    protected override async void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _all = await Fonts.All;
        UpdateLabel();
        if (Toggle.Flyout!.IsOpen) Refresh();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty) UpdateLabel();
    }

    /// <summary>The stored name in its face (default and bundled from the app), or flagged when this machine doesn't have it.</summary>
    void UpdateLabel()
    {
        var value = Value.Trim();
        var entry = _all.FirstOrDefault(f => string.Equals(f.Value, value, StringComparison.OrdinalIgnoreCase));
        Label.Text = entry?.Name ?? value;
        Label.FontFamily = entry?.Family ?? Fonts.Family("", ligatures: false);
        // Only once the installed list is in: before, every non-bundled name would look missing.
        Missing.IsVisible = _all.Count > Fonts.Head.Count && !Fonts.IsAvailable(value, _all);
        ToolTip.SetTip(Toggle, Missing.IsVisible ? $"{value} isn't installed on this computer; text uses {Fonts.Mono} instead." : null);
    }

    void Refresh()
    {
        _rows = Fonts.Filter(_all, SearchBox.Text, MonoBox.IsChecked == true);
        List.ItemsSource = _rows;
        List.SelectedItem = _rows.FirstOrDefault(f => string.Equals(f.Value, Value.Trim(), StringComparison.OrdinalIgnoreCase)) ?? _rows.FirstOrDefault();
        if (List.SelectedItem is { } selected) List.ScrollIntoView(selected);
        Empty.IsVisible = _rows.Count == 0;
    }

    void OnSearchKey(object? sender, KeyEventArgs e)
    {
        var at = List.SelectedIndex;
        switch (e.Key)
        {
            case Key.Enter when List.SelectedItem is FontEntry row:
                Pick(row);
                break;
            case Key.Down when at + 1 < _rows.Count:
                List.SelectedIndex = at + 1;
                List.ScrollIntoView(at + 1);
                break;
            case Key.Up when at > 0:
                List.SelectedIndex = at - 1;
                List.ScrollIntoView(at - 1);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    void Pick(FontEntry row)
    {
        Value = row.Value;
        Toggle.Flyout!.Hide();
    }
}
