using System.Data.Common;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Sql;
using DbColumn = PostFree.Core.Sql.DbColumn;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// A table's (or view's) rows, a page at a time, with a WHERE filter and an ORDER BY (header click). With a primary key it edits:
/// changed cells, new rows and deleted rows stay pending (highlighted) until Save, which shows the generated SQL and runs it in one
/// transaction; Discard drops them. Large values come capped like the query grid's; "Load full value" reads one by its key.
/// </summary>
public sealed partial class TableDataTabViewModel : DbTabViewModel, ISqlGridSource
{
    public const int PageSizeDefault = 200;

    List<object?[]> _rows = [];
    readonly Dictionary<object?[], Dictionary<int, object?>> _edits = new(ReferenceEqualityComparer.Instance);
    readonly HashSet<object?[]> _deleted = new(ReferenceEqualityComparer.Instance);
    readonly List<object?[]> _inserted = [];
    readonly Dictionary<object?[], Dictionary<int, object?>> _insertedValues = new(ReferenceEqualityComparer.Instance);
    IReadOnlyList<DbColumn> _tableColumns = [];

    public TableDataTabViewModel(WorkspaceViewModel owner, DbConnectionModel? connection, string? database, DbObject table) : base(owner, connection, database)
    {
        Table = table;
        Title = table.Name;
        if (connection is not null) _ = LoadAsync(); // a restored tab loads when its connection is read
    }

    protected override void OnConnectionRestored() => _ = LoadAsync();

    public override string Icon => "TableSimple";
    public DbObject Table { get; }
    public NetworkJob Job { get; } = new();

    public IReadOnlyList<SqlGridColumn> Columns { get; private set; } = [];
    public int RowCount => _rows.Count + _inserted.Count;
    public int SortColumn { get; private set; } = -1;
    public bool SortDescending { get; private set; }
    public event Action<bool>? Changed;

    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial int PageSize { get; set; } = AppSettings.Current?.Preferences.Sql.DataEditorPageSize ?? PageSizeDefault;
    [ObservableProperty] public partial long Offset { get; private set; }
    [ObservableProperty] public partial bool HasNext { get; private set; }
    [ObservableProperty] public partial string PageText { get; private set; } = "";
    /// <summary>Why rows can't be edited, or null.</summary>
    [ObservableProperty] public partial string? ReadOnlyReason { get; private set; } = "Loading…";
    [ObservableProperty] public partial string PendingText { get; private set; } = "";
    [ObservableProperty] public partial bool HasPending { get; private set; }

    public (ISqlEngine Engine, string Table)? SqlOrigin => (Engine, Engine.Qualified(Table));

    /// <summary>Adds the cell's value to the WHERE box and reads the rows again.</summary>
    public Action<int, int>? FilterByCell => (row, column) =>
    {
        var (name, value) = (Engine.Quote(Columns[column].Name), Value(row, column));
        if (value is SqlTruncated) return;
        var condition = value is null ? $"{name} IS NULL" : $"{name} = {SqlValues.Literal(value, SqlTypes.KindOf(value, Columns[column].Kind), Connection?.Engine == DbEngine.Postgres)}";
        Filter = string.IsNullOrWhiteSpace(Filter) ? condition : $"({Filter}) AND {condition}";
        ApplyFilterCommand.Execute(null);
    };

    public bool IsReadOnly => ReadOnlyReason is not null;
    public bool CanEdit => ReadOnlyReason is null;
    public bool HasPrevious => Offset > 0;

    // ---- Grid ----

    public object?[] Row(int row) => row < _rows.Count ? Current(_rows[row]) : Current(_inserted[row - _rows.Count]);

    /// <summary>A row with its pending values applied.</summary>
    object?[] Current(object?[] original)
    {
        var edits = _edits.GetValueOrDefault(original) ?? _insertedValues.GetValueOrDefault(original);
        if (edits is null) return original;
        var copy = (object?[])original.Clone();
        foreach (var (c, v) in edits) copy[c] = v;
        return copy;
    }

    public object? Value(int row, int column)
    {
        var original = row < _rows.Count ? _rows[row] : _inserted[row - _rows.Count];
        var edits = _edits.GetValueOrDefault(original) ?? _insertedValues.GetValueOrDefault(original);
        return edits is not null && edits.TryGetValue(column, out var v) ? v : original[column];
    }

    public SqlCellState State(int row, int column)
    {
        if (row >= _rows.Count) return SqlCellState.Inserted;
        var original = _rows[row];
        if (_deleted.Contains(original)) return SqlCellState.Deleted;
        return _edits.TryGetValue(original, out var e) && e.ContainsKey(column) ? SqlCellState.Edited : SqlCellState.Normal;
    }

    public void Sort(int column)
    {
        if (SortColumn == column && !SortDescending) SortDescending = true;
        else if (SortColumn == column) (SortColumn, SortDescending) = (-1, false);
        else (SortColumn, SortDescending) = (column, false);
        Offset = 0;
        _ = LoadAsync();
    }

    /// <summary>A cell's new value (inline edit, the viewer, Set NULL). JSON must parse; unchanged values clear the edit.</summary>
    public void SetValue(int row, int column, object? value)
    {
        if (!CanEdit || row < 0 || row >= RowCount) return;
        var col = Columns[column];
        // A JSON column must get JSON; so must a text column holding JSON (SQLite) when the new text starts like JSON.
        var json = col.Kind == SqlKind.Json || SqlTypes.KindOf(Value(row, column), col.Kind) == SqlKind.Json && value is string t && t.TrimStart() is ['{' or '[', ..];
        if (value is string s && json && SqlTypes.PrettyJson(s) is null)
        {
            _ = Ui.AlertAsync("Not valid JSON", $"The value for {col.Name} is not valid JSON, so it was not applied.");
            return;
        }
        if (row >= _rows.Count)
        {
            var inserted = _inserted[row - _rows.Count];
            (_insertedValues.TryGetValue(inserted, out var iv) ? iv : _insertedValues[inserted] = [])[column] = value;
        }
        else
        {
            var original = _rows[row];
            var edits = _edits.TryGetValue(original, out var e) ? e : _edits[original] = [];
            var kind = SqlTypes.KindOf(original[column], col.Kind);
            if (SqlTypes.Text(original[column], kind) == SqlTypes.Text(value, kind) && (original[column] is null) == (value is null)) edits.Remove(column);
            else edits[column] = value;
            if (edits.Count == 0) _edits.Remove(original);
        }
        Pending();
    }

    public void Open(int row, int column)
    {
        if (row < 0 || row >= RowCount) return;
        var col = Columns[column];
        var original = row < _rows.Count ? _rows[row] : null;
        Func<object?, Task>? apply = CanEdit && !(original is not null && _deleted.Contains(original)) ? v => { SetValue(row, column, v); return Task.CompletedTask; } : null;
        Func<Task<object?>>? full = original is not null && _tableColumns.Any(c => c.PrimaryKey)
            ? () => WithSessionAsync((e, c, ct) => SqlRun.ReadValueAsync(c, SqlEdits.ValueSql(e, Table, _tableColumns, column, original), ct), CancellationToken.None)
            : null;
        Ui.Show(new CellViewerViewModel($"{Table.Name}.{col.Name} · row {row + 1}", col, Value(row, column), apply, full));
    }

    // ---- Load ----

    [RelayCommand]
    public Task Refresh() => LoadAsync();

    [RelayCommand]
    Task ApplyFilter()
    {
        Offset = 0;
        return LoadAsync();
    }

    [RelayCommand]
    Task NextPage()
    {
        if (!HasNext) return Task.CompletedTask;
        Offset += PageSize;
        return LoadAsync();
    }

    [RelayCommand]
    Task PreviousPage()
    {
        if (Offset == 0) return Task.CompletedTask;
        Offset = Math.Max(0, Offset - PageSize);
        return LoadAsync();
    }

    async Task LoadAsync()
    {
        if (HasPending && !await Ui.ConfirmAsync("Discard changes", "Loading other rows drops the pending changes. Continue?", "Discard", danger: true)) return;
        await Job.RunAsync(async ct =>
        {
            var (filter, order, page, offset) = (Filter, SortColumn, PageSize, Offset);
            var desc = SortDescending;
            var (columns, rows) = await WithSessionAsync(async (engine, c, token) =>
            {
                var cols = await engine.ColumnsAsync(c, Table, token).ConfigureAwait(false);
                var orderBy = order >= 0 && order < cols.Count ? engine.Quote(cols[order].Name) + (desc ? " DESC" : "") : null;
                List<object?[]> read = [];
                await using var run = new SqlRun(c, engine, [SqlEdits.PageSql(engine, Table, cols, filter, orderBy, page + 1, offset)]);
                string? error = null;
                await run.ContinueAsync(page + 1, e =>
                {
                    if (e is SqlRowsRead r) read.AddRange(r.Rows);
                    else if (e is SqlMessage { Kind: SqlMessageKind.Error } m) error = m.Text;
                }, token).ConfigureAwait(false);
                return error is not null ? throw new InvalidOperationException(error) : (cols, read);
            }, ct);
            _tableColumns = columns;
            Columns = [.. columns.Select(c => new SqlGridColumn(c.Name, c.Type + (c.PrimaryKey ? " · key" : ""), SqlTypes.KindOf(c.Type)))];
            HasNext = rows.Count > page;
            _rows = HasNext ? rows.GetRange(0, page) : rows;
            ClearPending();
            ReadOnlyReason = SqlEdits.ReadOnlyReason(Table, columns, Connection?.ReadOnly == true);
            OnPropertyChanged(nameof(IsReadOnly));
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(HasPrevious));
            PageText = _rows.Count == 0 ? "No rows" : $"Rows {(offset + 1).ToString("N0", CultureInfo.CurrentCulture)}–{(offset + _rows.Count).ToString("N0", CultureInfo.CurrentCulture)}";
            Changed?.Invoke(true);
        });
    }

    // ---- Edits ----

    [RelayCommand]
    void AddRow()
    {
        if (!CanEdit) return;
        _inserted.Add(new object?[Columns.Count]);
        Pending();
    }

    /// <summary>Marks rows deleted (a new row is just dropped); again: undeleted.</summary>
    public void ToggleDelete(int first, int last)
    {
        if (!CanEdit) return;
        for (var r = last; r >= first; r--)
        {
            if (r >= RowCount) continue;
            if (r >= _rows.Count)
            {
                var inserted = _inserted[r - _rows.Count];
                _inserted.Remove(inserted);
                _insertedValues.Remove(inserted);
            }
            else if (!_deleted.Remove(_rows[r])) _deleted.Add(_rows[r]);
        }
        Pending();
    }

    public bool IsDeleted(int row) => row < _rows.Count && _deleted.Contains(_rows[row]);

    void Pending()
    {
        var edited = _edits.Count;
        HasPending = edited + _deleted.Count + _inserted.Count > 0;
        IsDirty = HasPending;
        List<string> parts = [];
        if (edited > 0) parts.Add($"{edited} changed");
        if (_inserted.Count > 0) parts.Add($"{_inserted.Count} new");
        if (_deleted.Count > 0) parts.Add($"{_deleted.Count} deleted");
        PendingText = parts.Count == 0 ? "" : string.Join(" · ", parts) + " (not saved)";
        Changed?.Invoke(false);
    }

    void ClearPending()
    {
        _edits.Clear();
        _deleted.Clear();
        _inserted.Clear();
        _insertedValues.Clear();
        Pending();
    }

    [RelayCommand]
    void DiscardChanges() => ClearPending();

    /// <summary>The SQL the pending changes make, in run order (updates, inserts, deletes).</summary>
    public List<SqlStatement> PendingStatements()
    {
        List<SqlEdit> edits = [];
        foreach (var (row, values) in _edits) if (!_deleted.Contains(row)) edits.Add(new(SqlEditKind.Update, row, Values(values)));
        foreach (var row in _inserted) edits.Add(new(SqlEditKind.Insert, null, Values(_insertedValues.GetValueOrDefault(row) ?? [])));
        foreach (var row in _deleted) edits.Add(new(SqlEditKind.Delete, row, new Dictionary<int, object?>()));
        return SqlEdits.Build(Engine, Table, _tableColumns, edits);

        // Text typed into a binary column of PostgreSQL in \x form becomes bytes; a loaded file's bytes stay bytes.
        Dictionary<int, object?> Values(Dictionary<int, object?> values) => values.ToDictionary(v => v.Key,
            v => Columns[v.Key].Kind == SqlKind.Binary && v.Value is string s && SqlTypes.Bytes(s) is { } b ? b : v.Value is SqlTruncated ? throw new InvalidOperationException("Load the full value before editing it.") : v.Value);
    }

    protected override void SaveCore() => _ = SaveAsync();

    async Task SaveAsync()
    {
        if (!HasPending) return;
        List<SqlStatement> statements;
        try { statements = PendingStatements(); }
        catch (InvalidOperationException ex)
        {
            IsDirty = true;
            _ = Ui.AlertAsync("Can't save", ex.Message);
            return;
        }
        var preview = new StringBuilder();
        foreach (var s in statements.Take(30)) preview.Append(Shorten(s.Preview)).Append(";\n");
        if (statements.Count > 30) preview.Append($"… and {statements.Count - 30} more\n");
        if (!await Ui.ConfirmAsync("Save changes", $"Run these {statements.Count} statement{(statements.Count == 1 ? "" : "s")} on {TargetName} in one transaction?\n\n{preview}", "Save"))
        {
            IsDirty = true;
            return;
        }
        await Job.RunAsync(async ct =>
        {
            await WithSessionAsync(async (_, c, token) =>
            {
                await SqlEdits.ApplyAsync(c, statements, token).ConfigureAwait(false);
                return true;
            }, ct);
            ClearPending();
        });
        if (Job.Error is null) await LoadAsync();
        else IsDirty = true;
    }

    static string Shorten(string sql) => sql.Length <= 400 ? sql : sql[..400] + "…";

    [RelayCommand]
    void OpenAsQuery()
    {
        var sql = SqlEdits.PageSql(Engine, Table, _tableColumns, Filter, null, PageSize, Offset);
        Owner.OpenSqlQuery(Connection, Database, null).Sql = sql + ";";
    }

    [RelayCommand] Task ExportCsv() => SqlGridCopy.ExportAsync(this, Table.Name, json: false);
    [RelayCommand] Task ExportJson() => SqlGridCopy.ExportAsync(this, Table.Name, json: true);
}
