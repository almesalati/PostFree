using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace PostFree.Desktop.Views;

/// <summary>
/// Search and replace for a <see cref="KeyValueGrid"/> (<see cref="Target"/>): the search is the grid's <see cref="KeyValueGrid.Filter"/>,
/// the count its <see cref="KeyValueGrid.MatchCount"/>, and Replace all its <see cref="KeyValueGrid.Replace"/>. Ctrl+F / Ctrl+H work
/// anywhere in the grid's parent panel.
/// </summary>
public partial class GridSearchBar : UserControl
{
    public static readonly StyledProperty<KeyValueGrid?> TargetProperty = AvaloniaProperty.Register<GridSearchBar, KeyValueGrid?>(nameof(Target));

    public KeyValueGrid? Target
    {
        get => GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    InputElement? _keyScope;

    public GridSearchBar()
    {
        InitializeComponent();
        FindBox.TextChanged += (_, _) =>
        {
            if (Target is { } grid && grid.Filter != FindBox.Text) grid.Filter = FindBox.Text;
        };
        FindBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || string.IsNullOrEmpty(FindBox.Text)) return;
            FindBox.Text = "";
            e.Handled = true;
        };
        WithBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            ReplaceAll();
            e.Handled = true;
        };
        ReplaceAllButton.Click += (_, _) => ReplaceAll();
        AddHandler(KeyDownEvent, OnShortcut);
    }

    /// <summary>Replace all; returns what it reports (tests).</summary>
    internal int ReplaceAll()
    {
        if (Target is not { } grid || string.IsNullOrEmpty(FindBox.Text)) return 0;
        var n = grid.Replace(FindBox.Text, WithBox.Text ?? "", NamesCheck.IsChecked == true);
        CountText.Text = n == 0 ? "Nothing to replace" : $"Replaced {n} value{(n == 1 ? "" : "s")}";
        return n;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != TargetProperty) return;
        if (change.OldValue is KeyValueGrid old)
        {
            old.PropertyChanged -= OnTargetChanged;
            old.AttachedToVisualTree -= OnTargetAttached;
        }
        _keyScope?.RemoveHandler(KeyDownEvent, OnShortcut);
        _keyScope = null;
        if (change.NewValue is not KeyValueGrid grid) return;
        grid.PropertyChanged += OnTargetChanged;
        grid.AttachedToVisualTree += OnTargetAttached;
        if (grid.IsAttachedToVisualTree()) OnTargetAttached(grid, null);
        FindBox.Text = grid.Filter ?? "";
        ShowCount(grid.MatchCount);
    }

    /// <summary>The shortcuts also work in the grid and what sits beside it (the panel holding both).</summary>
    void OnTargetAttached(object? sender, VisualTreeAttachmentEventArgs? e)
    {
        if (Target?.GetVisualParent() is not InputElement scope || scope == _keyScope) return;
        _keyScope?.RemoveHandler(KeyDownEvent, OnShortcut);
        (_keyScope = scope).AddHandler(KeyDownEvent, OnShortcut);
    }

    void OnTargetChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == KeyValueGrid.FilterProperty && (string?)e.NewValue is var filter && FindBox.Text != (filter ?? "")) FindBox.Text = filter ?? "";
        else if (e.Property == KeyValueGrid.MatchCountProperty) ShowCount((int)e.NewValue!);
    }

    void ShowCount(int n) => CountText.Text = n < 0 ? "" : n == 0 ? "No matches" : $"{n} match{(n == 1 ? "" : "es")}";

    void OnShortcut(object? sender, KeyEventArgs e)
    {
        var mod = Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control;
        if (e.Handled || e.KeyModifiers != mod || e.Key is not (Key.F or Key.H)) return;
        if (e.Key == Key.H)
        {
            ReplaceToggle.IsChecked = true;
            (string.IsNullOrEmpty(FindBox.Text) ? FindBox : WithBox).Focus();
        }
        else
        {
            FindBox.Focus();
            FindBox.SelectAll();
        }
        e.Handled = true;
    }
}
