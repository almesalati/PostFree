namespace PostFree.Core.Erd;

public readonly record struct ErdPoint(double X, double Y);

public readonly record struct ErdRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public bool Contains(double x, double y) => x >= X && x <= Right && y >= Y && y <= Bottom;
    public bool Intersects(ErdRect o) => o.X < Right && o.Right > X && o.Y < Bottom && o.Bottom > Y;
    public ErdRect Inflate(double d) => new(X - d, Y - d, Width + 2 * d, Height + 2 * d);
    public ErdRect Union(ErdRect o) => Width <= 0 && Height <= 0 ? o : FromCorners(Math.Min(X, o.X), Math.Min(Y, o.Y), Math.Max(Right, o.Right), Math.Max(Bottom, o.Bottom));
    public static ErdRect FromCorners(double x1, double y1, double x2, double y2) =>
        new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
}

/// <summary>Box sizes shared by the layout and the canvas that draws the boxes.</summary>
public static class ErdMetrics
{
    public const double Header = 30, Row = 20, Pad = 6, MinWidth = 170, MaxWidth = 340, Grid = 10;

    /// <summary>A width that fits the name and the widest "column type" line (estimated from character counts: the canvas trims).</summary>
    public static double Width(ErdTable t)
    {
        var w = t.Name.Length * 8.0 + 56;
        foreach (var c in t.Columns) w = Math.Max(w, c.Name.Length * 7.0 + c.Type.Length * 6.5 + 72);
        return Math.Ceiling(Math.Clamp(w, MinWidth, MaxWidth) / Grid) * Grid;
    }

    public static double Height(int rows) => Header + rows * Row + Pad;
}

/// <summary>A table on the canvas. <see cref="Cache"/> is the view's (shaped text); the scene never reads it.</summary>
public sealed class ErdNode(ErdTable table)
{
    public ErdTable Table { get; internal set; } = table;
    public string Key => Table.Key;
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; internal set; }
    public double Height { get; internal set; }
    public bool Collapsed { get; internal set; }
    public string? Color { get; internal set; }
    public bool Hidden { get; internal set; }
    /// <summary>The column rows drawn: every column, or only the keys when collapsed.</summary>
    public List<ErdColumn> Rows { get; internal set; } = [];
    public int SchemaIndex { get; internal set; }
    public object? Cache { get; set; }
    public ErdRect Bounds => new(X, Y, Width, Height);

    internal bool Placed;
    /// <summary>Draw order (the scene's node order).</summary>
    internal int Order;

    public int RowOf(string column) => Rows.FindIndex(c => c.Name == column);

    /// <summary>The y of a column's row (the header's middle when the row isn't shown).</summary>
    public double PortY(string column) => RowOf(column) is var r and >= 0 ? Y + ErdMetrics.Header + r * ErdMetrics.Row + ErdMetrics.Row / 2 : Y + ErdMetrics.Header / 2;

    /// <summary>The column whose row is at <paramref name="y"/>, or null (header, padding).</summary>
    public ErdColumn? ColumnAt(double y)
    {
        var r = (int)Math.Floor((y - Y - ErdMetrics.Header) / ErdMetrics.Row);
        return r >= 0 && r < Rows.Count ? Rows[r] : null;
    }

    internal void Measure()
    {
        Width = ErdMetrics.Width(Table);
        var keys = Table.ForeignKeys.SelectMany(f => f.Columns).ToHashSet();
        Rows = Collapsed ? [.. Table.Columns.Where(c => c.PrimaryKey || keys.Contains(c.Name))] : Table.Columns;
        Height = ErdMetrics.Height(Rows.Count);
    }
}

/// <summary>A relationship: <see cref="From"/> (the referencing table) to <see cref="To"/>, routed orthogonally.</summary>
public sealed class ErdEdge(ErdNode from, ErdNode to, ErdForeignKey fk)
{
    public ErdNode From { get; } = from;
    public ErdNode To { get; } = to;
    public ErdForeignKey ForeignKey { get; } = fk;
    public ErdPoint[] Points { get; internal set; } = [];
    public ErdRect Bounds { get; internal set; }
    /// <summary>A referencing row may have no parent (a nullable foreign key column).</summary>
    public bool Optional { get; internal set; }
    /// <summary>At most one referencing row per parent (the foreign key columns are unique or the key).</summary>
    public bool OneToOne { get; internal set; }
    public object? Cache { get; set; }

    /// <summary>The route leaves <see cref="From"/> on its right side (else its left); the same for <see cref="To"/>.</summary>
    public bool FromRight => Points.Length > 0 && Points[0].X >= From.X + From.Width - 0.5;
    public bool ToRight => Points.Length > 0 && Points[^1].X >= To.X + To.Width - 0.5;
}

/// <summary>A uniform grid over the canvas: which items may be at a point or in a rectangle, without scanning them all.</summary>
public sealed class ErdGrid<T> where T : class
{
    const double Cell = 256;
    readonly Dictionary<(int, int), List<T>> _cells = [];
    readonly HashSet<T> _seen = new(ReferenceEqualityComparer.Instance);

    public void Clear() => _cells.Clear();

    public void Add(T item, ErdRect r)
    {
        for (var x = (int)Math.Floor(r.X / Cell); x <= (int)Math.Floor(r.Right / Cell); x++)
            for (var y = (int)Math.Floor(r.Y / Cell); y <= (int)Math.Floor(r.Bottom / Cell); y++)
            {
                if (!_cells.TryGetValue((x, y), out var list)) _cells[(x, y)] = list = [];
                list.Add(item);
            }
    }

    /// <summary>Items whose cell overlaps <paramref name="r"/>, each once, into <paramref name="into"/> (cleared first).</summary>
    public List<T> Query(ErdRect r, List<T> into)
    {
        into.Clear();
        _seen.Clear();
        for (var x = (int)Math.Floor(r.X / Cell); x <= (int)Math.Floor(r.Right / Cell); x++)
            for (var y = (int)Math.Floor(r.Y / Cell); y <= (int)Math.Floor(r.Bottom / Cell); y++)
                if (_cells.TryGetValue((x, y), out var list))
                    foreach (var item in list)
                        if (_seen.Add(item)) into.Add(item);
        return into;
    }
}

/// <summary>
/// The geometry of a diagram: table boxes, routed relationships, a spatial index for hit testing and culling. Built off the UI
/// thread from a model and the diagram's placements; tables without a placement get the layered layout (all of them on a first
/// open, else beside what is placed).
/// </summary>
public sealed class ErdScene
{
    readonly Dictionary<string, ErdNode> _byKey = new(StringComparer.Ordinal);
    readonly ErdGrid<ErdNode> _nodeGrid = new();
    readonly ErdGrid<ErdEdge> _edgeGrid = new();
    readonly List<ErdNode> _nodeHits = [];
    readonly List<ErdEdge> _edgeHits = [];

    public List<ErdNode> Nodes { get; } = [];
    public List<ErdEdge> Edges { get; } = [];
    public List<string> Schemas { get; } = [];
    public ErdRect Extent { get; private set; }

    public ErdNode? Find(string key) => _byKey.GetValueOrDefault(key);

    /// <summary>
    /// Builds the scene (any thread: it changes none of <paramref name="known"/>). A table <paramref name="known"/> has a node for (by
    /// identity: an edited or renamed table, one deleted and brought back by undo) keeps that position and look; others take
    /// <paramref name="diagram"/>'s placement, else the layout.
    /// </summary>
    public static ErdScene Build(ErdModel model, ErdDiagram diagram, IReadOnlyDictionary<object, ErdNode>? known = null)
    {
        var scene = new ErdScene();
        Dictionary<string, ErdPlacement> placements = new(StringComparer.Ordinal);
        foreach (var p in diagram.Tables) placements.TryAdd(p.Table, p); // a hand-merged file may repeat one
        var hidden = diagram.HiddenSchemas?.ToHashSet(StringComparer.Ordinal) ?? [];
        foreach (var schema in model.Tables.Select(t => t.Schema).Distinct().Order(StringComparer.Ordinal)) scene.Schemas.Add(schema);
        foreach (var t in model.Tables.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            // The same table before this edit (a rename changes its key, not its identity) keeps its place and look; a placement
            // from the file otherwise (a remote change wins over an older scene); else the layout places it.
            var old = known?.GetValueOrDefault(t.Identity);
            var node = new ErdNode(t);
            if (old is not null)
                (node.X, node.Y, node.Color, node.Collapsed, node.Placed) = (old.X, old.Y, old.Color, old.Collapsed, true);
            else if (placements.TryGetValue(t.Key, out var p))
                (node.X, node.Y, node.Color, node.Collapsed, node.Placed) = (p.X, p.Y, p.Color, p.Collapsed, true);
            node.Hidden = hidden.Contains(t.Schema);
            node.SchemaIndex = scene.Schemas.IndexOf(t.Schema);
            node.Measure();
            // Unchanged table, unchanged size: the view's shaped text is still right.
            if (old is not null && ReferenceEquals(old.Table, t) && old.Collapsed == node.Collapsed) node.Cache = old.Cache;
            if (!scene._byKey.TryAdd(t.Key, node)) continue; // a repeated name (validation reports it)
            node.Order = scene.Nodes.Count;
            scene.Nodes.Add(node);
        }
        foreach (var from in scene.Nodes)
            foreach (var fk in from.Table.ForeignKeys)
                if (scene.Find(fk.RefKey) is { } to)
                {
                    var cols = fk.Columns.Select(c => from.Table.Column(c)).ToList();
                    var keys = from.Table.Columns.Where(c => c.PrimaryKey).Select(c => c.Name).ToHashSet();
                    scene.Edges.Add(new ErdEdge(from, to, fk)
                    {
                        Optional = cols.Exists(c => c is null || c.Nullable),
                        OneToOne = cols.Count == 1 && cols[0] is { Unique: true } || keys.Count > 0 && keys.SetEquals(fk.Columns),
                    });
                }
        var unplaced = scene.Nodes.Where(n => !n.Placed).ToList();
        if (unplaced.Count > 0)
        {
            var placed = scene.Nodes.Where(n => n.Placed).Select(n => n.Bounds).Aggregate(default(ErdRect), (a, b) => a.Union(b));
            ErdLayout.Layered(unplaced, scene.Edges, placed.Width > 0 ? placed.X : 0, placed.Width > 0 ? placed.Bottom + 120 : 0);
        }
        scene.Reroute();
        return scene;
    }

    /// <summary>Re-lays out every table (Auto layout); positions only, the caller keeps the old ones for undo.</summary>
    public void LayoutAll()
    {
        ErdLayout.Layered(Nodes, Edges, 0, 0);
        Reroute();
    }

    /// <summary>Indexes the boxes and routes every relationship (after a move or a size change).</summary>
    public void Reroute()
    {
        _nodeGrid.Clear();
        var extent = default(ErdRect);
        foreach (var n in Nodes)
        {
            if (n.Hidden) continue;
            _nodeGrid.Add(n, n.Bounds);
            extent = extent.Union(n.Bounds);
        }
        Extent = extent;
        ErdRouter.RouteAll(Edges.Where(e => !e.From.Hidden && !e.To.Hidden), _nodeGrid);
        _edgeGrid.Clear();
        foreach (var e in Edges) if (e.Points.Length > 0 && !e.From.Hidden && !e.To.Hidden) _edgeGrid.Add(e, e.Bounds);
    }

    /// <summary>Re-routes only the relationships of <paramref name="moved"/> (while dragging); <see cref="Reroute"/> tidies up at the end.</summary>
    public void RerouteAround(IReadOnlyCollection<ErdNode> moved)
    {
        _nodeGrid.Clear();
        foreach (var n in Nodes) if (!n.Hidden) _nodeGrid.Add(n, n.Bounds);
        var set = moved.ToHashSet();
        ErdRouter.RouteAll(Edges.Where(e => !e.From.Hidden && !e.To.Hidden && (set.Contains(e.From) || set.Contains(e.To))), _nodeGrid);
        _edgeGrid.Clear();
        foreach (var e in Edges) if (e.Points.Length > 0 && !e.From.Hidden && !e.To.Hidden) _edgeGrid.Add(e, e.Bounds);
    }

    /// <summary>Visible boxes that intersect <paramref name="r"/> (culling), in draw order.</summary>
    public List<ErdNode> NodesIn(ErdRect r, List<ErdNode> into)
    {
        _nodeGrid.Query(r, into);
        into.RemoveAll(n => !n.Bounds.Intersects(r));
        into.Sort((a, b) => a.Order.CompareTo(b.Order));
        return into;
    }

    public List<ErdEdge> EdgesIn(ErdRect r, List<ErdEdge> into)
    {
        _edgeGrid.Query(r, into);
        into.RemoveAll(e => !e.Bounds.Intersects(r));
        return into;
    }

    /// <summary>The box at a canvas point (the last drawn wins).</summary>
    public ErdNode? HitNode(double x, double y)
    {
        _nodeGrid.Query(new ErdRect(x, y, 0, 0), _nodeHits);
        ErdNode? hit = null;
        foreach (var n in _nodeHits) if (n.Bounds.Contains(x, y) && (hit is null || n.Order > hit.Order)) hit = n;
        return hit;
    }

    /// <summary>The relationship within <paramref name="tolerance"/> of a canvas point.</summary>
    public ErdEdge? HitEdge(double x, double y, double tolerance)
    {
        _edgeGrid.Query(new ErdRect(x - tolerance, y - tolerance, 2 * tolerance, 2 * tolerance), _edgeHits);
        ErdEdge? best = null;
        var bestD = tolerance;
        foreach (var e in _edgeHits)
            for (var i = 1; i < e.Points.Length; i++)
            {
                var d = Distance(e.Points[i - 1], e.Points[i], x, y);
                if (d <= bestD) (best, bestD) = (e, d);
            }
        return best;
    }

    static double Distance(ErdPoint a, ErdPoint b, double x, double y)
    {
        // Segments are horizontal or vertical.
        if (Math.Abs(a.Y - b.Y) < 0.01)
        {
            var cx = Math.Clamp(x, Math.Min(a.X, b.X), Math.Max(a.X, b.X));
            return Math.Abs(y - a.Y) + Math.Abs(x - cx);
        }
        var cy = Math.Clamp(y, Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y));
        return Math.Abs(x - a.X) + Math.Abs(y - cy);
    }

    /// <summary>The placements as the diagram file stores them (sorted, whole numbers).</summary>
    public List<ErdPlacement> Placements() =>
        [.. Nodes.Select(n => new ErdPlacement { Table = n.Key, X = (int)Math.Round(n.X), Y = (int)Math.Round(n.Y), Color = n.Color, Collapsed = n.Collapsed })
            .OrderBy(p => p.Table, StringComparer.Ordinal)];

    /// <summary>Sets a node's look (colour, collapsed) and re-measures it.</summary>
    public static void Style(ErdNode node, string? color, bool collapsed)
    {
        (node.Color, node.Collapsed) = (color, collapsed);
        node.Measure();
    }
}
