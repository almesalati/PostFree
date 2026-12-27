using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Sql;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>A query tab keeps the connection and database it works on, in the pickers too: through saves, re-reads, restarts, a renamed
/// query, a connection that goes away for a moment, and a server that can't be reached.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class SqlConnectionStateTests
{
    static ComboBox Picker(Control view, string name) => view.GetVisualDescendants().OfType<ComboBox>().Single(c => AutomationProperties.GetName(c) == name);

    static (Window Host, SqlQueryView View) Show(SqlQueryTabViewModel tab)
    {
        var view = new SqlQueryView { DataContext = tab };
        var host = new Window { Content = view, Width = 1000, Height = 600 };
        host.Show();
        return (host, view);
    }

    static async Task Idle(WorkspaceViewModel ws)
    {
        await ws.Databases.WhenIdle;
        await ws.Scripts.WhenIdle;
        await Settle();
    }

    [Fact]
    public Task The_pickers_keep_showing_the_connection_and_database_through_saves() => Sta.Run(async () =>
    {
        var (root, _) = Generate();
        var store = new WorkspaceStore(root);
        // Nothing listens there: the list of databases never loads.
        var pg = new DbConnectionModel { Name = "server", Engine = DbEngine.Postgres, Host = "127.0.0.1", Port = 1, Database = "postgres", Username = "u" };
        store.Save(pg, store.DatabasesPath);
        store.SaveScript("daily.sql", "select 1;\n"); // no header: no connection of its own
        var (window, _, ws) = await Open(root);
        try
        {
            await Idle(ws);
            await ws.OpenSqlScriptAsync("daily.sql");
            var tab = Assert.IsType<SqlQueryTabViewModel>(ws.SelectedTab);
            var (host, view) = Show(tab);
            await Settle();
            tab.PickedConnection = ws.Databases.Connections.Single(c => c.Id == pg.Id);
            await Settle();
            Assert.Equal("postgres", tab.Database);
            tab.Database = "orders";
            await Settle();
            for (var i = 0; i < 2; i++)
            {
                tab.Sql = $"select {i + 2};";
                await tab.SaveQueryCommand.ExecuteAsync(null);
                await Idle(ws);
                Assert.Equal((pg.Id, "orders"), (tab.Connection!.Id, tab.Database));
                Assert.Equal(pg.Id, (Picker(view, "Connection").SelectedItem as DbConnectionModel)?.Id);
                Assert.Equal("orders", Picker(view, "Database").SelectedItem);
            }
            var saved = WorkspaceStore.ParseQuery(File.ReadAllText(store.ScriptFullPath("daily.sql")));
            Assert.Equal((pg.Id, "orders"), (saved.ConnectionId, saved.Database));

            // The connection itself is edited: new objects, the same pick.
            var edited = DatabasesViewModel.Clone(tab.Connection!);
            edited.Name = "renamed";
            await ws.Databases.SaveConnectionAsync(edited, null, null, false);
            await Idle(ws);
            Assert.Equal(("renamed", "orders"), (tab.Connection!.Name, tab.Database));
            Assert.Equal("renamed", (Picker(view, "Connection").SelectedItem as DbConnectionModel)?.Name);

            // Another one is added: a new list, the same pick.
            await ws.Databases.SaveConnectionAsync(new DbConnectionModel { Name = "added", Engine = DbEngine.Sqlite, File = "data/shop.db" }, null, null, false);
            await Idle(ws);
            Assert.Equal((pg.Id, "orders"), ((Picker(view, "Connection").SelectedItem as DbConnectionModel)?.Id, Picker(view, "Database").SelectedItem));
            host.Close();
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task A_connection_that_goes_away_and_comes_back_is_picked_again() => Sta.Run(async () =>
    {
        var (root, connection) = Generate();
        var (window, _, ws) = await Open(root);
        try
        {
            await Idle(ws);
            var tab = ws.OpenSqlQuery(ws.Databases.Connections.Single(), null, null);
            var (host, view) = Show(tab);
            var file = tab.Connection!.Path;
            var bytes = File.ReadAllBytes(file);
            File.Delete(file); // another branch checked out
            await ws.Databases.ReloadAsync();
            await Settle();
            Assert.Null(tab.Connection);
            File.WriteAllBytes(file, bytes);
            await ws.Databases.ReloadAsync();
            await Settle();
            Assert.Equal(connection.Id, tab.Connection?.Id);
            Assert.Equal(connection.Id, (Picker(view, "Connection").SelectedItem as DbConnectionModel)?.Id);
            host.Close();
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task An_unsaved_pick_in_a_script_survives_a_restart() => Sta.Run(async () =>
    {
        var (root, _) = Generate();
        var store = new WorkspaceStore(root);
        var other = new DbConnectionModel { Name = "other", Engine = DbEngine.Sqlite, File = "data/shop.db", Seq = 5 };
        store.Save(other, store.DatabasesPath);
        store.SaveScript("daily.sql", "select 1;\n");
        var (window, _, ws) = await Open(root);
        await Idle(ws);
        await ws.OpenSqlScriptAsync("daily.sql");
        var tab = Assert.IsType<SqlQueryTabViewModel>(ws.SelectedTab);
        tab.PickedConnection = ws.Databases.Connections.Single(c => c.Id == other.Id);
        window.Close();
        try
        {
            (window, _, ws) = await Open(root);
            await Until(() => ws.Tabs.OfType<SqlQueryTabViewModel>().Any(t => t.Connection is not null), "the restored script");
            tab = ws.Tabs.OfType<SqlQueryTabViewModel>().Single();
            Assert.Equal(other.Id, tab.Connection!.Id);
            Assert.Same(tab, ws.SelectedTab); // in front, as when the app closed

            // Closed and reopened (Ctrl+Shift+T), still not saved.
            var main = (MainViewModel)window.DataContext!;
            await ws.CloseTabAsync(tab);
            Assert.Empty(ws.Tabs.OfType<SqlQueryTabViewModel>());
            main.ReopenClosedTabCommand.Execute(null);
            await Until(() => ws.SelectedTab is SqlQueryTabViewModel { Connection: not null }, "the reopened script");
            tab = (SqlQueryTabViewModel)ws.SelectedTab!;
            Assert.Equal(other.Id, tab.Connection!.Id);

            // A new query goes on where the user is.
            main.NewSqlQueryCommand.Execute(null);
            Assert.Equal(other.Id, ((SqlQueryTabViewModel)ws.SelectedTab!).Connection!.Id);

            // Saved: the file has the pick, and what it says counts again.
            await tab.SaveQueryCommand.ExecuteAsync(null);
            Assert.Equal(other.Id, WorkspaceStore.ParseQuery(File.ReadAllText(store.ScriptFullPath("daily.sql"))).ConnectionId);
            Assert.Null(ws.State.CurrentValue(PostFree.Core.Http.LocalState.SqlTargetScope, "daily.sql"));
        }
        finally { Close(window, root); }
    });

    [Fact]
    public void Line_endings_are_not_an_edit()
    {
        Assert.True(SqlQueryTabViewModel.SameText("a\r\nb\r\n", "a\nb\n"));
        Assert.True(SqlQueryTabViewModel.SameText("", ""));
        Assert.False(SqlQueryTabViewModel.SameText("a\r\n", "a"));
        Assert.False(SqlQueryTabViewModel.SameText("a\rb", "ab"));
        Assert.False(SqlQueryTabViewModel.SameText("ab", "a"));
    }

    [Fact]
    public Task Formatting_and_the_history_can_be_undone() => Sta.Run(async () =>
    {
        var (root, _) = Generate();
        var (window, _, ws) = await Open(root);
        try
        {
            await Idle(ws);
            var tab = ws.OpenSqlQuery(null, null, null);
            var (host, view) = Show(tab);
            var editor = view.GetVisualDescendants().OfType<CodeEditor>().First();
            tab.Sql = "select 1";
            tab.FormatCommand.Execute(null);
            Assert.Equal("SELECT 1;", tab.Sql);
            tab.UseHistoryCommand.Execute(new SqlHistoryEntry(DateTimeOffset.Now, tab.Connection!.Id, null, "select 2", 1, 1, null));
            Assert.Equal("select 2", tab.Sql);
            editor.Undo();
            Assert.Equal("SELECT 1;", tab.Sql);
            editor.Undo();
            Assert.Equal("select 1", tab.Sql);
            host.Close();
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task A_saved_query_never_opens_on_another_connection_and_follows_a_rename() => Sta.Run(async () =>
    {
        var (root, connection) = Generate();
        var store = new WorkspaceStore(root);
        store.Save(new SavedQuery { Name = "lost", ConnectionId = Guid.NewGuid(), Sql = "delete from people" }, store.DatabasesPath);
        store.Save(new SavedQuery { Name = "mine", ConnectionId = connection.Id, Sql = "select 1" }, store.DatabasesPath);
        var (window, _, ws) = await Open(root);
        try
        {
            await Idle(ws);
            SavedQuery Query(string name) => ws.Databases.Tree.AllQueries().Single(q => q.Name == name);
            var lost = ws.OpenSqlQuery(null, null, Query("lost"));
            Assert.Null(lost.Connection); // its connection is gone: not run on whichever comes first
            lost.Sql += " where id = 1";
            await lost.SaveQueryCommand.ExecuteAsync(null);
            Assert.NotNull(Query("lost").ConnectionId);

            var tab = ws.OpenSqlQuery(ws.Databases.Connections.Single(), null, Query("mine"));
            store.Save(new SavedQuery { Id = Query("mine").Id, Name = "renamed", ConnectionId = connection.Id, Sql = "select 1", Path = Query("mine").Path }, store.DatabasesPath);
            await ws.Databases.ReloadAsync();
            Assert.Equal("renamed", tab.Title);
            tab.Sql = "select 2";
            await tab.SaveQueryCommand.ExecuteAsync(null);
            Assert.Equal("select 2", Query("renamed").Sql);
            Assert.Equal(2, ws.Databases.Tree.AllQueries().Count()); // no second file under the old name
            Assert.Equal(2, Directory.GetFiles(store.DatabasesPath, "*.sql").Length);

            // Windows line endings (pasted text): saved is saved.
            tab.Sql = "select 3,\r\n  4";
            await tab.SaveQueryCommand.ExecuteAsync(null);
            await Idle(ws);
            Assert.False(tab.IsDirty);
        }
        finally { Close(window, root); }
    });
}
