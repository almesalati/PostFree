using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using Microsoft.Data.Sqlite;
using PostFree.Core.Sql;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

[CollectionDefinition(nameof(DatabasesTests), DisableParallelization = true)]
public sealed class DatabasesTestsCollection;

/// <summary>
/// The SQL client end to end on a SQLite file in the workspace: the Databases pane and its lazy explorer, query tabs (runs, result
/// sets, messages, EXPLAIN, autocomplete schema), the drawn grid, the data editor's pending edits saved in a transaction, the cell
/// viewer by type, workspace files (groups, saved queries, realtime changes) and the pf.sql.query resolver.
/// </summary>
/// <remarks>Runs alone: it sets the static AppSettings.Current, Ui overrides and shows main windows.</remarks>
[Collection(nameof(DatabasesTests))]
public sealed class DatabasesTests
{
    static readonly byte[] Png = Convert.FromHexString("89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C489");

    internal static async Task Settle(int frames = 3)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    internal static async Task Until(Func<bool> done, string what, int seconds = 15)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, $"Timed out waiting for {what}");
            await Settle(1);
            await Task.Delay(20);
        }
        await Settle();
    }

    internal static (string Root, DbConnectionModel Connection) Generate()
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-db-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Databases");
        var file = Path.Combine(root, "data", "shop.db");
        SqliteEngine.CreateFile(file);
        using (var c = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                create table people (id integer primary key, name text not null, doc text, photo blob, score real);
                create table log (line text);
                with recursive n(i) as (select 1 union all select i + 1 from n where i < 1500)
                insert into people (name, doc, score) select 'person ' || i, '{"tags": ["a", "b"], "n": ' || i || '}', i / 3.0 from n;
                update people set photo = $png where id = 1;
                insert into log values ('no key here');
                """;
            cmd.Parameters.AddWithValue("$png", Png);
            cmd.ExecuteNonQuery();
        }
        var store = new WorkspaceStore(root);
        var group = new DbGroup { Name = "Local" };
        store.Save(group, store.DatabasesPath);
        var connection = new DbConnectionModel { Name = "shop", Engine = DbEngine.Sqlite, File = "data/shop.db" };
        store.Save(connection, group.Path);
        return (root, connection);
    }

    internal static async Task<(MainWindow Window, MainViewModel Main, WorkspaceViewModel Ws)> Open(string root)
    {
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1400, Height = 900 };
        window.Show();
        await Settle();
        await main.OpenRecentCommand.ExecuteAsync(root);
        await main.Workspace!.Databases.WhenIdle;
        await Settle(4);
        return (window, main, main.Workspace!);
    }

    internal static void Close(Window window, string root)
    {
        // A failed test may leave pending edits: answer the close prompt with Don't save, so the failure itself shows.
        Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false);
        try { window.Close(); }
        finally { Ui.ShowDialogOverride = null; }
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [Fact]
    public Task Explorer_lists_lazily_and_opens_tables_and_queries() => Sta.Run(async () =>
    {
        var (root, _) = Generate();
        var (window, main, ws) = await Open(root);
        try
        {
            var db = ws.Databases;
            Assert.Equal(["shop"], db.Connections.Select(c => c.Name));
            Assert.NotNull(ws.Engine.SqlConnections?.Invoke("SHOP", s => s)); // pf.sql.query finds it by name

            main.TogglePanelCommand.Execute(MainViewModel.DatabasesPanel);
            await Settle(6);
            var pane = window.GetVisualDescendants().OfType<DatabasesPaneView>().Single(v => v.IsEffectivelyVisible);
            Assert.Equal(["Local", "shop"], db.Rows.Select(r => r.Name)); // groups start open

            var conn = db.Rows.Single(r => r.Kind == DbNodeKind.Connection);
            await db.ToggleCommand.ExecuteAsync(conn);
            Assert.Equal(["Tables", "Views", "Indexes", "Triggers"], conn.Children!.Select(c => c.Name));
            var tables = conn.Children![0];
            await db.ToggleCommand.ExecuteAsync(tables);
            Assert.Equal(["log", "people"], tables.Children!.Select(c => c.Name));
            Assert.Equal("2", tables.Detail);
            var people = tables.Children!.Single(c => c.Name == "people");
            await db.ToggleCommand.ExecuteAsync(people);
            Assert.Contains(people.Children!, c => c is { Name: "id", Icon: "Key" });
            await Settle();
            Assert.NotEmpty(pane.GetVisualDescendants().OfType<ListBoxItem>());

            db.Filter = "phot";
            await Until(() => db.Rows.Count == 5, "the filter");
            Assert.Equal("photo", db.Rows[^1].Name);
            db.Filter = "";
            await Until(() => db.Rows.Count > 5, "the filter cleared");

            // Double-click a table: its data; a column's Properties: the table's properties and DDL.
            await db.ActivateCommand.ExecuteAsync(people);
            var data = Assert.IsType<TableDataTabViewModel>(ws.SelectedTab);
            await Until(() => data.Columns.Count == 5 && !data.Job.IsBusy, "the table data");
            db.PropertiesCommand.Execute(people.Children![1]);
            var props = Assert.IsType<DbObjectTabViewModel>(ws.SelectedTab);
            await Until(() => props.Ddl.Length > 0, "the DDL");
            Assert.StartsWith("CREATE TABLE people", props.Ddl);
            Assert.Contains(props.Facts, f => f.Label == "Rows");
            Assert.Equal("1,500", props.Info!.Rows.Replace("\u00a0", ",").Replace("\u202f", ",").Replace(".", ","));
            await Settle(4);
            var factsGrid = window.GetVisualDescendants().OfType<Avalonia.PropertyGrid.Controls.PropertyGrid>().Single(g => g.IsEffectivelyVisible);
            Assert.Contains(Texts(factsGrid), t => t == "Rows"); // the read-only property grid shows the facts
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Query_tab_runs_statements_into_typed_grids_and_explains() => Sta.Run(async () =>
    {
        var (root, connection) = Generate();
        var (window, main, ws) = await Open(root);
        try
        {
            main.NewSqlQueryCommand.Execute(null);
            var tab = Assert.IsType<SqlQueryTabViewModel>(ws.SelectedTab);
            Assert.Equal(connection.Id, tab.Connection?.Id);
            await Until(() => tab.Schema is not null, "the autocomplete schema");
            Assert.Contains(SqlCompletions.Complete(tab.Schema!, "select p. from people p", 9).Items, i => i.Label == "photo");

            // The last statement's rows page ("fetch more"); an earlier statement's big result is cut so the rest of the script runs.
            tab.Sql = "select * from people;\nselect count(*) as n from log;\nupdate log set line = line where 1 = 1;\nselect id, name, doc, photo, score from people order by id;";
            var t = Stopwatch.StartNew();
            await tab.RunAllCommand.ExecuteAsync(null);
            await Settle(4);
            Assert.False(tab.IsRunning);
            Assert.Equal(3, tab.Results.Count);
            Assert.False(tab.Results[0].HasMore);
            Assert.Contains(tab.Messages, m => m.Text.Contains("more not kept", StringComparison.Ordinal));
            var first = tab.Results[2];
            Assert.Equal(SqlQueryTabViewModel.PageSize, first.RowCount);
            Assert.True(first.HasMore);
            Assert.Equal([SqlKind.Number, SqlKind.Text, SqlKind.Text, SqlKind.Binary, SqlKind.Number], first.Columns.Select(c => c.Kind)); // SQLite declared types
            Assert.Equal(SqlKind.Json, SqlTypes.KindOf(first.Value(0, 2), first.Columns[2].Kind)); // JSON in TEXT, per value
            Assert.Equal("PNG image · 33 bytes", SqlTypes.Display(first.Value(0, 3), SqlKind.Binary));
            Assert.Contains(tab.Messages, m => m.Text.StartsWith("UPDATE: 1 row affected", StringComparison.Ordinal));
            Assert.Contains("3 result sets", tab.Status);
            tab.SelectedResult = first;
            await Settle();
            var grid = window.GetVisualDescendants().OfType<SqlGrid>().Single(g => g.IsEffectivelyVisible);
            Assert.Same(first, grid.Source);
            Console.WriteLine($"[perf] run 3 statements + 1,000-row grid: {t.ElapsedMilliseconds} ms");

            await first.FetchMoreCommand.ExecuteAsync(null);
            await Settle(4);
            Assert.Equal(1500, first.RowCount);
            Assert.False(first.HasMore);
            first.Sort(4);
            await Until(() => first.Value(0, 4) is double d && d < 1, "the typed sort");
            first.Sort(4); // descending
            await Until(() => first.Value(0, 4) is double d && d == 500, "the descending sort");
            first.QuickFilter = "person 1499";
            await Until(() => first.RowCount == 1, "the quick filter");

            // The value viewer by type.
            var json = new CellViewerViewModel("doc", first.Columns[2], first.Value(0, 2), null, null);
            Assert.True(json.IsJson);
            Assert.NotNull(json.Tree);
            Assert.Contains("\n  \"tags\": [", json.Text);
            first.QuickFilter = "";
            await Until(() => first.RowCount == 1500, "the filter cleared");
            var image = new CellViewerViewModel("photo", first.Columns[3], first.Rows().First(r => r[3] is not null)[3], null, null);
            Assert.True(image.IsBinary);
            Assert.NotNull(image.Image);
            Assert.StartsWith("00000000  89 50 4e 47", image.HexDump);

            // Errors point at the statement; Ctrl+Enter runs the statement at the caret.
            tab.Sql = "select 1;\nselect * from nope;";
            tab.Caret = tab.Sql.Length - 3;
            await tab.RunCommand.ExecuteAsync(null);
            await Settle();
            Assert.True(tab.HasErrors);
            Assert.Contains("no such table", tab.Messages.Single(m => m.IsError).Text);
            Assert.Equal(1, tab.OutputTab);

            tab.Sql = "select * from people where score > 3 order by name";
            tab.Caret = 5;
            await tab.ExplainCommand.ExecuteAsync(false);
            Assert.True(tab.HasPlan);
            Assert.Equal(2, tab.OutputTab);
            Assert.Contains(tab.Plan, p => p.Title.Contains("people", StringComparison.Ordinal) && p.IsHot);

            tab.Sql = "select   a,b from t where x=1";
            tab.FormatCommand.Execute(null);
            Assert.Equal("SELECT a, b\nFROM t\nWHERE x = 1;", tab.Sql);

            // History is local, newest first.
            await Task.Delay(200);
            await tab.ToggleHistoryCommand.ExecuteAsync(null);
            Assert.True(tab.History.Count >= 2);
            Assert.True(File.Exists(Path.Combine(root, ".postfree", "sql-history.jsonl")));
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Data_editor_saves_pending_edits_in_one_transaction() => Sta.Run(async () =>
    {
        var (root, connection) = Generate();
        var (window, _, ws) = await Open(root);
        Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
        try
        {
            var live = ws.Databases.Connections.Single();
            var data = ws.OpenTableData(live, null, new DbObject(DbObjectKind.Table, "people", "main"));
            await Until(() => data.Columns.Count == 5 && !data.Job.IsBusy, "the first page");
            Assert.True(data.CanEdit);
            Assert.Equal(TableDataTabViewModel.PageSizeDefault, data.RowCount);
            Assert.True(data.HasNext);

            data.SetValue(0, 1, "Ada");
            data.SetValue(1, 2, null); // NULL, not empty
            data.SetValue(2, 2, "{not json"); // refused: the doc column holds JSON (SQLite TEXT)
            data.AddRowCommand.Execute(null);
            data.SetValue(data.RowCount - 1, 1, "New person");
            data.ToggleDelete(3, 3);
            Assert.Equal(SqlCellState.Edited, data.State(0, 1));
            Assert.Equal(SqlCellState.Deleted, data.State(3, 0));
            Assert.Equal(SqlCellState.Inserted, data.State(data.RowCount - 1, 0));
            Assert.Equal("2 changed · 1 new · 1 deleted (not saved)", data.PendingText);
            Assert.True(data.IsDirty);
            var sql = data.PendingStatements().Select(s => s.Preview).ToList();
            Assert.Contains("UPDATE people SET name = 'Ada' WHERE id = 1", sql);
            Assert.Contains("UPDATE people SET doc = NULL WHERE id = 2", sql);
            Assert.Contains("INSERT INTO people (name) VALUES ('New person')", sql);
            Assert.Contains("DELETE FROM people WHERE id = 4", sql);

            data.SaveCommand.Execute(null);
            await Until(() => !data.HasPending && !data.Job.IsBusy, "the save");
            using (var c = new SqliteConnection($"Data Source={Path.Combine(root, "data", "shop.db")};Pooling=False"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "select (select name from people where id = 1) || '|' || (select doc is null from people where id = 2) || '|' || (select count(*) from people where id = 4) || '|' || (select count(*) from people where name = 'New person')";
                Assert.Equal("Ada|1|0|1", cmd.ExecuteScalar());
            }

            // A table without a primary key is read-only, and says why.
            var log = ws.OpenTableData(live, null, new DbObject(DbObjectKind.Table, "log", "main"));
            await Until(() => log.Columns.Count == 1 && !log.Job.IsBusy, "the log table");
            Assert.Contains("no primary key", log.ReadOnlyReason);
            log.SetValue(0, 0, "x");
            Assert.False(log.HasPending);

            // Re-typing a BLOB GUID key as its GUID text is no change.
            var guid = Guid.NewGuid();
            using (var c = new SqliteConnection($"Data Source={Path.Combine(root, "data", "shop.db")};Pooling=False"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "create table tokens (id blob primary key, note text); insert into tokens values ($id, 'a')";
                cmd.Parameters.AddWithValue("$id", guid.ToByteArray());
                cmd.ExecuteNonQuery();
            }
            var tokens = ws.OpenTableData(live, null, new DbObject(DbObjectKind.Table, "tokens", "main"));
            await Until(() => tokens.Columns.Count == 2 && tokens.RowCount > 0 && !tokens.Job.IsBusy, "the tokens table");
            tokens.SetValue(0, 0, guid.ToString());
            Assert.False(tokens.HasPending);
        }
        finally
        {
            Ui.ContentDialogOverride = null;
            Close(window, root);
        }
    });

    [Fact]
    public Task Groups_saved_queries_and_remote_changes_are_workspace_files() => Sta.Run(async () =>
    {
        var (root, connection) = Generate();
        var (window, _, ws) = await Open(root);
        Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
        try
        {
            var db = ws.Databases;
            await db.NewGroupAsync(null); // the input dialog answers with its initial text
            Assert.True(Directory.Exists(Path.Combine(root, "databases", "New group")));
            var live = db.Connections.Single();
            await db.MoveAsync(live, db.Tree.Root.Groups.Single(g => g.Name == "New group"));
            Assert.True(File.Exists(Path.Combine(root, "databases", "New group", "shop.conn.json")));
            Assert.Equal("New group", db.Connections.Single().Group?.Name);

            var tab = ws.OpenSqlQuery(db.Connections.Single(), null, null);
            tab.Sql = "select 42 as answer";
            Assert.True(tab.IsDirty); // unsaved text: closing asks (SqlTabLifecycleTests)
            await tab.SaveQueryCommand.ExecuteAsync(null); // named by the input dialog (its initial text: empty → refused)
            Assert.Null(tab.Saved);
            ws.Tabs.Remove(tab);
            var saved = await db.SaveQueryAsync(new SavedQuery { Name = "Answer", Sql = "select 42 as answer", ConnectionId = connection.Id });
            Assert.NotNull(saved);
            Assert.StartsWith("-- postfree:query {", File.ReadAllText(Path.Combine(root, "databases", "New group", "Answer.sql")));
            var node = db.Rows.Single(r => r.Kind == DbNodeKind.Query);
            await db.ActivateCommand.ExecuteAsync(node);
            var opened = Assert.IsType<SqlQueryTabViewModel>(ws.SelectedTab);
            Assert.Equal(("Answer", "select 42 as answer", false), (opened.Title, opened.Sql, opened.IsDirty));
            opened.Sql = "select 43";
            Assert.True(opened.IsDirty);
            await opened.SaveQueryCommand.ExecuteAsync(null);
            Assert.False(opened.IsDirty);
            Assert.EndsWith("\nselect 43\n", File.ReadAllText(Path.Combine(root, "databases", "New group", "Answer.sql")));

            // A teammate's new connection arrives over realtime; then deletes it.
            var remote = new DbConnectionModel { Name = "remote-pg", Host = "db.example.com" };
            var json = System.Text.Json.JsonSerializer.Serialize(remote, WorkspaceStore.Json) + "\n";
            Assert.True(ws.ApplyRemoteChange("databases/remote-pg.conn.json", json));
            await db.WhenIdle;
            await Settle();
            Assert.Contains(db.Connections, c => c.Name == "remote-pg");
            Assert.True(ws.ApplyRemoteDelete("databases/remote-pg.conn.json"));
            await db.WhenIdle;
            Assert.DoesNotContain(db.Connections, c => c.Name == "remote-pg");

            // The password stays local.
            db.SetPassword(live.Id, "hunter2-secret");
            foreach (var f in Directory.EnumerateFiles(Path.Combine(root, "databases"), "*", SearchOption.AllDirectories))
                Assert.DoesNotContain("hunter2", File.ReadAllText(f));
        }
        finally
        {
            Ui.ContentDialogOverride = null;
            Close(window, root);
        }
    });

    static List<string> Texts(Visual root) => [.. root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => string.IsNullOrEmpty(t.Text) ? t.Inlines?.Text ?? "" : t.Text)];

    [Fact]
    public Task Connection_dialog_shows_the_engines_advanced_settings_and_keeps_the_passphrase_local() => Sta.Run(async () =>
    {
        var (root, _) = Generate();
        var (window, _, ws) = await Open(root);
        try
        {
            var db = ws.Databases;
            var live = db.Connections.Single();
            var vm = new ConnectionDialogViewModel(db, live, live.Group);
            Assert.Equal(DbEngine.Sqlite, vm.Settings.Engine);
            var dialog = new ConnectionDialog { DataContext = vm };
            dialog.Show();
            await Settle(4);
            dialog.FindControl<Expander>("Advanced")!.IsExpanded = true;
            await Settle(6);
            var grid = dialog.GetVisualDescendants().OfType<Avalonia.PropertyGrid.Controls.PropertyGrid>().Single();
            Assert.Contains("Journal mode", Texts(grid));
            Assert.DoesNotContain("Application name", Texts(grid)); // PostgreSQL's settings hide for SQLite

            vm.Engine = DbEngine.Postgres;
            await Settle(6);
            Assert.Contains("Application name", Texts(grid));
            Assert.Contains("Client key passphrase", Texts(grid));
            Assert.DoesNotContain("Journal mode", Texts(grid));
            vm.Engine = DbEngine.Sqlite;
            vm.Settings.BusyTimeoutMs = 2500;
            vm.Settings.ClientKeyPassphrase = "pass-phrase-local";
            Assert.True(vm.Validate());
            dialog.Close();

            var (model, password, changed) = vm.Result();
            var (passphrase, passphraseChanged) = vm.PassphraseResult();
            await db.SaveConnectionAsync(model, live.Group, password, changed, passphrase, passphraseChanged);
            var text = File.ReadAllText(db.Connections.Single().Path);
            Assert.Contains("\"busyTimeoutMs\": 2500", text);
            Assert.DoesNotContain("pass-phrase-local", text);
            Assert.Equal("pass-phrase-local", db.Passphrase(db.Connections.Single()));
            Assert.Equal(2500, db.Target(db.Connections.Single()).Effective.BusyTimeoutMs);
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Preferences_have_a_sql_page_with_a_property_grid() => Sta.Run(async () =>
    {
        var (root, _) = Generate();
        var (window, main, _) = await Open(root);
        try
        {
            var prefs = new PreferencesWindow { DataContext = main.Preferences };
            prefs.Show();
            await Settle(4);
            var page = prefs.GetVisualDescendants().OfType<ScrollViewer>().Single(v => Equals(v.Tag, "Sql"));
            page.IsVisible = true;
            await Settle(6);
            Assert.Contains("NULL shows as", Texts(page));
            main.Preferences.Sql.NullText = "∅";
            Assert.Equal("∅", AppSettings.Current!.Preferences.Sql.NullText);
            prefs.Close();
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Opening_the_workspace_and_switching_tabs_stays_fast() => Sta.Run(async () =>
    {
        var (root, _) = Generate();
        var open = Stopwatch.StartNew();
        var (window, main, ws) = await Open(root);
        open.Stop();
        try
        {
            main.NewSqlQueryCommand.Execute(null);
            var query = ws.SelectedTab!;
            await Settle(4);
            var data = ws.OpenTableData(ws.Databases.Connections.Single(), null, new DbObject(DbObjectKind.Table, "people", "main"));
            await Until(() => !data.Job.IsBusy && data.RowCount > 0, "the data");
            var switches = Stopwatch.StartNew();
            for (var i = 0; i < 10; i++)
            {
                ws.SelectedTab = i % 2 == 0 ? query : data;
                await Settle(2);
            }
            switches.Stop();
            Console.WriteLine($"[perf] open workspace with databases: {open.ElapsedMilliseconds} ms; 10 switches between a query and a data tab: {switches.ElapsedMilliseconds} ms");
            Assert.True(switches.ElapsedMilliseconds < 5000);
        }
        finally { Close(window, root); }
    });
}

static class ResultRows
{
    public static IEnumerable<object?[]> Rows(this SqlResultViewModel r) => Enumerable.Range(0, r.RowCount).Select(r.Row);
}
