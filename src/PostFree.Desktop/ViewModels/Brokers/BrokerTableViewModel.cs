using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;
using PostFree.Core.Sql;

namespace PostFree.Desktop.ViewModels;

/// <summary>A toolbar button or menu item of a broker list: acts on the selected rows (or on none: Add…); <see cref="Gesture"/>: its key in the list.</summary>
public sealed record BrokerAction(string Title, string Icon, ICommand Command, bool Danger = false, string? Gesture = null);

/// <summary>
/// A list of the management UI drawn by the results grid (<see cref="ISqlGridSource"/>: only the rows in view are painted, so a
/// page of 500 queues costs what fits the screen). Paged lists (queues, exchanges, connections, channels) filter, sort and page on
/// the server; the others filter and sort here. A refresh diffs by key: when nothing changed, nothing repaints. Cells get cues
/// worked out once per changed page: state dots, depth bars against the page's deepest row, a warning on a queue nobody consumes,
/// trend sparklines.
/// </summary>
public sealed partial class BrokerTableViewModel : ObservableObject, ISqlGridSource
{
    readonly Func<RabbitRow, Task>? _open;
    List<RabbitRow> _rows = [];
    SqlCellCue[]? _cues;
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
        Columns = [.. spec.Columns.Select(c => new SqlGridColumn(c.Header, c.Path == TrendPath ? "last 10 minutes" : c.Unit, c.Format switch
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

    /// <summary>Right-click on rows: these (else the toolbar's <see cref="Actions"/>), then Copy name.</summary>
    public List<BrokerAction> Menu { get; } = [];

    /// <summary>Bulk actions on every row the filter matches (all pages): in the toolbar while a filter is typed.</summary>
    public List<BrokerAction> FilterActions { get; } = [];
    public bool HasFilterActions => FilterActions.Count > 0 && Filter.Trim().Length > 0;

    public IReadOnlyList<SqlGridMenuItem> MenuItems =>
        [.. (Menu.Count > 0 ? Menu : Actions).Select(a => new SqlGridMenuItem(a.Title, a.Icon, a.Command, a.Gesture, a.Danger)), new("Copy name", "Copy", CopyNameCommand)];

    /// <summary>The list's key actions (Delete, F2…) by gesture.</summary>
    public BrokerAction? ActionFor(string gesture) => Menu.Concat(Actions).FirstOrDefault(a => a.Gesture == gesture);

    [RelayCommand]
    Task CopyName() => SelectedRows() is { Count: > 0 } rows ? Ui.CopyTextAsync(string.Join('\n', rows.Select(r => r.KeyParts[^1]))) : Task.CompletedTask;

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

    public object? Value(int row, int column) => RowAt(row).Values[column] is var v && v is RabbitTrend ? "" : v; // drawn as its cue
    public object?[] Row(int row) => RowAt(row).Values;
    public RabbitRow RowAt(int row) => _rows[Index(row)];
    int Index(int row) => _view is { } v ? v[row] : row;
    public SqlCellCue Cue(int row, int column) => _cues is { } c && _cueSlots[column] is >= 0 and var slot ? c[Index(row) * (c.Length / _rows.Count) + slot] : default;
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
        var withTrends = Spec.Query is not null && DateTime.UtcNow >= _trendsDue;
        var rows = await api.ListAsync(withTrends ? Spec : Spec with { Query = null }, vhost, query, ct, Path);
        if (Spec.Query is not null) KeepTrends(rows.Rows, withTrends);
        Apply(rows);
    }

    /// <summary>
    /// Trend samples cost the broker as much as the rest of the page (a 500-queue page: 134 → 270 ms), and it keeps one a minute:
    /// they are read once a minute and reused by key in between; a row without one yet (another page, a new queue) has them read next time.
    /// </summary>
    void KeepTrends(IReadOnlyList<RabbitRow> rows, bool read)
    {
        var col = Array.FindIndex(Spec.Columns, c => c.Path == TrendPath);
        if (col < 0) return;
        if (read)
        {
            _trends.Clear();
            foreach (var r in rows) _trends[r.Key] = r.Values[col] as RabbitTrend; // none (stats off): remembered too
            _trendsDue = DateTime.UtcNow + TrendsEvery;
            return;
        }
        foreach (var r in rows)
            if (_trends.TryGetValue(r.Key, out var t)) r.Values[col] = (object?)t ?? "";
            else _trendsDue = DateTime.MinValue;
    }

    static readonly TimeSpan TrendsEvery = TimeSpan.FromSeconds(60);
    readonly Dictionary<string, RabbitTrend?> _trends = new(StringComparer.Ordinal);
    DateTime _trendsDue;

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
            (_cues, _cueSlots) = Cues(Spec, _rows);
            BuildView();
            Changed?.Invoke(false);
        }
        Summary = Spec.Paged
            ? page.Filtered == 0 ? "None" : $"{(page.Page - 1) * PageSize + 1:N0}–{(page.Page - 1) * PageSize + page.Rows.Count:N0} of {page.Filtered:N0}{(page.Filtered != page.Total ? $" (filtered from {page.Total:N0})" : "")}"
            : RowCount == _rows.Count ? $"{_rows.Count:N0}" : $"{RowCount:N0} of {_rows.Count:N0}";
        if (_rows.Count > 200) Perf.Log($"broker list apply: {Spec.Title} ({_rows.Count}, {(same ? "unchanged" : "changed")})", t0);
    }

    const string TrendPath = "messages_details.samples";
    static readonly HashSet<string> Depths = new(StringComparer.Ordinal) { "messages", "messages_ready", "messages_unacknowledged" };

    /// <summary>
    /// The cells' cues, row by row (null when there are none): a dot coloured by state, a bar for a queue's depth against the
    /// deepest of the page, a warning on the consumer count of a queue that holds ready messages nobody reads, the trend line, an alarm.
    /// </summary>
    enum CueKind : byte { None, State, Running, Depth, Consumers, Trend, Alarm }

    /// <summary>Which cue a column can carry, decided once per spec: most columns carry none and are never visited.</summary>
    static CueKind KindOf(RabbitColumn c) => c.Path switch
    {
        "state" or "status" => CueKind.State,
        "running" => CueKind.Running,
        TrendPath => CueKind.Trend,
        "consumers" => CueKind.Consumers,
        _ when Depths.Contains(c.Path) => CueKind.Depth,
        _ when c.Compute is not null && c.Header is "Memory" or "Disk free" => CueKind.Alarm, // node usage: "ALARM …"
        _ => CueKind.None,
    };

    /// <summary>Per column: its slot in a row's cues (-1: none); set with <see cref="_cues"/>.</summary>
    int[] _cueSlots = [];

    static (SqlCellCue[]? Cues, int[] Slots) Cues(RabbitTableSpec spec, List<RabbitRow> rows)
    {
        var cols = spec.Columns;
        var slots = new int[cols.Length];
        List<int> cued = [];
        for (var c = 0; c < cols.Length; c++)
        {
            slots[c] = KindOf(cols[c]) == CueKind.None ? -1 : cued.Count;
            if (slots[c] >= 0) cued.Add(c);
        }
        if (cued.Count == 0 || rows.Count == 0) return (null, slots);
        int Col(string path) => Array.FindIndex(cols, c => c.Path == path);
        var (ready, type) = (Col("messages_ready"), Col("type"));
        var cues = new SqlCellCue[rows.Count * cued.Count];
        var any = false;
        foreach (var c in cued)
        {
            var kind = KindOf(cols[c]);
            long max = 0;
            if (kind == CueKind.Depth) foreach (var r in rows) if (r.Values[c] is long n) max = Math.Max(max, n);
            for (var i = 0; i < rows.Count; i++)
            {
                var values = rows[i].Values;
                SqlCellCue cue = (kind, values[c]) switch
                {
                    (CueKind.State, string state) when StateTone(state) is var t and not SqlTone.None => new(t, Dot: true),
                    (CueKind.Running, false) => new(SqlTone.Danger, Dot: true),
                    (CueKind.Depth, long n) when n > 0 && max > 0 => new(Bar: (double)n / max),
                    (CueKind.Consumers, 0L) when ready >= 0 && values[ready] is long m && m > 0 && !(type >= 0 && values[type] is "stream") => new(SqlTone.Warning),
                    (CueKind.Trend, RabbitTrend trend) => new(Trend: trend.Values),
                    (CueKind.Alarm, string text) when text.StartsWith("ALARM ", StringComparison.Ordinal) => new(SqlTone.Danger),
                    _ => default,
                };
                if (cue == default) continue;
                cues[i * cued.Count + slots[c]] = cue;
                any = true;
            }
        }
        return (any ? cues : null, slots);
    }

    /// <summary>The colour of a queue, connection, channel, shovel, link or feature flag state.</summary>
    public static SqlTone StateTone(string state) => state switch
    {
        "running" or "enabled" or "ok" => SqlTone.Good,
        "flow" or "starting" or "blocking" or "state_changing" => SqlTone.Warning,
        "blocked" or "crashed" or "down" or "stopped" or "minority" or "terminated" or "error" or "failed" => SqlTone.Danger,
        "idle" or "closing" or "closed" or "disabled" => SqlTone.Muted,
        _ => SqlTone.None,
    };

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

    /// <summary>Sorts by the column with that header (a health item's "show me"); the next refresh reads it.</summary>
    public void SortBy(string header, bool descending)
    {
        var column = Array.FindIndex(Spec.Columns, c => c.Header == header);
        if (column < 0 || Spec.Columns[column].SortPath is null && Spec.Paged) return;
        (_sortColumn, _sortDescending, Page) = (column, descending, 1);
        if (!Spec.Paged) BuildView();
        Changed?.Invoke(false);
    }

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

    partial void OnFilterChanged(string value)
    {
        OnPropertyChanged(nameof(HasFilterActions));
        FilterChanged();
    }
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
