using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using PostFree.Core.Sql;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>"Load full value" on a query result: a capped cell read again by its row's key, from the grid's menu or the value viewer; a computed column says why it can't.</summary>
[Collection(nameof(DatabasesTests))] // sets the static AppSettings.Current and shows a main window
public sealed class SqlQueryFullValueTests
{
    static readonly string Big = new string('x', SqlTypes.CellCap) + "the end";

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
            Assert.True(DateTime.UtcNow < until, $"Timed out waiting for {what}");
            await Settle(1);
            await Task.Delay(20);
        }
    }

    [Fact]
    public Task A_capped_cell_loads_whole_by_its_key_and_a_computed_one_says_why_not() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-full-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Full values");
        var file = Path.Combine(root, "data", "docs.db");
        SqliteEngine.CreateFile(file);
        using (var c = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "create table docs (id integer primary key, body text); insert into docs values (1, $big), (2, 'short');";
            cmd.Parameters.AddWithValue("$big", Big);
            cmd.ExecuteNonQuery();
        }
        var store = new WorkspaceStore(root);
        store.Save(new DbConnectionModel { Name = "docs", Engine = DbEngine.Sqlite, File = "data/docs.db" }, store.DatabasesPath);

        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await Settle();
            await main.OpenRecentCommand.ExecuteAsync(root);
            var ws = main.Workspace!;
            await ws.Databases.WhenIdle;
            var tab = ws.OpenSqlQuery(ws.Databases.Connections.Single(), null, null);
            tab.Sql = "select body, upper(body) as shout, id from docs order by id";
            await tab.RunAllCommand.ExecuteAsync(null);
            await Until(() => !tab.IsRunning && tab.Results.Count == 1, "the run");
            var result = tab.Results[0];
            Assert.IsType<SqlTruncated>(result.Value(0, 0));
            Assert.True(result.CanLoadFull(0, 0));
            Assert.False(result.CanLoadFull(1, 0)); // short values are whole already

            // The grid's menu: read again off the UI thread, kept in the result (copy and export get it too).
            await result.LoadFullAsync(0, 0);
            Assert.Equal(Big, result.Value(0, 0));
            Assert.Equal(Big, SqlGridCopy.Cell(result, 0, 0));

            // The viewer of a computed column says why it can't load the rest.
            result.Open(0, 1);
            await Settle();
            var shown = (Dictionary<object, Window>)typeof(Ui).GetField("Shown", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            var viewer = shown.Values.OfType<CellViewerWindow>().Single();
            var vm = (CellViewerViewModel)viewer.DataContext!;
            Assert.True(vm.IsTruncated);
            Assert.False(vm.CanLoadFull);
            Assert.Equal(SqlFullValues.ComputedReason, vm.FullValueNote);
            viewer.Close();

            // The viewer of a table column loads it whole (a fresh run: the cell is capped again).
            tab.Sql = "select id, body from docs where id = 1";
            await tab.RunAllCommand.ExecuteAsync(null);
            await Until(() => !tab.IsRunning && tab.Results.Count == 1 && tab.Results[0].RowCount == 1, "the second run");
            result = tab.Results[0];
            result.Open(0, 1);
            await Settle();
            vm = (CellViewerViewModel)shown.Values.OfType<CellViewerWindow>().Single().DataContext!;
            Assert.True(vm.CanLoadFull);
            Assert.Null(vm.FullValueNote);
            await vm.LoadFullCommand.ExecuteAsync(null);
            Assert.Null(vm.Error);
            Assert.False(vm.IsTruncated);
            Assert.EndsWith("the end", vm.Text);
            Assert.Equal(Big, result.Value(0, 1));
            foreach (var w in shown.Values.ToList()) w.Close();
        }
        finally
        {
            Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false);
            try { window.Close(); }
            finally { Ui.ShowDialogOverride = null; }
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });
}
