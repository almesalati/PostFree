using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Storage;
using PostFree.Core.Text;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// JSONPath filter over the shown body: debounced, evaluated off the UI thread through <see cref="JsonFilter.Apply"/>.
/// Recent queries are kept per request in .postfree/json-filters/&lt;requestId&gt;.txt.
/// </summary>
public sealed partial class ResponseViewModel
{
    const int MaxRecentQueries = 10;
    static readonly TimeSpan FilterDelay = TimeSpan.FromMilliseconds(250);

    CancellationTokenSource? _filterCts;
    string? _filterResult;
    /// <summary>The shown body parsed once for the queries typed over it (a 10 MB body parses in ~90 ms); dropped when the bar closes.</summary>
    // NOTE: held for as long as the bar stays open, at up to a few times the body's size once queries have walked all of it. Drop it
    // after a minute without a query if that memory matters.
    (string Raw, JsonNode? Root)? _filterRoot;
    readonly Lock _filterGate = new();

    [ObservableProperty] public partial bool IsFilterOpen { get; set; }
    [ObservableProperty] public partial string FilterText { get; set; } = "";
    [ObservableProperty] public partial string? FilterError { get; private set; }
    [ObservableProperty] public partial bool IsFiltering { get; private set; }
    /// <summary>The filter result; null while no filter applies.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFiltered))]
    public partial TextDocument? FilterDocument { get; private set; }
    public bool IsFiltered => IsFilterOpen && FilterDocument is not null;
    public ObservableCollection<string> RecentQueries { get; } = [];

    partial void OnIsFilterOpenChanged(bool value)
    {
        if (!value) _filterRoot = null;
        OnPropertyChanged(nameof(IsFiltered));
    }
    partial void OnFilterTextChanged(string value) => _ = RunFilterAsync(value);

    async Task RunFilterAsync(string query)
    {
        _filterCts?.Cancel();
        var cts = _filterCts = new CancellationTokenSource();
        if (string.IsNullOrWhiteSpace(query))
        {
            (FilterDocument, FilterError, _filterResult, IsFiltering) = (null, null, null, false);
            return;
        }
        try { await Task.Delay(FilterDelay, cts.Token); }
        catch (OperationCanceledException) { return; }

        var raw = Shown._raw;
        var parsed = _filterRoot is { } c && ReferenceEquals(c.Raw, raw);
        var cached = _filterRoot?.Root;
        var ui = Thread.CurrentThread;
        IsFiltering = true;
        try
        {
            var t = Perf.Now;
            var (text, doc, root) = await Task.Run(() =>
            {
                var root = parsed ? cached : JsonFilter.Parse(raw);
                string result;
                lock (_filterGate) result = JsonFilter.Apply(root, query); // a superseded query may still be running on the same root
                return (result, Document(result, ui), root);
            });
            _filterRoot = (raw, root);
            if (cts.IsCancellationRequested) return;
            (FilterDocument, FilterError, _filterResult) = (doc, null, text);
            _ = Perf.Rendered("json filter → rendered", t);
        }
        catch (FormatException ex)
        {
            if (!cts.IsCancellationRequested) FilterError = ex.Message;
        }
        finally
        {
            if (!cts.IsCancellationRequested) IsFiltering = false;
        }
    }

    [RelayCommand]
    void ToggleFilter()
    {
        IsFilterOpen = !IsFilterOpen;
        if (IsFilterOpen) (Section, BodyView) = (BodySection, PrettyView);
    }

    /// <summary>Puts <paramref name="path"/> into the filter bar and shows it (tree "Filter by this path").</summary>
    [RelayCommand]
    public void FilterBy(string path)
    {
        (Section, BodyView, IsFilterOpen) = (BodySection, PrettyView, true);
        FilterText = path;
    }

    [RelayCommand] void CopyFilterResult() => Copy(_filterResult ?? "");

    [RelayCommand] void UseRecentQuery(string? query) { if (query is not null) FilterText = query; }

    /// <summary>Remembers the current query once it produced a result (Enter, focus leaving the box, Copy result).</summary>
    public void RememberQuery()
    {
        var q = FilterText.Trim();
        if (q.Length == 0 || FilterError is not null || FilterDocument is null) return;
        if (RecentQueries.IndexOf(q) is var i && i == 0) return;
        if (i > 0) RecentQueries.RemoveAt(i);
        RecentQueries.Insert(0, q);
        while (RecentQueries.Count > MaxRecentQueries) RecentQueries.RemoveAt(RecentQueries.Count - 1);
        if (QueriesFile() is not { } file) return;
        var lines = RecentQueries.ToArray();
        _ = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllLines(file, lines);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // NOTE: recent queries are a convenience
        });
    }

    async Task LoadRecentQueriesAsync()
    {
        if (QueriesFile() is not { } file) return;
        try
        {
            var lines = await Task.Run(() => File.Exists(file) ? File.ReadAllLines(file) : []);
            RecentQueries.Clear();
            foreach (var line in lines.Where(l => l.Length > 0).Take(MaxRecentQueries)) RecentQueries.Add(line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    string? QueriesFile() => _root is null ? null : Path.Combine(_root, WorkspaceStore.LocalDir, "json-filters", _requestId.ToString("N") + ".txt");
}
