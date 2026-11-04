using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using PostFree.Core.Sql;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>The explorer's database actions (new table with a UUID key, maintenance, backup, connection URL) and the EXPLAIN diagram.</summary>
[Collection(nameof(DatabasesTests))] // the static AppSettings.Current, Ui overrides and main windows
public sealed class DatabaseActionsTests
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

    [Fact]
    public Task New_table_template_maintenance_backup_and_url_work_on_sqlite() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-dbactions-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Actions");
        SqliteEngine.CreateFile(Path.Combine(root, "data", "app.db"));
        var store = new WorkspaceStore(root);
        store.Save(new DbConnectionModel { Name = "app", Engine = DbEngine.Sqlite, File = "data/app.db" }, store.DatabasesPath);
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await main.OpenRecentCommand.ExecuteAsync(root);
            var ws = main.Workspace!;
            await ws.Databases.WhenIdle;
            var db = ws.Databases;
            var node = db.Rows.Single(r => r.Kind == DbNodeKind.Connection);

            // New table: a template (not unsaved until edited) whose id is a UUID SQLite makes itself.
            db.NewTableCommand.Execute(node);
            var tab = Assert.IsType<SqlQueryTabViewModel>(ws.SelectedTab);
            Assert.Contains("CREATE TABLE new_table", tab.Sql, StringComparison.Ordinal);
            Assert.False(tab.IsDirty);
            tab.Sql += "\ninsert into new_table (name) values ('a'), ('b');\nselect id from new_table;";
            Assert.True(tab.IsDirty);
            await tab.RunAllCommand.ExecuteAsync(null);
            Assert.DoesNotContain(tab.Messages, m => m.IsError);
            var ids = Enumerable.Range(0, tab.Results[^1].RowCount).Select(i => (string)tab.Results[^1].Value(i, 0)!).ToList();
            Assert.Equal(2, ids.Distinct().Count());
            Assert.All(ids, id => Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", id));
            Assert.All(ids, id => Assert.True(Guid.TryParse(id, out _)));
            tab.IsDirty = false; // nothing to save at window close

            // Maintenance runs in a query tab, outside any transaction (auto-commit off doesn't wrap VACUUM).
            node.Connection!.Settings = new DbConnectionSettings { AutoCommit = false };
            await db.IntegrityCheckCommand.ExecuteAsync(node);
            var check = Assert.IsType<SqlQueryTabViewModel>(ws.SelectedTab);
            Assert.Equal("ok", check.Results.Single().Value(0, 0));
            Assert.False(check.InTransaction);
            await db.VacuumCommand.ExecuteAsync(node);
            Assert.DoesNotContain(Assert.IsType<SqlQueryTabViewModel>(ws.SelectedTab).Messages, m => m.IsError);

            // Backup: a consistent copy with the rows.
            var copy = Path.Combine(root, "backup.db");
            await db.BackUpAsync(node.Connection, copy);
            using (var c = new SqliteConnection($"Data Source={copy};Pooling=False"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "select count(*) from new_table";
                Assert.Equal(2L, cmd.ExecuteScalar());
            }

            Assert.StartsWith("sqlite:///", DatabasesViewModel.ConnectionUrl(db.Target(node.Connection), null), StringComparison.Ordinal);
            var pg = new SqlTarget(DbEngine.Postgres, "db.local", 6543, "app", "me", "s3cret", DbSslMode.Require, null, null, false);
            Assert.Equal("postgresql://me@db.local:6543/orders?sslmode=require", DatabasesViewModel.ConnectionUrl(pg, "orders")); // never the password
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

    static void Press(Control target, Key key) => target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });

    const string Plan = """
        [{"Plan": {"Node Type": "Hash Join", "Join Type": "Inner", "Startup Cost": 1, "Total Cost": 90, "Plan Rows": 100, "Actual Rows": 5000,
          "Actual Total Time": 40, "Actual Loops": 1, "Hash Cond": "(o.customer_id = c.id)",
          "Plans": [
            {"Node Type": "Seq Scan", "Relation Name": "orders", "Alias": "o", "Total Cost": 60, "Plan Rows": 2500, "Actual Rows": 2500, "Actual Total Time": 30, "Actual Loops": 1},
            {"Node Type": "Hash", "Total Cost": 20, "Plan Rows": 300, "Actual Rows": 300, "Actual Total Time": 4, "Actual Loops": 1,
             "Plans": [{"Node Type": "Seq Scan", "Relation Name": "customers", "Alias": "c", "Total Cost": 15, "Plan Rows": 300, "Actual Rows": 300, "Actual Total Time": 3, "Actual Loops": 1}]}
          ]},
          "Planning Time": 0.2, "Execution Time": 41}]
        """;

    [Fact]
    public Task Explain_diagram_lays_out_left_to_right_and_selects_by_click_and_arrows() => Sta.Run(async () =>
    {
        var plan = ExplainPlan.FromPostgresJson(Plan);
        var diagram = new ExplainDiagram { Root = plan.Root, Width = 1000, Height = 500 };
        var window = new Window { Content = diagram, Width = 1000, Height = 500 };
        window.Show();
        await Settle(4);

        // The hottest node is the orders scan (30 of 41 ms); the root is to the right of its inputs.
        var scan = plan.Root.Children[0];
        Assert.Same(scan, plan.Root.DepthFirst().MaxBy(n => n.Heat));
        using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);

        // Click the left-most column (the deepest scan, customers) and walk with the arrows.
        diagram.SelectedNode = plan.Root;

        Press(diagram, Key.Left);
        Assert.Same(scan, diagram.SelectedNode);
        Press(diagram, Key.Down);
        Assert.Same(plan.Root.Children[1], diagram.SelectedNode);
        Press(diagram, Key.Left);
        Assert.Equal("Seq Scan on customers c", diagram.SelectedNode!.Title);
        Press(diagram, Key.Right);
        Press(diagram, Key.Right);
        Assert.Same(plan.Root, diagram.SelectedNode);

        diagram.Fit(); // the whole plan in view
        await Settle(2);
        var customers = plan.Root.Children[1].Children[0];
        var card = diagram.ScreenRectOf(customers)!.Value;
        Assert.True(card.Right < diagram.ScreenRectOf(plan.Root)!.Value.Left); // inputs to the left of what they feed
        Assert.True(card.X >= 0 && card.Bottom <= 500); // Fit: everything in view
        window.MouseDown(card.Center, MouseButton.Left);
        window.MouseUp(card.Center, MouseButton.Left);
        await Settle(2);
        Assert.Same(customers, diagram.SelectedNode);

        // Drag the root card down: it moves (its arrows follow), gets selected, and Reset layout puts it back.
        var rootCard = diagram.ScreenRectOf(plan.Root)!.Value;
        window.MouseDown(rootCard.Center, MouseButton.Left);
        window.MouseMove(rootCard.Center + new Point(0, 40), RawInputModifiers.LeftMouseButton);
        window.MouseMove(rootCard.Center + new Point(0, 80), RawInputModifiers.LeftMouseButton);
        window.MouseUp(rootCard.Center + new Point(0, 80), MouseButton.Left);
        await Settle(2);
        Assert.True(diagram.HasMovedNodes);
        Assert.Same(plan.Root, diagram.SelectedNode);
        Assert.InRange(diagram.ScreenRectOf(plan.Root)!.Value.Y - rootCard.Y, 70, 90);
        Assert.Equal(card, diagram.ScreenRectOf(customers)); // the others stay
        using (var frame = window.CaptureRenderedFrame()) Assert.NotNull(frame);
        diagram.ResetLayout();
        Assert.False(diagram.HasMovedNodes);
        Assert.Equal(rootCard, diagram.ScreenRectOf(plan.Root));
        window.Close();
    });
}
