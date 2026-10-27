using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PostFree.Core.Model;

namespace PostFree.Desktop.ViewModels;

/// <summary>A row of a key/value grid: request params/headers/form fields and environment variables.</summary>
public interface IKeyValueRow : INotifyPropertyChanged
{
    bool Enabled { get; set; }
    string Key { get; set; }
    string Value { get; set; }
}

public sealed partial class KeyValueViewModel : ObservableObject, IKeyValueRow
{
    [ObservableProperty] public partial bool Enabled { get; set; } = true;
    [ObservableProperty] public partial string Key { get; set; } = "";
    [ObservableProperty] public partial string Value { get; set; } = "";
    [ObservableProperty] public partial string? Description { get; set; }
    [ObservableProperty] public partial bool IsFile { get; set; }

    public static KeyValueViewModel From(KeyValue kv) =>
        new() { Enabled = kv.Enabled, Key = kv.Key, Value = kv.Value, Description = kv.Description, IsFile = kv.IsFile };

    public KeyValue ToModel() =>
        new() { Enabled = Enabled, Key = Key, Value = Value, Description = string.IsNullOrEmpty(Description) ? null : Description, IsFile = IsFile };
}

/// <summary>ObservableCollection that raises <see cref="Changed"/> on add/remove and on any item property change.</summary>
public sealed class TrackedCollection<T> : ObservableCollection<T> where T : INotifyPropertyChanged
{
    public event EventHandler? Changed;

    public TrackedCollection() { }
    public TrackedCollection(IEnumerable<T> items) { foreach (var i in items) Add(i); }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null) foreach (T i in e.OldItems) i.PropertyChanged -= ItemChanged;
        if (e.NewItems is not null) foreach (T i in e.NewItems) i.PropertyChanged += ItemChanged;
        base.OnCollectionChanged(e);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    protected override void ClearItems()
    {
        foreach (var i in this) i.PropertyChanged -= ItemChanged;
        base.ClearItems();
    }

    void ItemChanged(object? sender, PropertyChangedEventArgs e) => Changed?.Invoke(this, EventArgs.Empty);

    public void ReplaceAll(IEnumerable<T> items)
    {
        Clear();
        foreach (var i in items) Add(i);
    }
}

public static class KeyValues
{
    public static TrackedCollection<KeyValueViewModel> From(IEnumerable<KeyValue> items) => new(items.Select(KeyValueViewModel.From));

    /// <summary>Rows with an empty key and value (e.g. a DataGrid's half-added row) are dropped.</summary>
    public static List<KeyValue> ToModel(IEnumerable<KeyValueViewModel> items) =>
        [.. items.Where(i => i.Key.Length > 0 || i.Value.Length > 0).Select(i => i.ToModel())];
}

/// <summary>Two-way mapping between a URL's query string and Params rows. No encoding: {{vars}} stay as typed.</summary>
public static class QueryString
{
    public static List<(string Key, string Value)> Parse(string url)
    {
        var q = url.IndexOf('?');
        if (q < 0) return [];
        var query = url[(q + 1)..];
        var hash = query.IndexOf('#');
        if (hash >= 0) query = query[..hash];
        return [.. query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p =>
        {
            var eq = p.IndexOf('=');
            return eq < 0 ? (p, "") : (p[..eq], p[(eq + 1)..]);
        })];
    }

    public static string Build(string url, IEnumerable<(string Key, string Value)> pairs)
    {
        var q = url.IndexOf('?');
        var hash = url.IndexOf('#', q < 0 ? 0 : q);
        var fragment = hash >= 0 ? url[hash..] : "";
        var baseUrl = q >= 0 ? url[..q] : hash >= 0 ? url[..hash] : url;
        var query = string.Join('&', pairs.Where(p => p.Key.Length > 0).Select(p => p.Value.Length > 0 ? $"{p.Key}={p.Value}" : p.Key));
        return baseUrl + (query.Length > 0 ? "?" + query : "") + fragment;
    }
}
