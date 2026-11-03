using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using Microsoft.Data.Sqlite;
using PostFree.Core.Sql;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>Query tabs: the close prompt for unsaved text, database tabs coming back with the session, transactions (auto-commit off,
/// Commit / Roll back) and running a cut statement alone.</summary>
[Collection(nameof(DatabasesTests))] // the static AppSettings.Current, Ui overrides and main windows
public sealed class SqlTabLifecycleTests
{
    static async Task Settle(int frames = 3)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    static async Task Until(Func<bool> done, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!done())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("Waited for " + what);
            await Settle(1);
        }
    }

    static string Generate()
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-sqltabs-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Tabs");
        var file = Path.Combine(root, "data", "app.db");
        SqliteEngine.CreateFile(file);
        Exec(root, """
            create table items (id integer primary key, name text);
            with recursive n(i) as (select 1 union all select i + 1 from n where i < 1500) insert into items (name) select 'item ' || i from n;
            create table notes (line text);
            """);
        var store = new WorkspaceStore(root);
        store.Save(new DbConnectionModel { Name = "app", Engine = DbEngine.Sqlite, File = "data/app.db" }, store.DatabasesPath);
        return root;
    }

    static long Exec(string root, string sql)
    {
        using var c = new SqliteConnection($"Data Source={Path.Combine(root, "data", "app.db")};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() is long n ? n : 0;
    }

    static async Task<(Window Window, MainViewModel Main, WorkspaceViewModel Ws)> Open(string root)
    {
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1200, Height = 800 };
        window.Show();
        await Settle();
        await main.OpenRecentCommand.ExecuteAsync(root);
        await main.Workspace!.Databases.WhenIdle;
        await Settle(4);
        return (window, main, main.Workspace!);
    }

    static void Close(Window window)
    {
        Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false); // the window's close prompt: Don't save
        try { window.Close(); }
        finally { Ui.ShowDialogOverride = null; }
        SqliteConnection.ClearAllPools();
    }

    static void Delete(string root)
    {
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Answers content dialogs in order; a string answers a name dialog (typed, then OK), null cancels it.</summary>
    static void Answer(params object?[] answers)
    {
        var queue = new Queue<object?>(answers);
        Ui.ContentDialogOverride = d =>
        {
            var a = queue.Dequeue();
            if (a is string name && d.Content is StackPanel { Children: [_, TextBox box] }) box.Text = name;
            return Task.FromResult(a switch
            {
                FAContentDialogResult r => r,
                string => FAContentDialogResult.Primary,
                _ => FAContentDialogResult.None,
            });
        };
    }

    [Fact]
    public Task Closing_an_unsaved_query_asks_and_saving_it_names_a_saved_query() => Sta.Run(async () =>
    {
        var root = Generate();
        var (window, _, ws) = await Open(root);
        try
        {
            var tab = ws.OpenSqlQuery(ws.Databases.Connections.Single(), null, null);
            Assert.False(tab.IsDirty); // empty: nothing to lose
            tab.Sql = "select * from items";
            Assert.True(tab.IsDirty);

            Answer(FAContentDialogResult.Primary, null); // Save, then cancel the name: the tab stays, still unsaved
            await ws.CloseTabAsync(tab);
            Assert.Contains(tab, ws.Tabs);
            Assert.True(tab.IsDirty);

            Answer(FAContentDialogResult.Primary, "all items"); // Save with a name: a saved query, then the tab closes
            await ws.CloseTabAsync(tab);
            await ws.Databases.WhenIdle;
            Assert.DoesNotContain(tab, ws.Tabs);
            Assert.Equal("select * from items", Assert.Single(ws.Databases.Tree.AllQueries(), q => q.Name == "all items").Sql);

            var scratch = ws.OpenSqlQuery(ws.Databases.Connections.Single(), null, null);
            scratch.Sql = "select 1";
            Answer(FAContentDialogResult.Secondary); // Don't save
            await ws.CloseTabAsync(scratch);
            Assert.DoesNotContain(scratch, ws.Tabs);

            var discarded = ws.OpenSqlQuery(ws.Databases.Connections.Single(), null, null);
            discarded.Sql = "select 2";
            ws.Discard(discarded); // a scratch query has nothing to go back to: discarding closes it
            Assert.DoesNotContain(discarded, ws.Tabs);
        }
        finally
        {
            Ui.ContentDialogOverride = null;
            Close(window);
            Delete(root);
        }
    });

    [Fact]
    public Task Database_tabs_come_back_with_the_session_once_their_connection_is_read() => Sta.Run(async () =>
    {
        var root = Generate();
        try
        {
            var (window, _, ws) = await Open(root);
            var connection = ws.Databases.Connections.Single();
            var query = ws.OpenSqlQuery(connection, null, null);
            query.Sql = "select name from items where id < 3";
            ws.OpenTableData(connection, null, new DbObject(DbObjectKind.Table, "items", "main"));
            ws.OpenDbObject(connection, null, new DbObject(DbObjectKind.Table, "notes", "main"));
            ws.SelectedTab = query;
            Close(window); // Don't save: the text stays in the session file

            (window, _, ws) = await Open(root);
            try
            {
                var restored = Assert.Single(ws.Tabs.OfType<SqlQueryTabViewModel>());
                Assert.Same(restored, ws.SelectedTab);
                Assert.Equal("select name from items where id < 3", restored.Sql);
                Assert.True(restored.IsDirty);
                await Until(() => restored.Connection is not null, "the restored connection");
                Assert.Equal(connection.Id, restored.Connection!.Id);
                var data = Assert.Single(ws.Tabs.OfType<TableDataTabViewModel>());
                Assert.Equal("items", data.Table.Name);
                await Until(() => data.RowCount > 0, "the restored table's rows");
                Assert.Equal("notes", Assert.Single(ws.Tabs.OfType<DbObjectTabViewModel>()).Object.Name);

                // Opening the same table again focuses the restored tab instead of a second one.
                ws.OpenTableData(restored.Connection, null, data.Table);
                Assert.Single(ws.Tabs.OfType<TableDataTabViewModel>());
            }
            finally { Close(window); }
        }
        finally { Delete(root); }
    });

    [Fact]
    public Task Auto_commit_off_keeps_a_transaction_open_until_commit_or_roll_back() => Sta.Run(async () =>
    {
        var root = Generate();
        var (window, _, ws) = await Open(root);
        try
        {
            var connection = ws.Databases.Connections.Single();
            var tab = ws.OpenSqlQuery(connection, null, null);

            // Auto-commit on: an explicit BEGIN is followed, COMMIT ends it.
            tab.Sql = "begin; insert into notes values ('a');";
            await tab.RunAllCommand.ExecuteAsync(null);
            Assert.True(tab.InTransaction);
            tab.Sql = "commit";
            await tab.RunAllCommand.ExecuteAsync(null);
            Assert.False(tab.InTransaction);
            Assert.Equal(1, Exec(root, "select count(*) from notes"));

            connection.Settings = new DbConnectionSettings { AutoCommit = false };
            tab.Sql = "insert into notes values ('b')";
            await tab.RunAllCommand.ExecuteAsync(null);
            Assert.True(tab.InTransaction);
            Assert.Equal(1, Exec(root, "select count(*) from notes")); // not visible outside yet
            await tab.RollbackCommand.ExecuteAsync(null);
            Assert.False(tab.InTransaction);
            Assert.Equal(1, Exec(root, "select count(*) from notes"));

            tab.Sql = "insert into notes values ('c')";
            await tab.RunAllCommand.ExecuteAsync(null);
            await tab.CommitCommand.ExecuteAsync(null);
            Assert.False(tab.InTransaction);
            Assert.Equal(2, Exec(root, "select count(*) from notes"));
        }
        finally
        {
            Close(window);
            Delete(root);
        }
    });

    [Fact]
    public Task A_cut_result_runs_alone_to_page_through_all_its_rows() => Sta.Run(async () =>
    {
        var root = Generate();
        var (window, _, ws) = await Open(root);
        try
        {
            var tab = ws.OpenSqlQuery(ws.Databases.Connections.Single(), null, null);
            tab.Sql = "select * from items;\nselect count(*) from notes;";
            await tab.RunAllCommand.ExecuteAsync(null);
            Assert.False(tab.Results[0].HasMore); // cut: a statement followed it
            var cut = Assert.Single(tab.Messages, m => m.CanRunAlone);
            Assert.DoesNotContain(tab.Messages.Except([cut]), m => m.CanRunAlone);

            await tab.RunAloneCommand.ExecuteAsync(cut);
            var alone = Assert.Single(tab.Results);
            Assert.True(alone.HasMore); // pages, Fetch more reads on
            Assert.Equal(SqlQueryTabViewModel.PageSize, alone.RowCount);
        }
        finally
        {
            Close(window);
            Delete(root);
        }
    });
}
