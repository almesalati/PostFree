using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using PostFree.Core.Sql;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The SQL client's UI paths on the headless platform (Skia), skipped by default. Run in Release:
/// dotnet test --project tests/PostFree.Avalonia.Tests -c Release -- --explicit only --filter-class *DatabasesPerfTests
/// The drawn results grid: the average and worst time of a rendered frame, and the bytes the UI thread allocated per frame. The
/// explorer: wall time and the worst UI-thread step of expanding, collapsing and filtering thousands of tables.
/// </summary>
[Collection(nameof(DatabasesTests))] // sets the static AppSettings.Current, shows main windows
public sealed class DatabasesPerfTests
{
    static readonly int Tables = int.TryParse(Environment.GetEnvironmentVariable("PF_TABLES"), out var n) ? n : 5000;

    /// <summary>A workspace with one SQLite connection ("big") to a file of <paramref name="tables"/> tables.</summary>
    static string Workspace(int tables)
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-dbperf-" + Guid.NewGuid().ToString("N"));
        PostFree.Core.Storage.WorkspaceStore.Create(root, "Perf");
        var file = Path.Combine(root, "data", "big.db");
        SqliteEngine.CreateFile(file);
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={file};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "begin;" + string.Concat(Enumerable.Range(0, tables).Select(i => $"create table t_{i} (id integer primary key, name text, total real);")) + "commit;";
            cmd.ExecuteNonQuery();
        }
        var store = new PostFree.Core.Storage.WorkspaceStore(root);
        store.Save(new DbConnectionModel { Name = "big", Engine = DbEngine.Sqlite, File = "data/big.db" }, store.DatabasesPath);
        return root;
    }

    /// <summary>Typing at the end of a 3,000-statement script (~350 KB) in a query tab: per keystroke, to the next rendered frame.</summary>
    [Fact(Explicit = true)]
    public Task Typing_in_a_big_script() => Sta.Run(async () =>
    {
        var root = Workspace(200);
        var (window, _, ws) = await DatabasesTests.Open(root);
        try
        {
            var tab = ws.OpenSqlQuery(ws.Databases.Connections.Single(), null, null);
            while (tab.Schema is null) await DatabasesTests.Settle(1);
            tab.Sql = string.Concat(Enumerable.Range(0, 3000).Select(i => $"select o.id, o.total, c.name from t_1 o join t_2 c on c.id = o.id where o.total > {i} order by o.id;\n"));
            await DatabasesTests.Settle(6);
            var editor = window.GetVisualDescendants().OfType<CodeEditor>().First(e => e.IsEffectivelyVisible && e.Name == "Editor");
            editor.Focus();
            editor.CaretOffset = editor.Document.TextLength;
            await DatabasesTests.Settle(4);
            var times = new List<double>();
            foreach (var ch in "select name from t_1 where id = 7;")
            {
                var t = Stopwatch.GetTimestamp();
                window.KeyTextInput(ch.ToString());
                await DatabasesTests.Settle(1);
                times.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
            }
            Report($"UIPERF {"type 34 keys at the end of a 350 KB script",-44} {times.Average(),8:0.00} ms/key (max {times.Max():0.0})");
        }
        finally { DatabasesTests.Close(window, root); }
    });

    /// <summary>PF_TABLES sets the number of tables (5,000 by default).</summary>
    [Fact(Explicit = true)]
    public Task Explorer_with_thousands_of_tables() => Sta.Run(async () =>
    {
        var root = Workspace(Tables);
        var (window, main, ws) = await DatabasesTests.Open(root);
        var stalls = new System.Collections.Concurrent.ConcurrentQueue<double>();
        Perf.StartWatchdog(Avalonia.Threading.Dispatcher.UIThread, stalls.Enqueue, 0, 2);
        try
        {
            var db = ws.Databases;
            main.TogglePanelCommand.Execute(MainViewModel.DatabasesPanel);
            await DatabasesTests.Settle(6);

            async Task Measure(string name, Func<Task> action, Func<bool> done)
            {
                await DatabasesTests.Settle();
                stalls.Clear();
                var sw = Stopwatch.StartNew();
                await action();
                while (!done()) await DatabasesTests.Settle(1);
                await DatabasesTests.Settle();
                Report($"UIPERF {name,-44} {sw.Elapsed.TotalMilliseconds,8:0.0} ms   worst UI step {(stalls.IsEmpty ? 0 : stalls.Max()),6:0} ms");
            }

            var conn = db.Rows.Single(r => r.Kind == DbNodeKind.Connection);
            await db.ToggleCommand.ExecuteAsync(conn);
            var tables = conn.Children![0];
            await Measure($"expand a folder of {Tables:N0} tables", () => db.ToggleCommand.ExecuteAsync(tables), () => db.Rows.Count > Tables);
            await Measure("collapse it", () => db.ToggleCommand.ExecuteAsync(tables), () => db.Rows.Count < 10);
            await Measure("expand it again (loaded)", () => db.ToggleCommand.ExecuteAsync(tables), () => db.Rows.Count > Tables);
            await Measure("filter 't_999' (1 match)", () => { db.Filter = "t_999"; return Task.CompletedTask; }, () => db.Rows.Count < 10);
            await Measure("clear the filter", () => { db.Filter = ""; return Task.CompletedTask; }, () => db.Rows.Count > Tables);
        }
        finally { DatabasesTests.Close(window, root); }
    });

    sealed class Source(SqlGridColumn[] columns, List<object?[]> rows) : ISqlGridSource
    {
        public IReadOnlyList<SqlGridColumn> Columns => columns;
        public int RowCount => rows.Count;
        public object? Value(int row, int column) => rows[row][column];
        public SqlCellState State(int row, int column) => SqlCellState.Normal;
        public bool IsReadOnly => true;
        public int SortColumn => 1;
        public bool SortDescending => false;
        public void Sort(int column) { }
        public object?[] Row(int row) => rows[row];
        public void Open(int row, int column) { }
        public void SetValue(int row, int column, object? value) { }
        public event Action<bool>? Changed { add { } remove { } }
    }

    /// <summary>100k rows of 20 columns as PostgreSQL returns them (text), with JSON, arrays, booleans, NULLs.</summary>
    static Source Rows()
    {
        SqlGridColumn[] kinds =
        [
            new("id", "integer", SqlKind.Number), new("name", "text", SqlKind.Text), new("amount", "numeric", SqlKind.Number),
            new("created", "timestamp with time zone", SqlKind.TimestampTz), new("active", "boolean", SqlKind.Bool),
            new("doc", "jsonb", SqlKind.Json), new("tags", "text[]", SqlKind.Array), new("uid", "uuid", SqlKind.Uuid), new("note", "text", SqlKind.Text),
            new("email", "text", SqlKind.Text),
        ];
        var columns = kinds.Concat(kinds.Select(c => c with { Name = c.Name + "_2" })).ToArray();
        var rows = new List<object?[]>(100_000);
        for (var i = 0; i < 100_000; i++)
        {
            object?[] half = [i.ToString(), "Customer " + i, (i * 1.37).ToString("0.00"), "2026-01-01 10:00:00+00", i % 2 == 0 ? "t" : "f",
                "{\"id\": " + i + ", \"tags\": [\"a\", \"b\"]}", "{a,b,c}", Guid.Empty.ToString(), i % 7 == 0 ? null : "lorem ipsum dolor sit amet", $"user{i}@example.com"];
            rows.Add([.. half, .. half]);
        }
        return new Source(columns, rows);
    }

    static void Report(string line)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        Console.WriteLine(line);
    }

    [Fact(Explicit = true)]
    public Task Render_scroll_and_select() => Sta.Run(async () =>
    {
        AppSettings.Current = new AppSettings();
        var grid = new SqlGrid { Source = Rows() };
        var window = new Window { Width = 1600, Height = 1000, Content = grid };
        window.Show();
        await Sta.Idle();
        window.CaptureRenderedFrame();

        void Frames(string name, int count, Action<int> step) => DatabasesPerfTests.Frames(window, name, count, step);

        var canvas = grid.Children.OfType<Control>().First(c => c.Focusable);
        var source = grid.Source;
        grid.Source = null;
        Frames("calibration: the empty grid", 200, _ => canvas.InvalidateVisual());
        grid.Source = source;
        Frames("repaint, nothing changed", 200, _ => canvas.InvalidateVisual());
        Frames("scroll down one row per frame", 300, i => grid.Vertical.Value = 1000 + i);
        Frames("scroll down a page per frame", 100, i => grid.Vertical.Value = 2000 + i * 40);
        Frames("scroll right 40 px per frame", 100, i => grid.Horizontal.Value = Math.Min(grid.Horizontal.Maximum, i * 40 % grid.Horizontal.Maximum));
        grid.Horizontal.Value = 0;
        grid.Vertical.Value = 0;
        canvas.Focus();
        window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control); // select all 2 million cells
        Frames("repaint, everything selected", 200, _ => canvas.InvalidateVisual());
        Frames("scroll, everything selected", 200, i => grid.Vertical.Value = 5000 + i);
        window.Close();
    });

    /// <summary>Rendered frames after <paramref name="step"/>: average and worst time, and the bytes the UI thread allocated per frame.</summary>
    static void Frames(Window window, string name, int count, Action<int> step)
    {
        for (var i = 0; i < 20; i++) { step(i); window.CaptureRenderedFrame(); } // warm-up
        var times = new List<double>(count);
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < count; i++)
        {
            var t = Stopwatch.GetTimestamp();
            step(20 + i);
            window.CaptureRenderedFrame();
            times.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
        }
        var perFrame = (GC.GetAllocatedBytesForCurrentThread() - bytes) / count;
        Report($"UIPERF {name,-40} {times.Average(),7:0.00} ms/frame (max {times.Max(),6:0.0})  {perFrame / 1024.0,8:0.0} KB/frame");
    }

    /// <summary>Panning a plan of 300 nodes (a scan and a search per join) in the EXPLAIN diagram at 100%.</summary>
    [Fact(Explicit = true)]
    public Task Explain_diagram_pan() => Sta.Run(async () =>
    {
        AppSettings.Current = new AppSettings();
        var rows = Enumerable.Range(1, 300).Select(i => ((long)i, (long)(i <= 2 ? 0 : i / 2), i % 3 == 0 ? $"SCAN t_{i}" : $"SEARCH t_{i} USING INTEGER PRIMARY KEY (rowid=?)"));
        var diagram = new ExplainDiagram { Root = ExplainPlan.FromSqliteRows(rows).Root };
        var window = new Window { Width = 1600, Height = 1000, Content = diagram };
        window.Show();
        await Sta.Idle();
        window.CaptureRenderedFrame();
        var pan = typeof(ExplainDiagram).GetField("_pan", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var zoom = typeof(ExplainDiagram).GetField("_zoom", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        zoom.SetValue(diagram, 1.0);
        Frames(window, "pan the plan 10 px per frame", 200, i =>
        {
            pan.SetValue(diagram, new Avalonia.Vector(-(i % 100) * 10, -(i % 100) * 10));
            diagram.InvalidateVisual();
        });
        window.Close();
    });
}
