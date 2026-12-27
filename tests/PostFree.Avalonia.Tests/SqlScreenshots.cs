using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using PostFree.Core.Sql;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The SQL client's screens rendered headlessly to PNGs (light and dark), for reviewing a visual change. Run on demand:
/// dotnet test --project tests/PostFree.Avalonia.Tests --filter-class "*SqlScreenshots" -- --explicit only
/// Images go to the temp folder's pf-sql-shots (printed in the test output).
/// </summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class SqlScreenshots
{
    static readonly string Out = Path.Combine(Path.GetTempPath(), "pf-sql-shots");

    static async Task Settle(int frames = 6)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    static async Task Until(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!done() && DateTime.UtcNow < until) await Settle(1);
    }

    static void Save(TopLevel top, string file)
    {
        using var frame = top.CaptureRenderedFrame()!;
        frame.Save(Path.Combine(Out, file), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    [Fact(Explicit = true)]
    public Task Capture() => Sta.Run(async () =>
    {
        Directory.CreateDirectory(Out);
        var root = Path.Combine(Path.GetTempPath(), "pf-sql-shots-ws-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Shop");
        var file = Path.Combine(root, "data", "shop.db");
        SqliteEngine.CreateFile(file);
        using (var c = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                create table customers (id integer primary key, name text not null, email text, country text, created_at text);
                create table orders (id integer primary key, customer_id integer references customers(id), total real, status text, items text, paid integer);
                create index orders_customer on orders(customer_id);
                with recursive n(i) as (select 1 union all select i + 1 from n where i < 300)
                insert into customers (name, email, country, created_at)
                select 'Customer ' || i, 'customer' || i || '@example.com', case i % 4 when 0 then 'LY' when 1 then 'DE' when 2 then 'FR' else null end,
                       datetime('2026-01-01', '+' || i || ' hours') from n;
                with recursive n(i) as (select 1 union all select i + 1 from n where i < 2500)
                insert into orders (customer_id, total, status, items, paid)
                select 1 + i % 300, round(i * 1.37, 2), case i % 3 when 0 then 'shipped' when 1 then 'pending' else 'cancelled' end,
                       '{"sku": "A-' || i || '", "qty": ' || (i % 5 + 1) || '}', i % 2 from n;
                """;
            cmd.ExecuteNonQuery();
        }
        var store = new WorkspaceStore(root);
        var group = new DbGroup { Name = "Local" };
        store.Save(group, store.DatabasesPath);
        store.Save(new DbConnectionModel { Name = "shop", Engine = DbEngine.Sqlite, File = "data/shop.db" }, group.Path);

        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1440, Height = 900 };
        window.Show();
        try
        {
            await Settle();
            await main.OpenRecentCommand.ExecuteAsync(root);
            var ws = main.Workspace!;
            await ws.Databases.WhenIdle;
            var panel = main.Find("View/Panels/Databases");
            panel.Command!.Execute(panel.Parameter);
            await Settle();

            async Task Both(TopLevel top, string name)
            {
                foreach (var (variant, suffix) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") })
                {
                    Application.Current!.RequestedThemeVariant = variant;
                    await Settle(10);
                    Save(top, $"{name}-{suffix}.png");
                }
                Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            }

            // Empty states: a query tab not run yet (its Results, Messages and Plan tabs).
            var tab = ws.OpenSqlQuery(ws.Databases.Connections.Single(), null, null);
            await Until(() => tab.Schema is not null);
            await Settle(10);
            await Both(window, "query-empty");
            tab.OutputTab = 1;
            await Settle(6);
            Save(window, "query-empty-messages.png");
            tab.OutputTab = 2;
            await Settle(6);
            Save(window, "query-empty-plan.png");
            tab.OutputTab = 0;
            tab.Sql = "select o.id, c.name, c.country, o.total, o.status, o.items, o.paid\nfrom orders o\njoin customers c on c.id = o.customer_id\nwhere o.total > 100\norder by o.total desc;";
            await tab.RunAllCommand.ExecuteAsync(null);
            await Settle(10);
            foreach (var (variant, name) in new[] { (ThemeVariant.Light, "light"), (ThemeVariant.Dark, "dark") })
            {
                Application.Current!.RequestedThemeVariant = variant;
                await Settle(10);
                Save(window, $"query-{name}.png");
            }
            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;

            // The context menus, opened as a right-click does.
            ContextMenu? opened = null;
            using (MenuBase.OpenedEvent.AddClassHandler<ContextMenu>((m, _) => opened = m))
            {
                async Task Menu(Visual over, Point at, string name)
                {
                    opened = null;
                    var p = over.TranslatePoint(at, window)!.Value;
                    window.MouseDown(p, Avalonia.Input.MouseButton.Right);
                    window.MouseUp(p, Avalonia.Input.MouseButton.Right);
                    await Until(() => opened is not null);
                    await Settle(10);
                    Save(TopLevel.GetTopLevel(opened!)!, name + ".png");
                    opened!.Close();
                    await Settle(4);
                }
                await Menu(window.GetVisualDescendants().OfType<CodeEditor>().First(e => e.IsEffectivelyVisible), new(120, 30), "menu-editor");
                await Menu(window.GetVisualDescendants().OfType<SqlGrid>().First(g => g.IsEffectivelyVisible), new(200, 60), "menu-grid");
                var pane = window.GetVisualDescendants().OfType<DatabasesPaneView>().FirstOrDefault();
                foreach (var kind in pane is null ? [] : new[] { DbNodeKind.Connection, DbNodeKind.Object })
                    if (pane!.GetVisualDescendants().OfType<ListBoxItem>().FirstOrDefault(i => i.IsEffectivelyVisible && (i.DataContext as DbNode)?.Kind == kind) is { } row)
                        await Menu(row, new(60, 8), "menu-explorer-" + kind);
            }

            tab.Sql = """
                select c.country, count(*) as orders, sum(o.total) as total
                from orders o
                join customers c on c.id = o.customer_id
                where o.status = 'shipped' and c.id in (select customer_id from orders where paid = 1)
                group by c.country
                order by total desc;
                """;
            tab.Caret = 5;
            await tab.ExplainCommand.ExecuteAsync(false);
            await Settle(10);
            Save(window, "plan-light.png");
            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            await Settle(10);
            Save(window, "plan-dark.png");
            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;

            tab.Sql = "begin;\nselect * from orders;\nupdate orders set status = status where id = 1;\nselect count(*) as n from customers;";
            await tab.RunAllCommand.ExecuteAsync(null);
            tab.OutputTab = 1;
            await Settle(10);
            Save(window, "query-messages.png");
            await tab.RollbackCommand.ExecuteAsync(null);

            // Narrow: the toolbar wraps, nothing overlaps.
            ws.SelectedTab = tab;
            window.Width = 900;
            await Settle(10);
            Save(window, "query-narrow.png");
            window.Width = 1440;

            ws.OpenTableData(ws.Databases.Connections.Single(), null, new DbObject(DbObjectKind.Table, "orders", "main"));
            await Settle(20);
            await Both(window, "data-editor");
            ws.OpenDbObject(ws.Databases.Connections.Single(), null, new DbObject(DbObjectKind.Table, "orders", "main"));
            await Settle(20);
            await Both(window, "object");

            var vm = new ConnectionDialogViewModel(ws.Databases, null, null);
            var dialog = new ConnectionDialog { DataContext = vm };
            dialog.Show();
            await Settle(10);
            await Both(dialog, "connection-dialog");
            vm.Engine = DbEngine.Sqlite;
            await Settle(10);
            Save(dialog, "connection-sqlite.png");
            vm.Engine = DbEngine.Postgres;
            dialog.FindControl<Expander>("Advanced")!.IsExpanded = true;
            await Settle(10);
            Save(dialog, "connection-advanced.png");
            dialog.Close();
            Console.WriteLine("Screenshots: " + Out);
        }
        finally
        {
            Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false);
            try { window.Close(); }
            finally { Ui.ShowDialogOverride = null; }
            SqliteConnection.ClearAllPools();
        }
    });
}
