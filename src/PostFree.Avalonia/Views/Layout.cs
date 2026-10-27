using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;

namespace PostFree.Desktop.Views;

/// <summary>
/// <c>views:Splits.Key="name"</c> on a Grid remembers its GridSplitter positions (row and column sizes) in AppSettings,
/// shared by every grid with that key.
/// </summary>
public static class Splits
{
    static AppSettings? Settings => AppSettings.Current;

    public static readonly AttachedProperty<string?> KeyProperty = AvaloniaProperty.RegisterAttached<Grid, string?>("Key", typeof(Splits));

    public static string? GetKey(Grid grid) => grid.GetValue(KeyProperty);
    public static void SetKey(Grid grid, string? value) => grid.SetValue(KeyProperty, value);

    static Splits() => KeyProperty.Changed.AddClassHandler<Grid>((grid, e) =>
    {
        if (e.OldValue is not null) return;
        grid.Loaded += (_, _) => Restore(grid);
        grid.AddHandler(Thumb.DragCompletedEvent, (_, _) => Save(grid), RoutingStrategies.Bubble);
    });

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
