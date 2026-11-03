using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using PostFree.Core.Sql;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The drawn SQL results grid to screen readers (a data grid of headers, rows and cells in view, the focused cell announced as the
/// keyboard moves), its keyboard (Ctrl+arrows, Shift selection, Set new UUID) and its column widths once the first rows arrive.
/// </summary>
public sealed class SqlGridAutomationTests
{
    static readonly byte[] Png = Convert.FromHexString("89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C489");

    sealed class Source(SqlGridColumn[] columns, List<object?[]> rows, bool readOnly = true) : ISqlGridSource
    {
        public IReadOnlyList<SqlGridColumn> Columns => columns;
        public int RowCount => rows.Count;
        public object? Value(int row, int column) => rows[row][column];
        public SqlCellState State(int row, int column) => SqlCellState.Normal;
        public bool IsReadOnly => readOnly;
        public int SortColumn => -1;
        public bool SortDescending => false;
        public void Sort(int column) { }
        public object?[] Row(int row) => rows[row];
        public void Open(int row, int column) { }
        public event Action<bool>? Changed;

        public void SetValue(int row, int column, object? value)
        {
            rows[row][column] = value;
            Changed?.Invoke(false);
        }

        public void Add(IEnumerable<object?[]> more)
        {
            rows.AddRange(more);
            Changed?.Invoke(false);
        }
    }

    static AutomationPeer Find(Window window, AutomationControlType type)
    {
        var stack = new Stack<AutomationPeer>([ControlAutomationPeer.CreatePeerForElement(window)]);
        while (stack.TryPop(out var peer))
        {
            if (peer.GetAutomationControlType() == type) return peer;
            foreach (var child in peer.GetChildren()) stack.Push(child);
        }
        throw new InvalidOperationException($"no {type} in the automation tree");
    }

    static async Task<(Window Window, AutomationPeer Grid)> Show(ISqlGridSource source)
    {
        var window = new Window { Width = 700, Height = 300, Content = new SqlGrid { Source = source } };
        window.Show();
        await Sta.Idle();
        await Sta.Idle();
        return (window, Find(window, AutomationControlType.DataGrid));
    }

    [Fact]
    public Task Screen_readers_get_headers_rows_and_cells_in_view_and_hear_the_focused_cell() => Sta.Run(async () =>
    {
        SqlGridColumn[] columns =
        [
            new("id", "integer", SqlKind.Number), new("name", "text", SqlKind.Text), new("doc", "jsonb", SqlKind.Json),
            new("photo", "bytea", SqlKind.Binary), new("note", "text", SqlKind.Text),
        ];
        var source = new Source(columns, [.. Enumerable.Range(1, 1000).Select(i => new object?[] { (long)i, $"Customer {i}", "{\n  \"n\": " + i + "\n}", i == 1 ? Png : null, null })]);
        var (window, grid) = await Show(source);

        Assert.Equal("Results grid", grid.GetName());
        Assert.Equal($"{1000.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)} rows, 5 columns", grid.GetHelpText());
        var children = grid.GetChildren();
        var header = children[0];
        Assert.Equal(AutomationControlType.Header, header.GetAutomationControlType());
        Assert.Equal(["id, integer", "name, text", "doc, jsonb", "photo, bytea", "note, text"], header.GetChildren().Select(h => h.GetName()));
        Assert.All(header.GetChildren(), h => Assert.Equal(AutomationControlType.HeaderItem, h.GetAutomationControlType()));

        var rows = children.Skip(1).ToList();
        Assert.InRange(rows.Count, 5, 20); // only the rows in view
        Assert.Equal("Row 1", rows[0].GetName());
        Assert.Equal(AutomationControlType.DataItem, rows[0].GetAutomationControlType());
        var cells = rows[0].GetChildren();
        Assert.Equal(["1", "Customer 1", "{\"n\": 1}", "PNG image · 33 bytes", "null"], cells.Select(c => c.GetName()));
        Assert.Equal("name, row 1", cells[1].GetHelpText());
        Assert.True(cells[1].GetBoundingRectangle().Left > cells[0].GetBoundingRectangle().Left);
        Assert.True(rows[1].GetBoundingRectangle().Top > rows[0].GetBoundingRectangle().Top);

        // Focus a cell from automation; the keyboard moves it and the new cell raises its selection (the reader says its value).
        cells[1].SetFocus();
        Assert.True(cells[1].HasKeyboardFocus());
        var below = rows[1].GetChildren()[1];
        var announced = new List<string>();
        below.PropertyChanged += (_, e) => { if (e.Property == SelectionItemPatternIdentifiers.IsSelectedProperty && e.NewValue is true) announced.Add(below.GetName()); };
        window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        Assert.Equal(["Customer 2"], announced);
        Assert.True(below.HasKeyboardFocus());
        Assert.False(cells[1].HasKeyboardFocus());
        Assert.Same(below, Assert.Single(grid.GetProvider<ISelectionProvider>()!.GetSelection()));

        // Shift extends the rectangular selection; Ctrl+End goes to the last cell, which is then among the cells in view.
        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.Shift);
        Assert.Equal(2, grid.GetProvider<ISelectionProvider>()!.GetSelection().Count);
        Assert.True(below.GetProvider<ISelectionItemProvider>()!.IsSelected);
        window.KeyPressQwerty(PhysicalKey.End, RawInputModifiers.Control);
        await Sta.Idle();
        var last = grid.GetChildren()[^1];
        Assert.Equal("Row 1,000".Replace(",", System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberGroupSeparator), last.GetName());
        var focused = last.GetChildren().Single(c => c.HasKeyboardFocus());
        Assert.Equal("null", focused.GetName());
        window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.Control); // the first row, same column
        window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.Control); // the first column
        await Sta.Idle();
        Assert.True(grid.GetChildren()[1].GetChildren()[0].HasKeyboardFocus());
        window.Close();
    });

    [Fact]
    public Task Text_columns_widen_when_the_first_rows_arrive_after_the_columns() => Sta.Run(async () =>
    {
        var source = new Source([new("n", "int4", SqlKind.Number), new("name", "text", SqlKind.Text), new("doc", "jsonb", SqlKind.Json)], []);
        var (window, grid) = await Show(source);
        double Width(int col) => grid.GetChildren()[0].GetChildren()[col].GetBoundingRectangle().Width;
        var (name, doc) = (Width(1), Width(2)); // header-sized: no rows yet

        source.Add(Enumerable.Range(1, 300).Select(i => new object?[] { (long)i, $"Customer {i}", $"{{\"status\": \"shipped\", \"n\": {i}}}" }));
        await Sta.Idle();
        Assert.True(Width(1) > name * 1.5, $"name {Width(1)} vs {name}");
        Assert.True(Width(2) > doc * 2, $"doc {Width(2)} vs {doc}");
        var wide = Width(1);

        // More rows never re-measure (once per first page), and long values stop at the cap.
        source.Add([[301L, new string('w', 500), "{}"]]);
        await Sta.Idle();
        Assert.Equal(wide, Width(1));
        window.Close();
    });

    [Fact]
    public Task Set_new_uuid_fills_the_selected_uuid_cells_of_an_editable_grid() => Sta.Run(async () =>
    {
        var blob = Guid.NewGuid().ToByteArray();
        var source = new Source([new("id", "BLOB", SqlKind.Binary), new("name", "text", SqlKind.Text)], [[blob, "a"], [null, "b"]], readOnly: false);
        Assert.Equal(SqlKind.Uuid, source.Columns[0].Kind); // an id column with no type but BLOB holds GUIDs
        var (window, grid) = await Show(source);
        Assert.Equal(new Guid(blob).ToString(), grid.GetChildren()[1].GetChildren()[0].GetName());

        grid.GetChildren()[2].GetChildren()[0].SetFocus();
        window.KeyPressQwerty(PhysicalKey.U, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.True(Guid.TryParse(Assert.IsType<string>(source.Value(1, 0)), out _));
        Assert.Same(blob, source.Value(0, 0)); // only the selected cell
        window.Close();
    });
}
