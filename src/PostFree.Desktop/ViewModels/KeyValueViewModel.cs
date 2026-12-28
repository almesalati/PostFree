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

    /// <summary>The value saved elsewhere (a teammate, another tab) while this row had an unsaved edit; null when there is none.</summary>
    string? Theirs { get; set; }
    bool HasConflict { get; }
    static string TipFor(string? theirs) =>
        $"Changed elsewhere to {(string.IsNullOrEmpty(theirs) ? "an empty value" : $"\"{(theirs.Length > 200 ? theirs[..200] + "…" : theirs)}\"")} while you were editing. Click to use that value; saving keeps yours.";
}

public sealed partial class KeyValueViewModel : ObservableObject, IKeyValueRow, IEditTracked
{
    /// <summary>FileMissing and FileHasVariables are checked after load: they never mark the tab dirty.</summary>
    public bool IsEdit(string? propertyName) => propertyName is not (nameof(FileMissing) or nameof(FileHasVariables) or nameof(HasLongDescription)
        or nameof(Theirs) or nameof(HasConflict) or nameof(ConflictTip));

    [ObservableProperty] public partial bool Enabled { get; set; } = true;
    [ObservableProperty] public partial string Key { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasConflict))] public partial string Value { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasConflict), nameof(ConflictTip))] public partial string? Theirs { get; set; }
    public bool HasConflict => Theirs is not null && Theirs != Value;
    public string ConflictTip => IKeyValueRow.TipFor(Theirs);
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLongDescription))] public partial string? Description { get; set; }
    /// <summary>More than one line: the grid cell shows the first, the description editor all of it.</summary>
    public bool HasLongDescription => Description?.Contains('\n') == true;
    [ObservableProperty] public partial bool IsFile { get; set; }
    /// <summary>Form-data part Content-Type; empty for the default.</summary>
    [ObservableProperty] public partial string ContentType { get; set; } = "";
    /// <summary>A file row whose path doesn't exist (checked off the UI thread).</summary>
    [ObservableProperty] public partial bool FileMissing { get; private set; }

    public static KeyValueViewModel From(KeyValue kv) =>
        new() { Enabled = kv.Enabled, Key = kv.Key, Value = kv.Value, Description = kv.Description, IsFile = kv.IsFile, ContentType = kv.ContentType ?? "" };

    public KeyValue ToModel() => new()
    {
        Enabled = Enabled, Key = Key, Value = Value, Description = string.IsNullOrEmpty(Description) ? null : Description, IsFile = IsFile,
        ContentType = ContentType.Length == 0 ? null : ContentType,
    };

    /// <summary>A file row whose path still has {{variables}} after resolving: not checked (hint instead of a warning).</summary>
    [ObservableProperty] public partial bool FileHasVariables { get; private set; }

    /// <summary>Resolves {{variables}} in the path with the hosting tab's variables; set by the grid that shows the row.</summary>
    public Func<string, string>? Resolver
    {
        get;
        set { field = value; CheckFile(); }
    }

    partial void OnValueChanged(string value) => CheckFile();
    partial void OnIsFileChanged(bool value) => CheckFile();

    // NOTE: checked when the path or the file flag changes (and when the row is shown); switching environments doesn't re-check.
    void CheckFile() => _ = CheckFileAsync();

    async Task CheckFileAsync()
    {
        var value = Value;
        var path = IsFile && value.Length > 0 && Resolver is { } resolve ? resolve(value) : value;
        var unresolved = path.Contains("{{", StringComparison.Ordinal);
        FileHasVariables = IsFile && unresolved;
        if (!IsFile || path.Length == 0 || unresolved) { FileMissing = false; return; }
        var missing = !await Task.Run(() => File.Exists(path));
        if (value == Value && IsFile) FileMissing = missing;
    }
}

/// <summary>The non-generic face of <see cref="TrackedCollection{T}"/> (views that take any row type).</summary>
public interface ITrackedCollection
{
    event EventHandler? Changed;
}

/// <summary>An item with view-only properties (loading state, derived views): only edits of the others count as changes.</summary>
public interface IEditTracked
{
    bool IsEdit(string? propertyName);
}

/// <summary>ObservableCollection that raises <see cref="Changed"/> on add/remove and on any item property change (an
/// <see cref="IEditTracked"/> item's edits only).</summary>
public sealed class TrackedCollection<T> : ObservableCollection<T>, ITrackedCollection where T : INotifyPropertyChanged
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

    void ItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is IEditTracked item && !item.IsEdit(e.PropertyName)) return;
        Changed?.Invoke(this, EventArgs.Empty);
    }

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
