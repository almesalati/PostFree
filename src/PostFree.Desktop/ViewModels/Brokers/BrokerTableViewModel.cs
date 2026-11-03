using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;
using PostFree.Core.Sql;

namespace PostFree.Desktop.ViewModels;

/// <summary>A toolbar button of a broker list: acts on the selected rows (or on none: Add…).</summary>
public sealed record BrokerAction(string Title, string Icon, ICommand Command, bool Danger = false);

/// <summary>
/// A list of the management UI drawn by the results grid (<see cref="ISqlGridSource"/>: only the rows in view are painted, so a
/// page of 500 queues costs what fits the screen). Paged lists (queues, exchanges, connections, channels) filter, sort and page on
/// the server; the others filter and sort here. A refresh diffs by key: when nothing changed, nothing repaints.
/// </summary>
public sealed partial class BrokerTableViewModel : ObservableObject, ISqlGridSource
{
    readonly Func<RabbitRow, Task>? _open;
    List<RabbitRow> _rows = [];
    int[]? _view;
    int _sortColumn = -1;
    bool _sortDescending;
    CancellationTokenSource? _filterDelay;

    /// <param name="open">Double-click / Enter on a row: its detail tab (null: the cell's value viewer).</param>
    /// <param name="path">A fixed endpoint (a queue's bindings) instead of the spec's.</param>
    public BrokerTableViewModel(RabbitTableSpec spec, Func<RabbitRow, Task>? open = null, string? path = null)
    {
        Spec = spec;
        _open = open;
        Path = path;
        Columns = [.. spec.Columns.Select(c => new SqlGridColumn(c.Header, c.Unit, c.Format switch
        {
            RabbitFormat.Count or RabbitFormat.Rate => SqlKind.Number,
            RabbitFormat.Bool => SqlKind.Bool,
            _ => SqlKind.Text, // JSON values get their badge per value (an empty one shows blank)
        }))];
    }

    public RabbitTableSpec Spec { get; }
    public string Title => Spec.Title;
    public string? Path { get; set; }
    public IReadOnlyList<SqlGridColumn> Columns { get; }
    public int RowCount => _view?.Length ?? _rows.Count;
    public bool IsReadOnly => true;
    public int SortColumn => _sortColumn;
    public bool SortDescending => _sortDescending;
    public event Action<bool>? Changed;

    /// <summary>A filter, page or sort change: the owner refreshes the list now.</summary>
    public event Action? RefreshRequested;

    /// <summary>The grid's selected rows (first, last) — set by the view that shows the grid.</summary>
    public Func<(int First, int Last)>? Selection { get; set; }

    public List<BrokerAction> Actions { get; } = [];
    public bool HasActions => Actions.Count > 0;

    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial bool UseRegex { get; set; }
    [ObservableProperty] public partial int Page { get; set; } = 1;
    [ObservableProperty] public partial int PageCount { get; private set; } = 1;
    [ObservableProperty] public partial int PageSize { get; set; } = 100;
    [ObservableProperty] public partial string Summary { get; private set; } = "";
    [ObservableProperty] public partial bool IsLoaded { get; private set; }
    public bool IsPaged => Spec.Paged;
    public static IReadOnlyList<int> PageSizes { get; } = [50, 100, 250, 500];

    /// <summary>Rows of the last refresh (view order not applied).</summary>
    public IReadOnlyList<RabbitRow> Rows => _rows;

    public object? Value(int row, int column) => RowAt(row).Values[column];
    public object?[] Row(int row) => RowAt(row).Values;
    public RabbitRow RowAt(int row) => _rows[_view is { } v ? v[row] : row];
    public SqlCellState State(int row, int column) => SqlCellState.Normal;
    public void SetValue(int row, int column, object? value) { }

    public void Open(int row, int column)
    {
        if (row < 0 || row >= RowCount) return;
        if (_open is not null) { _ = _open(RowAt(row)); return; }
        Ui.Show(new CellViewerViewModel($"{Columns[column].Name} · {RowAt(row).KeyParts[^1]}", Columns[column], Value(row, column), null, null));
    }

    /// <summary>The selected rows in view order (none when nothing is selected).</summary>
    public IReadOnlyList<RabbitRow> SelectedRows()
    {
        if (Selection?.Invoke() is not ({ } first and >= 0, var last) || RowCount == 0) return [];
        return [.. Enumerable.Range(first, Math.Min(last, RowCount - 1) - first + 1).Select(RowAt)];
    }

    public RabbitRow? SelectedRow => SelectedRows() is [var one, ..] ? one : null;

    // ---- Refresh ----

    /// <summary>Reads the list (the HTTP call and the projection run on the pool) and applies it on the UI thread.</summary>
    public async Task RefreshAsync(RabbitApi api, string? vhost, CancellationToken ct)
    {
        var query = Spec.Paged
            ? new RabbitListQuery(Filter.Trim() is { Length: > 0 } f ? f : null, UseRegex, Page, PageSize, _sortColumn >= 0 ? Spec.Columns[_sortColumn].SortPath : null, _sortDescending)
            : new RabbitListQuery();
        var rows = await api.ListAsync(Spec, vhost, query, ct, Path);
        Apply(rows);
    }

    /// <summary>Rows read elsewhere (a queue's consumers come with the queue): diffed in as a refresh.</summary>
    // NOTE: the grid keeps its selection by row index, so a refresh that reorders the page (sorted by a changing rate) moves the
    // selection to another row. Keeping it by key needs a "select row" call on SqlGrid.
    public void Apply(RabbitRows page)
    {
        var t0 = Perf.Now;
        var same = page.Rows.Count == _rows.Count;
        for (var i = 0; same && i < _rows.Count; i++)
            same = _rows[i].Key == page.Rows[i].Key && _rows[i].Values.AsSpan().SequenceEqual(page.Rows[i].Values);
        PageCount = page.PageCount;
        if (Spec.Paged && Page > page.PageCount) Page = page.PageCount;
        IsLoaded = true;
        if (!same)
        {
            _rows = [.. page.Rows];
            BuildView();
            Changed?.Invoke(false);
        }
        Summary = Spec.Paged
            ? page.Filtered == 0 ? "None" : $"{(page.Page - 1) * PageSize + 1:N0}–{(page.Page - 1) * PageSize + page.Rows.Count:N0} of {page.Filtered:N0}{(page.Filtered != page.Total ? $" (filtered from {page.Total:N0})" : "")}"
            : RowCount == _rows.Count ? $"{_rows.Count:N0}" : $"{RowCount:N0} of {_rows.Count:N0}";
        if (_rows.Count > 200) Perf.Log($"broker list apply: {Spec.Title} ({_rows.Count}, {(same ? "unchanged" : "changed")})", t0);
    }

    /// <summary>Client-side filter and sort of unpaged lists (a few hundred rows at most: users, policies, nodes).</summary>
    void BuildView()
    {
        if (Spec.Paged) { _view = null; return; }
        var f = Filter.Trim();
        IEnumerable<int> idx = Enumerable.Range(0, _rows.Count);
        if (f.Length > 0)
        {
            Regex? re = null;
            if (UseRegex) try { re = new Regex(f, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)); } catch (ArgumentException) { }
            idx = idx.Where(i => _rows[i].Values.Any(v => v is string s && (re?.IsMatch(s) ?? s.Contains(f, StringComparison.OrdinalIgnoreCase))));
        }
        if (_sortColumn >= 0)
        {
            var (c, kind) = (_sortColumn, Columns[_sortColumn].Kind);
            idx = _sortDescending ? idx.OrderByDescending(i => _rows[i].Values[c], Comparer(kind)) : idx.OrderBy(i => _rows[i].Values[c], Comparer(kind));
        }
        _view = f.Length == 0 && _sortColumn < 0 ? null : [.. idx];
    }

    static IComparer<object?> Comparer(SqlKind kind) => Comparer<object?>.Create((a, b) => SqlTypes.Compare(a, b, kind));

    public void Sort(int column)
    {
        if (Spec.Columns[column].SortPath is null && Spec.Paged) return; // computed: the server can't sort it
        (_sortColumn, _sortDescending) = _sortColumn != column ? (column, false) : !_sortDescending ? (column, true) : (-1, false);
        if (Spec.Paged) RefreshRequested?.Invoke();
        else
        {
            BuildView();
            Changed?.Invoke(false);
        }
    }

    partial void OnFilterChanged(string value) => FilterChanged();
    partial void OnUseRegexChanged(bool value) => FilterChanged();
    partial void OnPageSizeChanged(int value) => RefreshRequested?.Invoke();

    void FilterChanged()
    {
        _filterDelay?.Cancel();
        var cts = _filterDelay = new CancellationTokenSource();
        _ = Task.Delay(250, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            Ui.Post(() =>
            {
                if (Spec.Paged)
                {
                    Page = 1;
                    RefreshRequested?.Invoke();
                }
                else
                {
                    BuildView();
                    Changed?.Invoke(false);
                    Summary = RowCount == _rows.Count ? $"{_rows.Count:N0}" : $"{RowCount:N0} of {_rows.Count:N0}";
                }
            });
        }, TaskScheduler.Default);
    }

    [RelayCommand]
    void NextPage()
    {
        if (Page >= PageCount) return;
        Page++;
        RefreshRequested?.Invoke();
    }

    [RelayCommand]
    void PreviousPage()
    {
        if (Page <= 1) return;
        Page--;
        RefreshRequested?.Invoke();
    }

    public string PageText => string.Create(CultureInfo.CurrentCulture, $"Page {Page} of {PageCount}");
    partial void OnPageChanged(int value) => OnPropertyChanged(nameof(PageText));
    partial void OnPageCountChanged(int value) => OnPropertyChanged(nameof(PageText));
}
