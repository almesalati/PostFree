using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Sql;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>The script library's SQL scripts in the Databases sidebar, keeping their connection when saved, and errors underlined in the editor.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class SqlScriptsTests
{
    [Fact]
    public Task Sql_scripts_show_in_the_databases_sidebar_keep_their_connection_and_underline_errors() => Sta.Run(async () =>
    {
        var (root, connection) = Generate();
        var store = new WorkspaceStore(root);
        var script = new SavedQuery { ConnectionId = connection.Id, Sql = "select 1;\nselect name, nope from people;" };
        store.SaveScript("reports/daily.sql", Encoding.UTF8.GetString(WorkspaceStore.QueryBytes(script)));
        var (window, _, ws) = await Open(root);
        Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
        try
        {
            var db = ws.Databases;
            await ws.Scripts.WhenIdle;
            await db.WhenIdle;
            await Settle();

            // The sidebar lists the library's SQL scripts under one row, in their folders; opening one binds it to its connection.
            var library = db.Rows.Single(r => r is { Kind: DbNodeKind.Library, IsScriptFolder: false });
            var folder = db.Rows.Single(r => r.IsScriptFolder);
            var row = db.Rows.Single(r => r.Kind == DbNodeKind.Script);
            Assert.Equal(("daily", "reports", folder, library), (row.Name, folder.Name, row.Parent, folder.Parent));
            await db.ToggleCommand.ExecuteAsync(library);
            Assert.DoesNotContain(db.Rows, r => r.Kind == DbNodeKind.Script);
            await db.ToggleCommand.ExecuteAsync(library);
            await db.ActivateCommand.ExecuteAsync(db.Rows.Single(r => r.Kind == DbNodeKind.Script));
            var tab = Assert.IsType<SqlQueryTabViewModel>(ws.SelectedTab);
            Assert.Equal(connection.Id, tab.Connection?.Id);

            // An error is underlined where SQLite says (the missing column), with its message; editing clears it.
            var view = new SqlQueryView { DataContext = tab };
            var host = new Window { Content = view, Width = 900, Height = 600 };
            host.Show();
            await tab.RunAllCommand.ExecuteAsync(null);
            await Until(() => !tab.IsRunning, "the run");
            Assert.Equal((tab.Sql.IndexOf("nope", StringComparison.Ordinal), 4), (tab.ErrorAt, tab.ErrorLength));
            Assert.Contains("no such column: nope", tab.ErrorText);
            using (var frame = host.CaptureRenderedFrame()) Assert.NotNull(frame);
            var editor = view.FindControl<CodeEditor>("Editor")!;
            editor.Document.Insert(0, " ");
            Assert.Null(tab.ErrorAt);
            host.Close();

            // A tab still waiting for its connection (opened before the connections were read) saves the one it had.
            var waiting = new SqlQueryTabViewModel(ws, null, null, tab.Saved) { PendingConnectionId = connection.Id };
            ws.Tabs.Add(waiting);
            waiting.Connection = null; // as if never found
            waiting.Sql = "select 2;";
            await waiting.SaveQueryCommand.ExecuteAsync(null);
            var saved = WorkspaceStore.ParseQuery(File.ReadAllText(store.ScriptFullPath("reports/daily.sql")));
            Assert.Equal(("select 2;", connection.Id), (saved.Sql, saved.ConnectionId));
        }
        finally
        {
            Ui.ContentDialogOverride = null;
            Close(window, root);
        }
    });

    [Fact]
    public Task Saving_a_script_keeps_the_connection_picked_in_its_tab() => Sta.Run(async () =>
    {
        var (root, connection) = Generate();
        var store = new WorkspaceStore(root);
        store.SaveScript("daily.sql", Encoding.UTF8.GetString(WorkspaceStore.QueryBytes(new SavedQuery { ConnectionId = connection.Id, Sql = "select 1;" })));
        var (window, _, ws) = await Open(root);
        try
        {
            await ws.Scripts.WhenIdle;
            await ws.Databases.WhenIdle;
            await ws.OpenSqlScriptAsync("daily.sql");
            var tab = Assert.IsType<SqlQueryTabViewModel>(ws.SelectedTab);
            var view = new SqlQueryView { DataContext = tab }; // the connection picker is bound
            var host = new Window { Content = view, Width = 900, Height = 600 };
            host.Show();
            await Settle();
            Assert.Equal(connection.Id, tab.Connection?.Id);

            for (var i = 0; i < 2; i++) // each save re-reads the connections: the picker must keep its pick through both
            {
                tab.Sql = $"select {i + 2};";
                await tab.SaveQueryCommand.ExecuteAsync(null);
                await ws.Databases.WhenIdle;
                await ws.Scripts.WhenIdle;
                await Settle();
                Assert.Equal(connection.Id, tab.Connection?.Id);
            }
            Assert.Equal(connection.Id, WorkspaceStore.ParseQuery(File.ReadAllText(store.ScriptFullPath("daily.sql"))).ConnectionId);
            host.Close();
        }
        finally { Close(window, root); }
    });
}
