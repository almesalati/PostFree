using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace PostFree.Desktop.Views;

/// <summary>
/// <c>Splits.Key="name"</c> on a Grid remembers its GridSplitter positions (row and column sizes) in AppSettings,
/// shared by every grid with that key.
/// </summary>
public static class Splits
{
    static AppSettings? Settings => AppSettings.Current;

    public static readonly DependencyProperty KeyProperty = DependencyProperty.RegisterAttached(
        "Key", typeof(string), typeof(Splits), new PropertyMetadata(null, OnKeyChanged));

    public static string? GetKey(DependencyObject d) => (string?)d.GetValue(KeyProperty);
    public static void SetKey(DependencyObject d, string? value) => d.SetValue(KeyProperty, value);

    static void OnKeyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Grid grid || e.OldValue is not null) return;
        grid.Loaded += (_, _) => Restore(grid);
        grid.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => Save(grid)));
    }

    static void Restore(Grid grid)
    {
        if (Settings is null || GetKey(grid) is not { } key) return;
        if (Settings.Splits.GetValueOrDefault(key + ":c") is { } cols && cols.Length == grid.ColumnDefinitions.Count)
            for (var i = 0; i < cols.Length; i++)
                if (Size(grid.ColumnDefinitions[i].Width, cols[i]) is { } w) grid.ColumnDefinitions[i].Width = w;
        if (Settings.Splits.GetValueOrDefault(key + ":r") is { } rows && rows.Length == grid.RowDefinitions.Count)
            for (var i = 0; i < rows.Length; i++)
                if (Size(grid.RowDefinitions[i].Height, rows[i]) is { } h) grid.RowDefinitions[i].Height = h;
    }

    /// <summary>Stars keep their proportions (actual sizes as weights), pixels their size; Auto is left alone.</summary>
    static GridLength? Size(GridLength current, double saved) =>
        current.IsAuto || saved <= 0 ? null : new GridLength(saved, current.IsStar ? GridUnitType.Star : GridUnitType.Pixel);

    static void Save(Grid grid)
    {
        if (Settings is null || GetKey(grid) is not { } key) return;
        Settings.Splits[key + ":c"] = [.. grid.ColumnDefinitions.Select(c => c.ActualWidth)];
        Settings.Splits[key + ":r"] = [.. grid.RowDefinitions.Select(r => r.ActualHeight)];
    }
}
