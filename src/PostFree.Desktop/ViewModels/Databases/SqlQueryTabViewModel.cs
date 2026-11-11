using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Sql;

namespace PostFree.Desktop.ViewModels;

/// <summary>A message of a run: info (row counts and timing), a server notice or an error, with the statement it came from.</summary>
/// <param name="Index">The statement's index in the run, when the message is about one.</param>
/// <param name="CanRunAlone">Its result was cut because more statements followed: Run alone pages through all of it.</param>
public sealed record SqlMessageRow(SqlMessageKind Kind, string Text, string? Statement, int? Index = null, bool CanRunAlone = false)
{
    public bool IsError => Kind == SqlMessageKind.Error;
    public bool IsNotice => Kind == SqlMessageKind.Notice;
}

/// <summary>A row of the EXPLAIN tree: indent, the node, its numbers and how hot it is.</summary>
public sealed record PlanRow(PlanNode Node, int Depth)
{
    public double Indent => Depth * 16;
    public string Title => Node.Title;
    public string Details => string.Join("\n", Node.Details);
    public bool HasDetails => Node.Details.Count > 0;
    public string Cost => Node.TotalCost is { } c ? $"cost {Node.StartupCost?.ToString("0.##", CultureInfo.CurrentCulture) ?? "0"}..{c.ToString("0.##", CultureInfo.CurrentCulture)}" : "";
    public string Rows => Node.PlanRows is { } p
        ? Node.ActualRows is { } a ? $"rows {a.ToString("N0", CultureInfo.CurrentCulture)} of {p.ToString("N0", CultureInfo.CurrentCulture)} est.{(IsMisestimated ? " ⚠" : "")}" : $"rows {p.ToString("N0", CultureInfo.CurrentCulture)} est."
        : "";
    public string Time => Node.ActualTotalMs is null ? "" : $"{ExplainPlan.Ms(Node.ExclusiveMs)} self" + (Node.Loops is > 1 and var l ? $" · {l:0} loops" : "");
    /// <summary>0–1: the node's share of the plan's time (ANALYZE) or cost.</summary>
    public double Heat => Node.Heat;
    public bool IsHot => Node.Heat >= 0.3;
    /// <summary>Estimated and actual rows differ tenfold or more.</summary>
    public bool IsMisestimated => Node.Misestimate is { } m && (m >= 10 || m <= 0.1);
    public string HeatText => Node.Heat >= 0.01 ? Node.Heat.ToString("0%", CultureInfo.CurrentCulture) : "";
}

/// <summary>
/// A SQL query tab: the editor (with schema-aware autocomplete), the connection and database pickers, runs of the whole text, the
/// selection or the statement at the caret, cancel, several result sets with "fetch more", messages, EXPLAIN as a tree, the local
/// history and saved queries. Its session keeps one connection, so a BEGIN in one run holds for the next.
/// </summary>
public sealed partial class SqlQueryTabViewModel : DbTabViewModel
{
    /// <summary>Rows read per result set before the run pauses ("Fetch more" reads the next page), unless the connection says otherwise.</summary>
    public const int PageSize = 1000;

    static readonly DbConnectionSettings DefaultSettings = new();

    /// <summary>The connection's rows per fetch (Advanced settings).</summary>
    public int RowsPerFetch => Connection?.Settings?.RowsPerFetch ?? PageSize;

    static int _untitled;
    CancellationTokenSource? _cts;
    SqlRun? _run;
    IReadOnlyList<int> _offsets = [];
    /// <summary>Per statement of the run: its prompts' replacements, to map an error's offset back to the text as typed.</summary>
    IReadOnlyList<List<(int Start, int Length, int Written)>> _edits = [];
    /// <summary>Per statement of the run: its text as typed (prompts unfilled), where an error is underlined.</summary>
    IReadOnlyList<string> _typed = [];
    readonly int _number = ++_untitled;
    Guid? _lastConnection;

    public SqlQueryTabViewModel(WorkspaceViewModel owner, DbConnectionModel? connection, string? database, SavedQuery? saved) : base(owner, connection, database)
    {
        Saved = saved;
        Sql = saved?.Sql ?? "";
        IsDirty = false;
        _lastConnection = connection?.Id;
        if (Database is null && connection?.Engine == DbEngine.Postgres) Database = connection.Database;
        _cts = new CancellationTokenSource();
        UpdateTitle();
        _ = LoadPickersAsync();
    }

    public override string Icon => "DocumentText";
    public SavedQuery? Saved { get; private set; }
    public IReadOnlyList<DbConnectionModel> ConnectionOptions => Databases.Connections;

    /// <summary>
    /// The connection picker's selection. A re-read of the connections (a save writes a file under databases/ or scripts/) gives
    /// new objects: while the picker still lists the old ones it can't find ours and clears its selection; that empty pick is
    /// ignored (the picker offers no "none"), and the tab keeps its connection.
    /// </summary>
    public DbConnectionModel? PickedConnection
    {
        get => Connection;
        set { if (value is not null) Connection = value; }
    }

    [ObservableProperty] public partial string Sql { get; set; } = "";
    /// <summary>Set by the view: the caret and selection in <see cref="Sql"/>.</summary>
    public int Caret { get; set; }
    public int SelectionStart { get; set; }
    public int SelectionLength { get; set; }

    [ObservableProperty] public partial IReadOnlyList<string> DatabaseOptions { get; private set; } = [];
    /// <summary>What autocomplete knows about the current connection and database; null until loaded.</summary>
    [ObservableProperty] public partial SqlSchema? Schema { get; private set; }

    [ObservableProperty] public partial bool IsRunning { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "";
    public ObservableCollection<SqlResultViewModel> Results { get; } = [];
    [ObservableProperty] public partial SqlResultViewModel? SelectedResult { get; set; }
    public ObservableCollection<SqlMessageRow> Messages { get; } = [];
    [ObservableProperty] public partial bool HasErrors { get; private set; }
    /// <summary>The bottom pane's tab: 0 results, 1 messages, 2 plan.</summary>
    [ObservableProperty] public partial int OutputTab { get; set; }
    /// <summary>Where the last error points in <see cref="Sql"/> (the view moves the caret there), or null.</summary>
    [ObservableProperty] public partial int? ErrorAt { get; private set; }
    /// <summary>The length of the text the error is about from <see cref="ErrorAt"/> (the view underlines it): the token the server
    /// pointed at, else the whole statement.</summary>
    public int ErrorLength { get; private set; }
    /// <summary>The last error's message, shown when the pointer rests on the underline.</summary>
    public string? ErrorText { get; private set; }

    /// <summary>The view: the text was edited, so the underline no longer fits it.</summary>
    public void ClearError() => (ErrorAt, ErrorLength, ErrorText) = (null, 0, null);

    public ObservableCollection<PlanRow> Plan { get; } = [];
    [ObservableProperty] public partial string PlanSummary { get; private set; } = "";
    [ObservableProperty] public partial bool HasPlan { get; private set; }
    /// <summary>The plan as a diagram (the default) or the indented tree.</summary>
    [ObservableProperty] public partial bool PlanAsDiagram { get; set; } = true;
    [ObservableProperty] public partial PlanNode? PlanRoot { get; private set; }
    /// <summary>The diagram's selected node: its details show beside it.</summary>
    [ObservableProperty] public partial PlanNode? SelectedPlanNode { get; set; }
    public PlanRow? SelectedPlanRow => SelectedPlanNode is { } n ? new PlanRow(n, 0) : null;
    partial void OnSelectedPlanNodeChanged(PlanNode? value) => OnPropertyChanged(nameof(SelectedPlanRow));

    public ObservableCollection<SqlHistoryEntry> History { get; } = [];
    [ObservableProperty] public partial bool IsHistoryOpen { get; set; }

    public bool HasResults => Results.Count > 0;

    protected override void OnTargetChanged()
    {
        base.OnTargetChanged();
        OnPropertyChanged(nameof(PickedConnection));
        if (_cts is null) return; // the base constructor: not built yet
        if (Connection?.Id != _lastConnection)
        {
            // Another connection: its own database list, starting at its default database.
            _lastConnection = Connection?.Id;
            DatabaseOptions = [];
            var database = Connection?.Engine == DbEngine.Postgres ? Connection.Database : null;
            if (Database != database)
            {
                Database = database; // comes back here
                return;
            }
        }
        UpdateTitle();
        OnPropertyChanged(nameof(TargetName));
        _ = LoadPickersAsync();
    }

    /// <summary>Unsaved: a saved query's text differs from its file, or a scratch query has any text. Closing the tab or the app asks
    /// first (Save names a new saved query); the text also lives in the session file, so a restart brings it back.</summary>
    bool HasUnsavedText => Saved is null ? !string.IsNullOrWhiteSpace(Sql) && Sql != _generated : Sql != Saved.Sql; // per keystroke: no copy of the text

    /// <summary>Text the app put in (a CREATE TABLE template, a maintenance statement): not unsaved until it is edited.</summary>
    string? _generated;

    internal void SetGeneratedSql(string sql)
    {
        _generated = sql;
        Sql = sql;
    }

    /// <summary>Runs the whole text outside any transaction the tab would open (VACUUM, CREATE DATABASE can't run inside one).</summary>
    internal Task RunAllOutsideTransactionAsync() => RunText(Sql, 0, implicitTransaction: false);

    partial void OnSqlChanged(string value)
    {
        IsDirty = HasUnsavedText;
        Owner.SessionChanged(); // debounced: the editor text survives a crash
    }

    /// <summary>A restored tab's database, applied once its connection is read (the connection's default would win otherwise).</summary>
    public string? RestoredDatabase { get; init; }

    protected override void OnConnectionRestored()
    {
        if (RestoredDatabase is { } d && Connection?.Engine == DbEngine.Postgres) Database = d;
    }

    /// <summary>The close prompt's Save: waits for the name of a new saved query; false when it was cancelled or failed.</summary>
    public override async Task<bool> SaveForCloseAsync()
    {
        await SaveQueryAsync(asNew: false);
        return !IsDirty;
    }

    /// <summary>A restored tab's saved query, bound once the saved queries are read (they load after the session).</summary>
    public Guid? PendingSavedId { get; init; }

    protected override void OnTreeRead()
    {
        OnPropertyChanged(nameof(ConnectionOptions)); // new connection objects (and new connections) for the picker
        OnPropertyChanged(nameof(PickedConnection));
        if (Saved is not null || PendingSavedId is not { } id || Databases.Tree.AllQueries().FirstOrDefault(q => q.Id == id) is not { } query) return;
        var draft = IsDirty ? Sql : null;
        Saved = query;
        RestoreText(draft ?? query.Sql);
        UpdateTitle();
    }

    /// <summary>The restored editor text (session file): the tab stays unsaved.</summary>
    public void RestoreText(string sql)
    {
        Sql = sql;
        IsDirty = HasUnsavedText;
    }

    void UpdateTitle() => Title = Saved?.Name ?? (Connection is null ? $"Query {_number}" : $"Query {_number} · {Connection.Name}");

    /// <summary>The databases on the server (PostgreSQL) and the autocomplete schema, off the UI thread.</summary>
    async Task LoadPickersAsync()
    {
        Schema = null;
        if (Connection is not { } c) return;
        var database = c.Engine == DbEngine.Postgres ? Database : null;
        try
        {
            if (c.Engine == DbEngine.Postgres && DatabaseOptions.Count == 0)
                DatabaseOptions = await Databases.MetadataAsync(c, null, (e, conn, ct) => e.DatabasesAsync(conn, ct));
            var schema = await Databases.SchemaAsync(c, database);
            if (Connection?.Id == c.Id && database == (c.Engine == DbEngine.Postgres ? Database : null)) Schema = schema;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or System.IO.IOException or TimeoutException or ArgumentException)
        {
            Status = $"Not connected: {ex.Message}";
        }
    }

    // ---- Running ----

    /// <summary>Ctrl+Enter: the selection, else the statement at the caret.</summary>
    [RelayCommand]
    Task Run()
    {
        if (SelectionLength > 0) return RunText(Sql.Substring(SelectionStart, Math.Min(SelectionLength, Sql.Length - SelectionStart)), SelectionStart);
        if (SqlText.StatementAt(Sql, Caret) is { } s) return RunText(Sql.Substring(s.Start, s.Length), s.Start);
        return Task.CompletedTask;
    }

    /// <summary>Every statement of the editor.</summary>
    [RelayCommand]
    Task RunAll() => RunText(Sql, 0);

    [RelayCommand]
    void Cancel() => _cts?.Cancel();

    async Task RunText(string text, int baseOffset, bool implicitTransaction = true)
    {
        var pieces = SqlText.Split(text);
        if (pieces.Count == 0) return;
        if (Connection is not { } connection)
        {
            Status = "Pick a connection first.";
            return;
        }
        if (await AskPromptsAsync(text) is not { } answers) return;
        List<string> statements, typed = [.. pieces.Select(p => text.Substring(p.Start, p.Length))];
        List<List<(int, int, int)>> edits = [.. pieces.Select(_ => new List<(int, int, int)>())];
        try { statements = [.. typed.Select((t, i) => SqlPrompts.Fill(t, answers, connection.Engine, edits[i]))]; }
        catch (FormatException ex)
        {
            Status = ex.Message;
            return;
        }
        var settings = connection.Settings ?? DefaultSettings;
        if (settings.ConfirmDestructive && pieces.Select(p => text.Substring(p.Start, p.Length)).Where(SqlText.IsDestructive).ToList() is { Count: > 0 } risky
            && !await Ui.ConfirmAsync("Run destructive statements?",
                $"On {TargetName}:\n\n{string.Join("\n", risky.Take(5).Select(First))}{(risky.Count > 5 ? $"\n… and {risky.Count - 5} more" : "")}\n\nTurn this off in the connection's Advanced settings.",
                "Run", danger: true))
            return;
        Cancel();
        var cts = _cts = new CancellationTokenSource();
        Results.Clear();
        Messages.Clear();
        SelectedResult = null;
        HasErrors = false;
        ClearError();
        OnPropertyChanged(nameof(HasResults));
        IsRunning = true;
        Status = pieces.Count == 1 ? "Running…" : $"Running {pieces.Count} statements…";
        var begin = implicitTransaction && !settings.AutoCommit && !InTransaction;
        _offsets = [.. pieces.Select(p => baseOffset + p.Start)];
        (_edits, _typed) = (edits, typed);
        var started = DateTimeOffset.Now;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var batch = new UiBatch<SqlRunEvent>(Apply, cts.Token);
        try
        {
            await WithSessionAsync(async (engine, c, ct) =>
            {
                if (_run is { } previous) await previous.DisposeAsync().ConfigureAwait(false);
                if (begin) await ExecAsync(c, "BEGIN", ct).ConfigureAwait(false); // auto-commit off: the run opens a transaction
                _run = new SqlRun(c, engine, statements, settings.CommandTimeoutSeconds);
                await _run.ContinueAsync(settings.RowsPerFetch, batch.Report, ct).ConfigureAwait(false);
                return true;
            }, cts.Token);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or System.IO.IOException or TimeoutException or OperationCanceledException or ArgumentException)
        {
            batch.Report(new SqlMessage(SqlMessageKind.Error, ex is OperationCanceledException ? "Cancelled." : ex.Message));
        }
        InTransaction = SqlTransactions.After(InTransaction || begin, statements);
        batch.Flush();
        Finish(clock.Elapsed, cts);
        var rows = Results.Sum(r => (long)r.Set.Rows.Count);
        var error = Messages.FirstOrDefault(m => m.IsError)?.Text;
        var entry = new SqlHistoryEntry(started, Connection?.Id, Database, text.Trim(), clock.Elapsed.TotalMilliseconds, rows, error);
        _ = Task.Run(() => HistoryFile(Owner).Append(entry));
    }

    /// <summary>
    /// Asks for the <c>{{$prompt}}</c> values in <paramref name="text"/> (none: an empty answer set, no dialog). Null when the
    /// dialog was cancelled. The history keeps the query with its prompts, never the answers.
    /// </summary>
    async Task<IReadOnlyDictionary<string, string>?> AskPromptsAsync(string text)
    {
        var fields = SqlPrompts.Find(text);
        if (fields.Count == 0) return NoAnswers;
        var answers = await Owner.AskPromptsAsync(Title, fields, CancellationToken.None, "Run");
        if (answers is null) Status = "Cancelled: the query's values weren't given.";
        return answers;
    }

    static readonly IReadOnlyDictionary<string, string> NoAnswers = new Dictionary<string, string>();

    static SqlHistory HistoryFile(WorkspaceViewModel owner) => new(owner.Workspace.Root);

    void Finish(TimeSpan elapsed, CancellationTokenSource cts)
    {
        if (_cts != cts) return; // a newer run took over
        IsRunning = false;
        var rows = Results.Sum(r => (long)r.Set.Rows.Count);
        Status = $"{(HasErrors ? "Failed" : "Done")} in {ExplainPlan.Ms(elapsed.TotalMilliseconds)} · {Results.Count} result set{(Results.Count == 1 ? "" : "s")} · {rows.ToString("N0", CultureInfo.CurrentCulture)} rows";
        OutputTab = HasErrors || Results.Count == 0 ? 1 : 0;
    }

    /// <summary>UI thread: the run's events in order.</summary>
    void Apply(List<SqlRunEvent> events)
    {
        foreach (var e in events)
            switch (e)
            {
                case SqlResultStarted s:
                    var result = new SqlResultViewModel(this, s.Result, Results.Count + 1);
                    Results.Add(result);
                    SelectedResult ??= result;
                    OnPropertyChanged(nameof(HasResults));
                    break;
                case SqlRowsRead r when Results.FirstOrDefault(x => x.Set == r.Result) is { } target:
                    target.AddRows(r.Rows, r.HasMore);
                    break;
                case SqlMessage m:
                    var statement = m.Statement is int i && i >= 0 && _run is { } run && i < run.Statements.Count ? First(run.Statements[i]) : null;
                    Messages.Add(new(m.Kind, Owner.MaskSecrets(m.Text), statement is null ? null : Owner.MaskSecrets(statement), m.Statement, m.Partial && statement is not null));
                    if (m.Kind == SqlMessageKind.Error)
                    {
                        HasErrors = true;
                        if (m.Statement is int si && si >= 0 && si < _offsets.Count && si < _typed.Count)
                        {
                            var at = m.Position is int p ? SqlPrompts.OriginalOffset(_edits[si], p) : (int?)null;
                            var (start, length) = SqlText.ErrorSpan(_typed[si], at);
                            (ErrorLength, ErrorText) = (length, Owner.MaskSecrets(m.Text));
                            ErrorAt = _offsets[si] + start; // last: the view reads the length and text as this changes
                        }
                    }
                    break;
            }
    }

    /// <summary>A statement whose result a longer run cut (<see cref="SqlMessageRow.CanRunAlone"/>), run again by itself so Fetch more pages through it.</summary>
    [RelayCommand]
    Task RunAlone(SqlMessageRow? row) =>
        row is { Index: int i } && i < _typed.Count && i < _offsets.Count ? RunText(_typed[i], _offsets[i]) : Task.CompletedTask;

    static string First(string sql) => sql.Length <= 80 ? sql.ReplaceLineEndings(" ") : sql[..80].ReplaceLineEndings(" ") + "…";

    /// <summary>The next page of a paused result set (the run continues from where it stopped).</summary>
    internal async Task FetchMoreAsync(SqlResultViewModel result)
    {
        if (_run is not { IsPaused: true } run || !result.HasMore || IsRunning) return;
        var cts = _cts = new CancellationTokenSource();
        IsRunning = true;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var batch = new UiBatch<SqlRunEvent>(Apply, cts.Token);
        try
        {
            await WithSessionAsync(async (_, _, ct) =>
            {
                await run.ContinueAsync(RowsPerFetch, batch.Report, ct).ConfigureAwait(false);
                return true;
            }, cts.Token);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or System.IO.IOException or OperationCanceledException)
        {
            batch.Report(new SqlMessage(SqlMessageKind.Error, ex.Message));
        }
        batch.Flush();
        Finish(clock.Elapsed, cts);
    }

    protected override async Task BeforeSessionClosedAsync()
    {
        if (_run is { } run)
        {
            _run = null;
            await run.DisposeAsync().ConfigureAwait(false);
        }
    }

    // ---- Transactions ----

    /// <summary>The tab's session is inside a transaction (a BEGIN it ran, or a run with auto-commit off): Commit or Roll back ends it.</summary>
    [ObservableProperty] public partial bool InTransaction { get; private set; }

    [RelayCommand] Task Commit() => EndTransactionAsync("COMMIT");
    [RelayCommand] Task Rollback() => EndTransactionAsync("ROLLBACK");

    async Task EndTransactionAsync(string sql)
    {
        if (!InTransaction || IsRunning) return;
        try
        {
            await WithSessionAsync(async (_, c, ct) =>
            {
                if (_run is { } paused) // a result waiting for Fetch more holds the connection
                {
                    _run = null;
                    await paused.DisposeAsync().ConfigureAwait(false);
                }
                await ExecAsync(c, sql, ct).ConfigureAwait(false);
                return true;
            }, CancellationToken.None);
            InTransaction = false;
            Status = sql == "COMMIT" ? "Committed." : "Rolled back.";
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or System.IO.IOException)
        {
            Status = ex.Message;
        }
    }

    static async Task ExecAsync(DbConnection c, string sql, CancellationToken ct)
    {
        var cmd = c.CreateCommand();
        await using var scope = cmd.ConfigureAwait(false);
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // ---- EXPLAIN ----

    /// <summary>The plan of the selection or the statement at the caret; with ANALYZE it runs (rolled back on PostgreSQL).</summary>
    [RelayCommand]
    async Task Explain(bool analyze)
    {
        var text = SelectionLength > 0 ? Sql.Substring(SelectionStart, Math.Min(SelectionLength, Sql.Length - SelectionStart))
            : SqlText.StatementAt(Sql, Caret) is { } s ? Sql.Substring(s.Start, s.Length) : "";
        if (SqlText.Split(text) is not [var only]) { Status = "Put the caret in one statement to explain it."; return; }
        text = text.Substring(only.Start, only.Length);
        if (await AskPromptsAsync(text) is not { } answers) return;
        try { text = SqlPrompts.Fill(text, answers, Connection?.Engine ?? DbEngine.Postgres); }
        catch (FormatException ex)
        {
            Status = ex.Message;
            return;
        }
        Cancel();
        var cts = _cts = new CancellationTokenSource();
        IsRunning = true;
        Status = analyze ? "Running EXPLAIN ANALYZE…" : "Explaining…";
        try
        {
            var plan = await WithSessionAsync(async (engine, c, ct) =>
            {
                if (_run is { } previous) { _run = null; await previous.DisposeAsync().ConfigureAwait(false); }
                return await engine.ExplainAsync(c, text, analyze, ct).ConfigureAwait(false);
            }, cts.Token);
            Plan.Clear();
            void Add(PlanNode n, int depth)
            {
                Plan.Add(new PlanRow(n, depth));
                foreach (var child in n.Children) Add(child, depth + 1);
            }
            Add(plan.Root, 0);
            (PlanRoot, SelectedPlanNode) = (plan.Root, plan.Root.DepthFirst().MaxBy(n => n.Heat)); // the hottest node selected
            HasPlan = true;
            PlanSummary = plan.Analyzed
                ? $"Planning {ExplainPlan.Ms(plan.PlanningMs ?? 0)} · execution {ExplainPlan.Ms(plan.ExecutionMs ?? 0)} · hot spots by time (self)"
                : Connection?.Engine == DbEngine.Sqlite ? "Query plan (full scans highlighted)" : $"Estimated cost {plan.Root.TotalCost?.ToString("0.##", CultureInfo.CurrentCulture)} · hot spots by cost (self)";
            OutputTab = 2;
            Status = "Plan ready";
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or System.IO.IOException or OperationCanceledException or System.Text.Json.JsonException)
        {
            Messages.Add(new(SqlMessageKind.Error, ex is OperationCanceledException ? "Cancelled." : ex.Message, First(text)));
            HasErrors = true;
            OutputTab = 1;
            Status = "Explain failed";
        }
        finally { if (_cts == cts) IsRunning = false; }
    }

    // ---- Editing helpers ----

    [RelayCommand]
    void Format()
    {
        if (Sql.Trim().Length > 0) Sql = SqlText.Format(Sql, (AppSettings.Current?.Preferences.Sql.FormatKeywordCase ?? SqlKeywordCase.Upper) switch
        {
            SqlKeywordCase.Lower => false,
            SqlKeywordCase.Keep => null, // as typed
            _ => true,
        });
    }

    [RelayCommand]
    async Task ToggleHistory()
    {
        IsHistoryOpen = !IsHistoryOpen;
        if (!IsHistoryOpen) return;
        var entries = await Task.Run(() => HistoryFile(Owner).Load());
        History.Clear();
        foreach (var e in entries) History.Add(e);
    }

    [RelayCommand]
    void UseHistory(SqlHistoryEntry? entry)
    {
        if (entry is null) return;
        Sql = entry.Sql;
        IsHistoryOpen = false;
    }

    [RelayCommand]
    async Task ClearHistory()
    {
        await Task.Run(() => HistoryFile(Owner).Clear());
        History.Clear();
    }

    // ---- Saved queries ----

    protected override void SaveCore() => _ = SaveQueryAsync(asNew: false);

    [RelayCommand] Task SaveQuery() => SaveQueryAsync(asNew: false);
    [RelayCommand] Task SaveQueryAs() => SaveQueryAsync(asNew: true);

    async Task SaveQueryAsync(bool asNew)
    {
        var query = Saved is { } s && !asNew
            ? new SavedQuery { Id = s.Id, Name = s.Name, Path = s.Path, Group = s.Group }
            : await Ui.InputAsync("Save query", "Saved queries are workspace files (databases/), shared through git. Open them later with Open in a query tab's toolbar, or double-click them in the Databases sidebar.", "Query name", Saved?.Name ?? "", "Save") is { Length: > 0 } name
                ? new SavedQuery { Name = name.Trim() } : null;
        if (query is null)
        {
            IsDirty = HasUnsavedText; // cancelled: still unsaved
            return;
        }
        // A tab still waiting for its connection (opened while the connections load) keeps the one it was saved with.
        (query.Sql, query.ConnectionId, query.Database) = Connection is { } c
            ? (Sql, c.Id, c.Engine == DbEngine.Postgres ? Database : null)
            : (Sql, PendingConnectionId ?? Saved?.ConnectionId, RestoredDatabase ?? Saved?.Database);
        if (await Databases.SaveQueryAsync(query) is not { } saved)
        {
            IsDirty = HasUnsavedText; // the write failed (Save cleared the flag before it ran)
            return;
        }
        Saved = Databases.Tree.AllQueries().FirstOrDefault(q => q.Id == saved.Id) ?? saved;
        IsDirty = false;
        UpdateTitle();
    }

    /// <summary>A SQL script of the library was renamed or moved (Scripts pane): the tab saves to its new file.</summary>
    internal void Relocate(string fullPath)
    {
        if (Saved is null) return;
        (Saved.Path, Saved.Name) = (fullPath, System.IO.Path.GetFileNameWithoutExtension(fullPath));
        UpdateTitle();
        Owner.SessionChanged();
    }

    /// <summary>The workspace's saved queries for the Open menu, by group then name.</summary>
    public IReadOnlyList<SavedQuery> SavedQueries() =>
        [.. Databases.Tree.AllQueries().OrderBy(q => q.Group?.Path ?? "", StringComparer.CurrentCultureIgnoreCase).ThenBy(q => q.Name, StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>Opens a saved query in its own tab (its tab if it's already open), on its connection and database.</summary>
    [RelayCommand]
    void OpenSaved(SavedQuery? query)
    {
        if (query is not null) Owner.OpenSqlQuery(query.ConnectionId is { } id ? Databases.Tree.FindConnection(id) : null, query.Database, query);
    }

    public override void OnClosed()
    {
        _cts?.Cancel();
        base.OnClosed();
    }
}
