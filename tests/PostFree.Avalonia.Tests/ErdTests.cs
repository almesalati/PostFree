using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using PostFree.Core.Erd;
using PostFree.Core.Sql;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The diagram designer end to end on a SQLite file: open from the explorer, select and drag, draw a foreign key with the mouse,
/// undo and redo, the generated migration applied, a model-first diagram's DDL, session restore, and a 500-table pan/zoom bound.
/// </summary>
[Collection(nameof(DatabasesTests))]
public sealed class ErdTests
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

    static async Task Until(Func<bool> done, string what, int seconds = 20)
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

    static (string Root, DbGroup Group) Generate()
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-erd-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Diagrams");
        var file = Path.Combine(root, "data", "shop.db");
        SqliteEngine.CreateFile(file);
        using (var c = new SqliteConnection($"Data Source={file};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                create table customer (id integer primary key, email text not null unique);
                create table orders (id integer primary key, customer_id integer references customer(id), total real);
                create table product (id integer primary key, name text not null);
                create table line (id integer primary key, order_id integer references orders(id), product_id integer, qty integer);
                insert into customer (email) values ('a@x.io');
                insert into orders (customer_id, total) values (1, 10);
                insert into product (name) values ('pen');
                insert into line (order_id, product_id, qty) values (1, 1, 3);
                """;
            cmd.ExecuteNonQuery();
        }
        var store = new WorkspaceStore(root);
        var group = new DbGroup { Name = "Local" };
        store.Save(group, store.DatabasesPath);
        store.Save(new DbConnectionModel { Name = "shop", Engine = DbEngine.Sqlite, File = "data/shop.db" }, group.Path);
        return (root, group);
    }

    static async Task<(MainWindow Window, MainViewModel Main, WorkspaceViewModel Ws)> Open(string root)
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

    static void Close(Window window)
    {
        Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false);
        try { window.Close(); }
        finally { Ui.ShowDialogOverride = null; }
        SqliteConnection.ClearAllPools();
    }

    static void Delete(string root)
    {
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static ErdCanvas CanvasOf(Window window) => window.GetVisualDescendants().OfType<ErdCanvas>().Single(c => c.IsEffectivelyVisible);

    /// <summary>A canvas (world) point in window coordinates.</summary>
    static Point At(Window window, ErdCanvas canvas, double x, double y) =>
        canvas.TranslatePoint(new Point(x * canvas.Zoom + canvas.Pan.X, y * canvas.Zoom + canvas.Pan.Y), window)!.Value;

    [Fact]
    public Task Opens_from_the_explorer_moves_draws_a_relationship_undoes_and_applies() => Sta.Run(async () =>
    {
        var (root, _) = Generate();
        var (window, main, ws) = await Open(root);
        try
        {
            var db = ws.Databases;
            var conn = db.Rows.Single(r => r.Kind == DbNodeKind.Connection);
            Assert.True(conn.CanDiagram);
            // Sibling folders loaded: the explorer rebuild after the diagram is saved once crashed on their keys (all the connection's id).
            await db.ToggleCommand.ExecuteAsync(conn);
            var folders = db.Rows.Where(r => r.Kind == DbNodeKind.Folder).ToList();
            Assert.True(folders.Count >= 2, $"{folders.Count} folders");
            foreach (var f in folders) await db.ToggleCommand.ExecuteAsync(f);
            Assert.Equal(folders.Count, folders.Select(f => f.Key).Distinct().Count());
            await db.OpenDiagramCommand.ExecuteAsync(conn);
            var tab = Assert.IsType<ErdTabViewModel>(ws.SelectedTab);
            await Until(() => tab.Scene is { Nodes.Count: 4 }, "the diagram");
            Assert.Equal(2, tab.Scene!.Edges.Count);
            await Until(() => File.Exists(Path.Combine(root, "databases", "Local", "shop.erd.json")), "the diagram file");
            await Until(() => db.Rows.Any(r => r is { Kind: DbNodeKind.Diagram, Name: "shop" }), "the explorer row");
            await db.OpenDiagramCommand.ExecuteAsync(conn); // again: the same tab and file
            Assert.Single(ws.Tabs.OfType<ErdTabViewModel>());
            Assert.Single(db.Tree.AllDiagrams());

            await Settle(6);
            var canvas = CanvasOf(window);
            canvas.Fit();
            await Settle();
            Assert.True(canvas.Zoom >= ErdCanvas.ColumnsZoom, $"zoom {canvas.Zoom}");

            // Draw a foreign key: from line.product_id's dot onto product.id.
            var line = tab.Scene.Find("line")!;
            var product = tab.Scene.Find("product")!;
            var from = At(window, canvas, line.X + line.Width - 9, line.PortY("product_id"));
            var to = At(window, canvas, product.X + 30, product.PortY("id"));
            window.MouseMove(from);
            await Settle(1);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Vector(20, 0));
            window.MouseMove(to);
            window.MouseUp(to, MouseButton.Left);
            Assert.True(tab.HasDesign, $"no relationship drawn from {from} to {to} (line at {line.X},{line.Y} {line.Width}x{line.Height}, zoom {canvas.Zoom}, pan {canvas.Pan})");
            await Until(() => tab.Scene!.Edges.Count == 3, "the new relationship");
            Assert.True(tab.HasDesign);
            Assert.Contains(tab.Model.Find("line")!.ForeignKeys, f => f is { RefTable: "product", Columns: ["product_id"] });
            tab.Undo();
            await Until(() => tab.Scene!.Edges.Count == 2, "the undone relationship");
            Assert.False(tab.HasDesign);
            tab.Redo();
            await Until(() => tab.Scene!.Edges.Count == 3, "the redone relationship");

            // Click selects; drag moves (snapped to the grid); undo puts it back, redo moves it again.
            product = tab.Scene!.Find("product")!;
            var (x0, y0) = (product.X, product.Y);
            var grab = At(window, canvas, product.X + 40, product.Y + 12);
            window.MouseMove(grab);
            window.MouseDown(grab, MouseButton.Left);
            window.MouseMove(grab + new Vector(60, 0));
            window.MouseMove(grab + new Vector(120 * canvas.Zoom, 40 * canvas.Zoom));
            window.MouseUp(grab + new Vector(120 * canvas.Zoom, 40 * canvas.Zoom), MouseButton.Left);
            await Settle();
            Assert.Equal(["product"], tab.SelectedKeys);
            Assert.Equal((x0 + 120, y0 + 40), (product.X, product.Y));
            tab.Undo();
            Assert.Equal((x0, y0), (product.X, product.Y));
            tab.Redo();
            Assert.Equal((x0 + 120, y0 + 40), (product.X, product.Y));
            Assert.NotNull(tab.Editor);
            Assert.Equal("product", tab.Editor!.Name);

            // A moved table keeps its place through the design's rebuilds.
            var scene = tab.Scene;
            tab.Editor.Comment = "Things we sell";
            await Until(() => tab.Scene != scene, "the rebuilt scene");
            Assert.Equal((x0 + 120, y0 + 40), (tab.Scene!.Find("product")!.X, tab.Scene.Find("product")!.Y));

            // Changes → SQL: SQLite rebuilds line with the new foreign key; applied in one transaction.
            await tab.ReviewChangesCommand.ExecuteAsync(null);
            Assert.True(tab.IsScriptOpen);
            Assert.Contains("CREATE TABLE _pf_new_line", tab.ScriptText);
            Assert.Contains("FOREIGN KEY (product_id) REFERENCES product (id)", tab.ScriptText);
            Assert.Contains("INSERT INTO _pf_new_line (id, order_id, product_id, qty) SELECT id, order_id, product_id, qty FROM line", tab.ScriptText);
            Assert.True(tab.CanApply);
            await tab.ApplyChangesCommand.ExecuteAsync(null);
            await Until(() => !tab.HasDesign && tab.Live?.Find("line")?.ForeignKeys.Count == 2, "the applied migration");
            Assert.False(tab.CanUndo);
            Assert.Equal(3, tab.Scene!.Edges.Count);

            // Explorer rename follows into the open tab.
            Assert.Equal("shop", tab.Title);
        }
        finally
        {
            Close(window);
            Delete(root);
        }
    });

    [Fact]
    public Task Model_first_diagram_designs_uuid_keys_writes_ddl_and_comes_back_with_the_session() => Sta.Run(async () =>
    {
        var (root, group) = Generate();
        var store = new WorkspaceStore(root);
        var diagram = new ErdDiagram { Name = "Blog", Model = new ErdModel() };
        store.Save(diagram, group.Path);
        var (window, main, ws) = await Open(root);
        try
        {
            var node = ws.Databases.Rows.Single(r => r.Kind == DbNodeKind.Diagram);
            Assert.Equal("PostgreSQL model", node.Detail);
            await ws.Databases.ActivateCommand.ExecuteAsync(node);
            var tab = Assert.IsType<ErdTabViewModel>(ws.SelectedTab);
            await Until(() => tab.Scene is not null, "the empty diagram");
            Assert.True(tab.IsModelFirst && tab.CanEdit);

            tab.AddTable(0, 0);
            tab.AddTable(400, 0);
            await Until(() => tab.Scene!.Nodes.Count == 2, "two tables");
            Assert.Equal(["public.new_table", "public.new_table_2"], tab.Model.Tables.Select(t => t.Key).Order());
            Assert.Equal((400, 0), ((int)tab.Scene!.Find("public.new_table_2")!.X, (int)tab.Scene.Find("public.new_table_2")!.Y));
            tab.SelectKey("public.new_table");
            tab.Editor!.Name = "author";
            await Settle();
            Assert.Equal("public.author", tab.Editor!.Key);
            tab.UuidKey(null);
            tab.SelectKey("public.new_table_2");
            tab.Editor!.Name = "post";
            tab.Editor.AddColumnCommand.Execute(null);
            tab.Editor.Columns[^1].Name = "author_id";
            await Until(() => tab.Scene!.Find("public.post") is not null, "the renamed table");
            Assert.Null(tab.Connect("public.post", "author_id", "public.author", null));
            Assert.Equal("uuid", tab.Model.Find("public.post")!.Column("author_id")!.Type);

            await tab.ReviewChangesCommand.ExecuteAsync(null);
            Assert.Contains("id uuid NOT NULL DEFAULT gen_random_uuid()", tab.ScriptText);
            Assert.Contains("ADD CONSTRAINT fk_post_author_id FOREIGN KEY (author_id) REFERENCES public.author (id)", tab.ScriptText);
            Assert.False(tab.CanApply); // no database to apply to
            tab.TargetEngine = 1; // SQLite
            tab.SelectKey("public.author");
            tab.UuidKey("text");
            await tab.ReviewChangesCommand.ExecuteAsync(null);
            Assert.Contains("randomblob", tab.ScriptText);
            Assert.Contains("FOREIGN KEY (author_id) REFERENCES author (id)", tab.ScriptText);

            // Notes and areas are part of the file; the tab comes back with the session.
            tab.AddNote(0, 300, "Drafts are private");
            await tab.SaveNowAsync();
            await ws.Databases.WhenIdle;
            var saved = File.ReadAllText(Path.Combine(group.Path, "Blog.erd.json"));
            Assert.Contains("\"engine\": \"Sqlite\"", saved);
            Assert.Contains("Drafts are private", saved);
            Assert.Contains("\"table\": \"public.author\"", saved);
            Assert.Contains(ws.CaptureSession().Tabs, t => t.Kind == "sql-erd" && t.Id == diagram.Id);
            Close(window);

            (window, main, ws) = await Open(root);
            var restored = Assert.Single(ws.Tabs.OfType<ErdTabViewModel>());
            await Until(() => restored.Scene is { Nodes.Count: 2 }, "the restored diagram");
            Assert.Equal(("Blog", diagram.Id), (restored.Title, restored.DiagramId));
            Assert.Single(restored.Notes);

            // A teammate's version arrives (realtime): the open tab takes it.
            var remote = File.ReadAllText(Path.Combine(group.Path, "Blog.erd.json")).Replace("Drafts are private", "Drafts are shared");
            Assert.True(ws.ApplyRemoteChange("databases/Local/Blog.erd.json", remote));
            await Until(() => restored.Notes.Count == 1 && restored.Notes[0].Text == "Drafts are shared", "the remote change");
            Assert.False(restored.CanUndo);
            Assert.True(ws.ApplyRemoteDelete("databases/Local/Blog.erd.json"));
            await Until(() => !ws.Tabs.OfType<ErdTabViewModel>().Any(), "the tab of the deleted diagram to close");
        }
        finally
        {
            Close(window);
            Delete(root);
        }
    });

    /// <summary>500 tables with 10 columns each and ~450 relationships.</summary>
    static ErdModel Big()
    {
        var rnd = new Random(3);
        var model = new ErdModel();
        for (var i = 0; i < 500; i++)
        {
            var t = new ErdTable { Schema = i % 4 == 0 ? "audit" : "public", Name = $"table_{i:D3}" };
            t.Columns.Add(new ErdColumn { Name = "id", Type = "bigint", PrimaryKey = true, NotNull = true });
            for (var k = 0; k < 9; k++) t.Columns.Add(new ErdColumn { Name = $"column_{k}", Type = k % 2 == 0 ? "text" : "timestamptz", NotNull = k % 3 == 0 });
            if (i > 0 && i % 9 != 4)
            {
                var parent = model.Tables[rnd.Next(0, i)];
                t.Columns[1].Type = "bigint";
                t.ForeignKeys.Add(new ErdForeignKey { Name = $"fk_{i}", Columns = [t.Columns[1].Name], RefSchema = parent.Schema, RefTable = parent.Name, RefColumns = ["id"] });
            }
            model.Tables.Add(t);
        }
        return model;
    }

    static double Median(List<double> values) => values.Order().ElementAt(values.Count / 2);

    [Fact]
    public Task Five_hundred_tables_lay_out_off_the_ui_thread_and_pan_and_zoom_within_bounds() => Sta.Run(async () =>
    {
        var (root, group) = Generate();
        new WorkspaceStore(root).Save(new ErdDiagram { Name = "Big", Model = Big() }, group.Path);
        var (window, main, ws) = await Open(root);
        var output = TestContext.Current.TestOutputHelper;
        try
        {
            var node = ws.Databases.Rows.Single(r => r.Kind == DbNodeKind.Diagram);
            var t0 = Stopwatch.StartNew();
            await ws.Databases.ActivateCommand.ExecuteAsync(node);
            var openMs = t0.Elapsed.TotalMilliseconds;
            var tab = Assert.IsType<ErdTabViewModel>(ws.SelectedTab);
            await Until(() => tab.Scene is { Nodes.Count: 500 }, "the 500-table scene");
            var sceneMs = t0.Elapsed.TotalMilliseconds;
            Assert.Equal(5000, tab.Model.Tables.Sum(t => t.Columns.Count));
            await Settle(6);
            var canvas = CanvasOf(window);

            // Frames: overview (fit), then readable zoom with columns, panned across the drawing.
            List<double> frames = [], records = [];
            async Task Frame(Action change)
            {
                change();
                var sw = Stopwatch.StartNew();
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                frames.Add(sw.Elapsed.TotalMilliseconds);
                records.Add(canvas.LastRenderMs);
                await Task.Yield();
            }
            canvas.Fit();
            await Settle();
            var fitZoom = canvas.Zoom;
            for (var i = 0; i < 20; i++) await Frame(() => canvas.PanBy(7, 3));
            var overview = (Avg: frames.Average(), Max: frames.Max(), Record: records.Average());
            List<double> overviewFrames = [.. frames];
            frames.Clear();
            records.Clear();
            for (var i = 0; i < 20; i++) await Frame(() => canvas.ZoomBy(1.12, new Point(canvas.Bounds.Width / 2, canvas.Bounds.Height / 2)));
            var zooming = (Avg: frames.Average(), Max: frames.Max());
            List<double> zoomFrames = [.. frames];
            output?.WriteLine(string.Join(" ", frames.Select(f => f.ToString("F0"))));
            frames.Clear();
            records.Clear();
            await Until(() => !canvas.IsZooming, "the zoom to rest");
            for (var i = 0; i < 40; i++) await Frame(() => canvas.PanBy(-25, -10));
            var detail = (Avg: frames.Average(), Max: frames.Max(), Record: records.Average(), RecordMax: records.Max(), Zoom: canvas.Zoom);
            output?.WriteLine(string.Join(" ", frames.Select(f => f.ToString("F0"))));
            output?.WriteLine($"open → tab {openMs:F1} ms; scene (layout + routes, off the UI thread) ready after {sceneMs:F0} ms");
            output?.WriteLine($"overview zoom {fitZoom:F2}: frame avg {overview.Avg:F2} ms, max {overview.Max:F2} ms, draw recording avg {overview.Record:F2} ms");
            output?.WriteLine($"pan at {detail.Zoom:F2} with columns: frame median {Median(frames):F2} ms, avg {detail.Avg:F2} ms, max {detail.Max:F2} ms, draw recording avg {detail.Record:F2} ms, max {detail.RecordMax:F2} ms");
            output?.WriteLine($"zooming 0.06 → {detail.Zoom:F2} (rows left out while the wheel moves): frame avg {zooming.Avg:F2} ms, max {zooming.Max:F2} ms");
            // The bound is on this canvas's own work (recording the frame on the UI thread) and on the median frame: whole frames
            // include the headless platform's CPU rasterizing, which other work on the machine slows down.
            Assert.True(overview.Record < 16 && detail.Record < 16, $"drawing too slow: {overview} {detail}");
            Assert.True(Median(overviewFrames) < 40 && Median(zoomFrames) < 40 && Median(frames) < 50, $"frames too slow: {overview} {zooming} {detail}");

            // PNG export: drawn with SkiaSharp off the UI thread; every table is in the picture (its colour bar is drawn).
            t0.Restart();
            var (colors, font) = (canvas.SvgColors(), canvas.FontFamilyName);
            var png = await Task.Run(() => ErdPng.Write(tab.Scene!, tab.Diagram, colors, font));
            output?.WriteLine($"png export {png.Length / 1024} KB in {t0.Elapsed.TotalMilliseconds:F0} ms (off the UI thread)");
            using (var image = SkiaSharp.SKBitmap.Decode(png))
            {
                var bounds = ErdPng.Bounds(tab.Scene!, tab.Diagram);
                var scale = ErdPng.Scale(bounds);
                SkiaSharp.SKColor At(double x, double y) => image.GetPixel((int)((x - bounds.X) * scale), (int)((y - bounds.Y) * scale));
                var background = At(bounds.X + 1, bounds.Y + 1);
                var missing = tab.Scene!.Nodes.Where(n => !n.Hidden && At(n.X + n.Width / 2, n.Y + 1.5) == background).Select(n => n.Table.Name).ToList();
                Assert.True(missing.Count == 0, $"{missing.Count} tables missing from the PNG: {string.Join(", ", missing.Take(5))}");
            }

            // Hit testing through the grid: a click in the middle of a table selects it.
            bool InView(ErdNode n)
            {
                var (vx, vy) = ((n.X + n.Width / 2) * canvas.Zoom + canvas.Pan.X, (n.Y + 8) * canvas.Zoom + canvas.Pan.Y);
                return vx > 20 && vy > 20 && vx < canvas.Bounds.Width - 260 && vy < canvas.Bounds.Height - 180; // clear of the minimap
            }
            var target = tab.Scene!.Nodes.First(n => !n.Hidden);
            canvas.Reveal(target);
            await Settle();
            Assert.True(InView(target));
            var at = At(window, canvas, target.X + target.Width / 2, target.Y + 8);
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            await Settle();
            Assert.Equal([target.Key], tab.SelectedKeys);
        }
        finally
        {
            Close(window);
            Delete(root);
        }
    });
}
