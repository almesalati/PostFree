using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Sql;

namespace PostFree.Desktop.ViewModels;

public enum SqlCellState { Normal, Edited, Inserted, Deleted }

/// <summary>A status colour for a cell's text (and its dot): good, warning, danger, or muted.</summary>
public enum SqlTone { None, Good, Warning, Danger, Muted }

/// <summary>
/// What a cell shows beyond its value (read-only sources such as the broker lists): a <see cref="Tone"/> (with a status dot when
/// <see cref="Dot"/>), a data bar of <see cref="Bar"/> (0–1) of the cell's width behind the value, a sparkline of <see cref="Trend"/>.
/// </summary>
public readonly record struct SqlCellCue(SqlTone Tone = SqlTone.None, bool Dot = false, double Bar = 0, IReadOnlyList<double>? Trend = null);

/// <summary>A context-menu item the source adds above the grid's own (copy, view): it acts on the selected rows.</summary>
public sealed record SqlGridMenuItem(string Header, string Icon, System.Windows.Input.ICommand Command, string? Gesture = null, bool Danger = false);

/// <summary>
/// A grid column: name, the database's type name, and the <see cref="SqlKind"/> that decides how its cells look (an <c>id</c> /
/// <c>…_id</c> column with no type of its own, or BLOB, holds GUIDs: <see cref="SqlTypes.KindOf(string?, string)"/>).
/// </summary>
public sealed record SqlGridColumn(string Name, string Type, SqlKind Kind)
{
    public SqlKind Kind { get; init; } = Kind is SqlKind.Text or SqlKind.Binary && SqlTypes.KindOf(Type, Name) == SqlKind.Uuid ? SqlKind.Uuid : Kind;
}

/// <summary>
/// What the results grid draws: a table of values by (row, column) in view order, with per-cell edit state. The grid reads only
/// the cells in view; <see cref="Changed"/> makes it repaint (and re-measure when the columns changed).
/// </summary>
public interface ISqlGridSource
{
    IReadOnlyList<SqlGridColumn> Columns { get; }
    int RowCount { get; }
    object? Value(int row, int column);
    SqlCellState State(int row, int column);
    bool IsReadOnly { get; }
    int SortColumn { get; }
    bool SortDescending { get; }
    /// <summary>Header click: sort by the column (again: reverse; a third time: unsorted).</summary>
    void Sort(int column);
    /// <summary>The rows in view order (copy, export).</summary>
    object?[] Row(int row);
    /// <summary>Double-click / Enter / "View value": the value viewer (and editor, where editable).</summary>
    void Open(int row, int column);
    /// <summary>An inline edit committed (editable sources): text as typed, or null for NULL.</summary>
    void SetValue(int row, int column, object? value);
    event Action<bool>? Changed;
    /// <summary>The cell holds a capped value the source can read again whole ("Load full value" in the grid's menu).</summary>
    bool CanLoadFull(int row, int column) => false;
    /// <summary>Reads the cell's whole value off the UI thread and shows it in the grid; says why when it can't.</summary>
    Task LoadFullAsync(int row, int column) => Task.CompletedTask;
    /// <summary>The cell's tone, bar and trend (read once per cell until the next <see cref="Changed"/>).</summary>
    SqlCellCue Cue(int row, int column) => default;
    /// <summary>For copying rows as SQL: the engine, and the quoted name of the table they come from. Null: the rows aren't from a database.</summary>
    (ISqlEngine Engine, string Table)? SqlOrigin => null;
    /// <summary>Keeps the rows with this cell's value. Null: the source has no filter.</summary>
    Action<int, int>? FilterByCell => null;
    /// <summary>The source's own context-menu items for the selected rows (none: the grid's menu only).</summary>
    IReadOnlyList<SqlGridMenuItem> MenuItems => [];
}

public enum SqlCopyFormat { Tsv, TsvWithHeader, Csv, Json, Insert, InList }

/// <summary>Copy and export of a grid selection, shared by the result sets and the data editor.</summary>
public static class SqlGridCopy
{
    public static string[] Headers(ISqlGridSource s) => [.. s.Columns.Select(c => c.Name)];
    public static SqlKind[] Kinds(ISqlGridSource s) => [.. s.Columns.Select(c => c.Kind)];

    /// <summary>The rows in view order, taken on the UI thread (the source may change after).</summary>
    static List<object?[]> Rows(ISqlGridSource s, int first, int last)
    {
        var rows = new List<object?[]>(last - first + 1);
        for (var r = first; r <= last; r++) rows.Add(s.Row(r));
        return rows;
    }

    static int[] Cols(int first, int last) => [.. Enumerable.Range(first, last - first + 1)];

    /// <summary>One cell: its full text (binary as \x hex, a BLOB GUID as its GUID).</summary>
    public static string Cell(ISqlGridSource s, int row, int col) => s.Value(row, col) is var v ? SqlTypes.Text(v, SqlTypes.KindOf(v, s.Columns[col].Kind)) : "";

    /// <summary>
    /// Copies the selection to the clipboard: the rows are taken on the UI thread, the text is built on the pool, so copying a
    /// hundred thousand rows doesn't stall the UI.
    /// </summary>
    public static async Task CopyAsync(ISqlGridSource s, int r0, int r1, int c0, int c1, SqlCopyFormat format)
    {
        if (r0 == r1 && c0 == c1 && format == SqlCopyFormat.Tsv)
        {
            await Ui.CopyTextAsync(Cell(s, r0, c0));
            return;
        }
        var (headers, kinds, rows, cols) = (Headers(s), Kinds(s), Rows(s, r0, r1), Cols(c0, c1));
        var origin = s.SqlOrigin;
        var text = await Task.Run(() => format switch
        {
            SqlCopyFormat.Insert when origin is var (engine, table) => SqlValues.ToInsert(engine, table, headers, kinds, rows, cols),
            SqlCopyFormat.InList when origin is { } o => SqlValues.ToInList(o.Engine, kinds, rows, cols),
            SqlCopyFormat.Csv => SqlValues.ToCsv(headers, kinds, rows, cols),
            SqlCopyFormat.Json => SqlValues.ToJson(headers, kinds, rows, cols),
            _ => SqlValues.ToTsv(headers, rows, cols, format == SqlCopyFormat.TsvWithHeader, kinds),
        });
        await Ui.CopyTextAsync(text);
    }

    /// <summary>Exports every row as CSV or JSON to a file the user picks; streamed to the file on the pool.</summary>
    public static async Task ExportAsync(ISqlGridSource s, string suggestedName, bool json)
    {
        if (s.RowCount == 0) return;
        var path = await Ui.PickSaveFileAsync(json ? "Export as JSON" : "Export as CSV", suggestedName + (json ? ".json" : ".csv"),
            json ? "JSON (*.json)|*.json" : "CSV (*.csv)|*.csv");
        if (path is null) return;
        var (headers, kinds, rows) = (Headers(s), Kinds(s), Rows(s, 0, s.RowCount - 1));
        try
        {
            await Task.Run(() =>
            {
                using var file = File.Create(path);
                if (json) SqlValues.WriteJson(file, headers, kinds, rows);
                else
                {
                    using var w = new StreamWriter(file, new UTF8Encoding(false));
                    SqlValues.WriteCsv(w, headers, kinds, rows);
                }
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _ = Ui.AlertAsync("Export", ex.Message); }
    }
}

/// <summary>
/// One result set of a query tab. Rows stay in the set's list as read; sorting and the quick filter build a view (an index map) on
/// the pool, typed by column kind. Read-only.
/// </summary>
public sealed partial class SqlResultViewModel : ObservableObject, ISqlGridSource
{
    readonly SqlQueryTabViewModel _owner;
    int[]? _view;
    CancellationTokenSource? _viewWork;

    public SqlResultViewModel(SqlQueryTabViewModel owner, SqlResultSet set, int number)
    {
        _owner = owner;
        Set = set;
        Number = number;
        Columns = [.. set.Columns.Select(c => new SqlGridColumn(c.Name, c.Type, SqlTypes.KindOf(c.Type, c.Name)))];
    }

    public SqlResultSet Set { get; }
    public int Number { get; }
    public string Title => $"Result {Number}";
    public IReadOnlyList<SqlGridColumn> Columns { get; }
    public int RowCount => _view?.Length ?? Set.Rows.Count;
    public bool IsReadOnly => true;
    public int SortColumn { get; private set; } = -1;
    public bool SortDescending { get; private set; }
    public event Action<bool>? Changed;

    [ObservableProperty] public partial bool HasMore { get; private set; }
    [ObservableProperty] public partial string Summary { get; private set; } = "";
    [ObservableProperty] public partial string QuickFilter { get; set; } = "";

    public object? Value(int row, int column) => Row(row)[column];
    public object?[] Row(int row) => Set.Rows[_view is { } v ? v[row] : row];
    public SqlCellState State(int row, int column) => SqlCellState.Normal;
    public void SetValue(int row, int column, object? value) { }

    /// <summary>UI thread: rows read by the run.</summary>
    internal void AddRows(List<object?[]> rows, bool hasMore)
    {
        Set.Rows.AddRange(rows);
        HasMore = hasMore;
        Summary = $"{Set.Rows.Count.ToString("N0", CultureInfo.CurrentCulture)} row{(Set.Rows.Count == 1 ? "" : "s")}{(hasMore ? " (more available)" : "")}";
        if (SortColumn >= 0 || QuickFilter.Length > 0) RebuildView();
        else Changed?.Invoke(false);
    }

    public void Sort(int column)
    {
        if (SortColumn == column && !SortDescending) SortDescending = true;
        else if (SortColumn == column) (SortColumn, SortDescending) = (-1, false);
        else (SortColumn, SortDescending) = (column, false);
        RebuildView();
    }

    partial void OnQuickFilterChanged(string value) => RebuildView();

    /// <summary>Filter (any cell's text contains it) then a stable typed sort, on the pool; the latest request wins.</summary>
    void RebuildView()
    {
        _viewWork?.Cancel();
        var cts = _viewWork = new CancellationTokenSource();
        var (filter, sort, desc, kinds, rows) = (QuickFilter.Trim(), SortColumn, SortDescending, Columns.Select(c => c.Kind).ToArray(), Set.Rows.ToArray());
        if (filter.Length == 0 && sort < 0)
        {
            _view = null;
            Changed?.Invoke(false);
            return;
        }
        _ = Task.Run(() => SqlValues.View(rows, kinds, filter, sort, desc), cts.Token).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && !cts.IsCancellationRequested) Ui.Post(() =>
            {
                if (_viewWork != cts) return;
                _view = t.Result;
                Changed?.Invoke(false);
            });
        }, TaskScheduler.Default);
    }

    public void Open(int row, int column)
    {
        if (row < 0 || row >= RowCount) return;
        var col = Columns[column];
        var computed = Set.Columns[column].Source is null;
        Ui.Show(new CellViewerViewModel($"{col.Name} · row {row + 1}", col, Value(row, column), null,
            computed ? null : () => ReadFullAsync(row, column), computed ? SqlFullValues.ComputedReason : null));
    }

    // NOTE: PostgreSQL names a column's table by number only, so its INSERT says table_name; NameSourcesAsync has the name when that is worth a query.
    public (ISqlEngine Engine, string Table)? SqlOrigin => (_owner.Engine,
        Set.Columns.Select(c => c.Source?.Table).OfType<string>().Distinct().ToList() is [var table] ? _owner.Engine.Quote(table) : "table_name");

    public Action<int, int>? FilterByCell => (row, column) => QuickFilter = SqlGridCopy.Cell(this, row, column);

    SqlKeyedColumn[]? _keys;

    public bool CanLoadFull(int row, int column) => row >= 0 && row < RowCount && Value(row, column) is SqlTruncated;

    public async Task LoadFullAsync(int row, int column)
    {
        try { await ReadFullAsync(row, column); }
        catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException or IOException or TimeoutException)
        {
            _ = Ui.AlertAsync("Load full value", ex.Message);
        }
    }

    /// <summary>
    /// Reads a capped cell whole by its row's key (<see cref="SqlFullValues"/>) on the pool and keeps it in the result, so the grid,
    /// copy and export get it too. The key columns are found once per result set.
    /// </summary>
    // NOTE: the read runs on a connection of its own (the tab's session may hold a paused reader), so a row only visible inside the
    // tab's open transaction, or in a temporary table, can't be read again; using the session when no reader is paused is the upgrade.
    async Task<object?> ReadFullAsync(int row, int column)
    {
        if (Set.Columns[column].Source is null) throw new InvalidOperationException(SqlFullValues.ComputedReason);
        if (_owner.Connection is not { } connection) throw new InvalidOperationException("Pick a connection first.");
        var cells = Row(row);
        var shown = cells[column];
        if (shown is not SqlTruncated) return shown;
        var (engine, target, database, columns) = (SqlEngines.For(connection.Engine), _owner.Databases.Target(connection),
            connection.Engine == DbEngine.Postgres ? _owner.Database : null, Set.Columns);
        var full = await Task.Run(async () =>
        {
            var c = await engine.OpenAsync(target, database, CancellationToken.None).ConfigureAwait(false);
            await using var scope = c.ConfigureAwait(false);
            var keys = _keys ??= await SqlFullValues.ResolveAsync(engine, c, columns, CancellationToken.None).ConfigureAwait(false);
            return await SqlFullValues.ReadAsync(engine, c, keys[column], cells, shown, CancellationToken.None).ConfigureAwait(false);
        });
        cells[column] = full;
        Changed?.Invoke(false);
        return full;
    }

    [RelayCommand] Task FetchMore() => _owner.FetchMoreAsync(this);

    /// <summary>"Read the next 1,000 rows" (the connection's rows per fetch).</summary>
    public string FetchMoreTip => $"Read the next {_owner.RowsPerFetch.ToString("N0", CultureInfo.CurrentCulture)} rows";
    [RelayCommand] Task ExportCsv() => SqlGridCopy.ExportAsync(this, $"result-{Number}", json: false);
    [RelayCommand] Task ExportJson() => SqlGridCopy.ExportAsync(this, $"result-{Number}", json: true);
}

/// <summary>
/// The value viewer and editor of one cell, by kind: JSON as formatted text and a tree, XML highlighted, binary as size and type,
/// hex dump, image or text preview, arrays as a list, timestamps with zone in local time. Editable when <c>apply</c> is given
/// (the data editor): JSON is checked before it is applied; binary can be loaded from a file.
/// </summary>
public sealed partial class CellViewerViewModel : ObservableObject
{
    readonly Func<object?, Task>? _apply;
    readonly Func<Task<object?>>? _loadFull;
    byte[]? _bytes;

    /// <param name="cantLoadFull">Why a capped value can't be read whole (a computed column), shown instead of "Load full value".</param>
    public CellViewerViewModel(string title, SqlGridColumn column, object? value, Func<object?, Task>? apply, Func<Task<object?>>? loadFull, string? cantLoadFull = null)
    {
        Title = title;
        Column = column;
        _apply = apply;
        _loadFull = loadFull;
        _cantLoadFull = cantLoadFull;
        Show(value);
    }

    readonly string? _cantLoadFull;

    public string Title { get; }
    public SqlGridColumn Column { get; }
    public bool IsEditable => _apply is not null;
    public bool CanLoadFull => _loadFull is not null && IsTruncated;
    /// <summary>Why the capped value can't be loaded whole, or null.</summary>
    public string? FullValueNote => IsTruncated && _loadFull is null ? _cantLoadFull : null;

    [ObservableProperty] public partial object? Value { get; private set; }
    [ObservableProperty] public partial SqlKind Kind { get; private set; }
    [ObservableProperty] public partial string Text { get; set; } = "";
    [ObservableProperty] public partial string Syntax { get; private set; } = "";
    [ObservableProperty] public partial string Info { get; private set; } = "";
    [ObservableProperty] public partial string? Error { get; private set; }
    [ObservableProperty] public partial bool IsNull { get; private set; }
    [ObservableProperty] public partial bool IsTruncated { get; private set; }
    [ObservableProperty] public partial JsonTree? Tree { get; private set; }
    [ObservableProperty] public partial string HexDump { get; private set; } = "";
    [ObservableProperty] public partial byte[]? Image { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<string>? Items { get; private set; }

    public bool IsJson => Kind == SqlKind.Json;
    public bool IsBinary => Kind == SqlKind.Binary;
    public bool IsArray => Items is not null;
    /// <summary>The text editor shows (binary: only when it decodes as UTF-8 text).</summary>
    public bool HasText => !IsBinary || Text.Length > 0;

    void Show(object? value)
    {
        Value = value;
        IsNull = value is null;
        IsTruncated = value is SqlTruncated;
        Kind = SqlTypes.KindOf(value, Column.Kind);
        Error = null;
        Tree = null;
        Image = null;
        Items = null;
        HexDump = "";
        _bytes = null;
        Syntax = Kind switch { SqlKind.Json => "Json", SqlKind.Xml => "XML", _ => "" };
        var text = SqlTypes.Text(value, Kind);
        List<string> info = [Column.Type.Length > 0 ? Column.Type : Kind.ToString()];
        switch (Kind)
        {
            case SqlKind.Json:
                Text = SqlTypes.PrettyJson(text) ?? text;
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    Tree = new JsonTree(doc.RootElement.Clone());
                }
                catch (JsonException ex) { Error = IsTruncated ? null : "Not valid JSON: " + ex.Message; }
                break;
            case SqlKind.Binary:
                _bytes = SqlTypes.Bytes(value) ?? [];
                info.Add(SqlTypes.Describe(_bytes, value is SqlTruncated t ? t.Length : _bytes.Length));
                HexDump = SqlTypes.HexDump(_bytes);
                if (SqlTypes.IsImage(_bytes)) Image = _bytes;
                Text = SqlTypes.IsUtf8Text(_bytes) ? Encoding.UTF8.GetString(_bytes) : "";
                break;
            case SqlKind.Array when SqlTypes.ParseArray(text) is { } items:
                Items = [.. items.Select((v, i) => $"[{i + 1}]  {v ?? "NULL"}")];
                Text = text;
                info.Add($"{items.Count} items");
                break;
            case SqlKind.Hstore:
                Text = SqlTypes.HstoreLines(text);
                break;
            case SqlKind.TimestampTz when SqlTypes.LocalTime(text) is { } local:
                Text = text;
                info.Add(local);
                break;
            default:
                Text = text;
                break;
        }
        if (Kind is not SqlKind.Binary && value is not null) info.Add($"{text.Length.ToString("N0", CultureInfo.CurrentCulture)} characters");
        if (IsTruncated) info.Add($"only the first {SqlTypes.Size(SqlTypes.CellCap)} was read");
        if (IsNull) info.Add("NULL");
        Info = string.Join(" · ", info);
        OnPropertyChanged(nameof(IsJson));
        OnPropertyChanged(nameof(IsBinary));
        OnPropertyChanged(nameof(IsArray));
        OnPropertyChanged(nameof(HasText));
        OnPropertyChanged(nameof(CanLoadFull));
        OnPropertyChanged(nameof(FullValueNote));
    }

    [RelayCommand] Task Copy() => Ui.CopyTextAsync(IsBinary ? SqlTypes.Text(Value) : Text);
    [RelayCommand] Task CopyHex() => Ui.CopyTextAsync(_bytes is null ? "" : Convert.ToHexString(_bytes).ToLowerInvariant());
    [RelayCommand] Task CopyBase64() => Ui.CopyTextAsync(_bytes is null ? "" : Convert.ToBase64String(_bytes));

    [RelayCommand]
    void FormatJson()
    {
        if (SqlTypes.PrettyJson(Text) is { } pretty) { Text = pretty; Error = null; }
        else Error = "Not valid JSON.";
    }

    [RelayCommand]
    async Task SaveToFile()
    {
        if (await Ui.PickSaveFileAsync("Save value", $"{Column.Name}.{(_bytes is null ? Kind == SqlKind.Json ? "json" : "txt" : SqlTypes.Extension(_bytes))}") is not { } path) return;
        var (bytes, text) = (_bytes, Text);
        try { await Task.Run(() => { if (bytes is not null) File.WriteAllBytes(path, bytes); else File.WriteAllText(path, text); }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Error = ex.Message; }
    }

    [RelayCommand]
    async Task LoadFromFile()
    {
        if (!IsEditable || await Ui.PickOpenFileAsync("Load value from a file") is not { } path) return;
        try
        {
            var bytes = await Task.Run(() => File.ReadAllBytes(path));
            await ApplyValue(Column.Kind == SqlKind.Binary || !SqlTypes.IsUtf8Text(bytes) ? bytes : Encoding.UTF8.GetString(bytes));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Error = ex.Message; }
    }

    [RelayCommand] Task SetNull() => ApplyValue(null);

    /// <summary>The edited text becomes the cell's pending value (JSON must parse).</summary>
    [RelayCommand]
    Task Apply()
    {
        if (Kind == SqlKind.Json && SqlTypes.PrettyJson(Text) is null)
        {
            Error = "Not valid JSON: fix it before applying.";
            return Task.CompletedTask;
        }
        return ApplyValue(Kind == SqlKind.Binary ? Value : Text);
    }

    async Task ApplyValue(object? value)
    {
        if (_apply is null) return;
        await _apply(value);
        Show(value);
    }

    [RelayCommand]
    async Task LoadFull()
    {
        if (_loadFull is null) return;
        try { Show(await _loadFull()); }
        catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException or IOException or TimeoutException) { Error = ex.Message; }
    }
}
