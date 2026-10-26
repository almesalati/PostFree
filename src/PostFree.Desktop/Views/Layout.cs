using System.Collections;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace PostFree.Desktop.Views;

/// <summary>
/// Keep-alive tab content: one ContentPresenter per recently used tab (LRU, <see cref="Capacity"/>), only the selected one visible.
/// A TabControl rebuilds its single content presenter on every switch, re-templating every editor; this just flips Visibility.
/// </summary>
public sealed class TabHost : Grid
{
    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource), typeof(IEnumerable), typeof(TabHost), new PropertyMetadata(null, (d, e) => ((TabHost)d).OnItemsSourceChanged(e)));

    public static readonly DependencyProperty SelectedItemProperty = DependencyProperty.Register(
        nameof(SelectedItem), typeof(object), typeof(TabHost), new PropertyMetadata(null, (d, e) => ((TabHost)d).Show(e.NewValue)));

    /// <summary>Most recently shown first.</summary>
    readonly List<ContentPresenter> _live = [];

    public int Capacity { get; set; } = 8;

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public object? SelectedItem
    {
        get => GetValue(SelectedItemProperty);
        set => SetValue(SelectedItemProperty, value);
    }

    void Show(object? item)
    {
        var shown = item is null ? null : _live.Find(p => p.Content == item);
        if (item is not null && shown is null)
        {
            shown = new ContentPresenter { Content = item };
            Children.Add(shown);
        }
        if (shown is not null)
        {
            _live.Remove(shown);
            _live.Insert(0, shown);
        }
        foreach (var p in _live) p.Visibility = p == shown ? Visibility.Visible : Visibility.Collapsed;
        while (_live.Count > Capacity) Evict(_live[^1]);
    }

    void Evict(ContentPresenter p)
    {
        _live.Remove(p);
        Children.Remove(p);
    }

    void OnItemsSourceChanged(DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is INotifyCollectionChanged old) old.CollectionChanged -= OnItemsChanged;
        if (e.NewValue is INotifyCollectionChanged now) now.CollectionChanged += OnItemsChanged;
        Prune();
    }

    void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Prune();

    /// <summary>Closed tabs release their visuals right away.</summary>
    void Prune()
    {
        var items = ItemsSource?.Cast<object>().ToHashSet() ?? [];
        foreach (var p in _live.Where(p => !items.Contains(p.Content)).ToList()) Evict(p);
    }
}

/// <summary>
/// <c>Splits.Key="name"</c> on a Grid remembers its GridSplitter positions (row and column sizes) in AppSettings,
/// shared by every grid with that key.
/// </summary>
public static class Splits
{
    public static AppSettings? Settings { get; set; }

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
