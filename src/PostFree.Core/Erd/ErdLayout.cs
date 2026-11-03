namespace PostFree.Core.Erd;

/// <summary>
/// The automatic layout: a layered (Sugiyama-style) drawing per connected group of tables, referenced tables to the left of the
/// tables that reference them, rows ordered by the barycentre of their neighbours to cut crossings; groups and unrelated tables
/// packed in rows. Deterministic (ties break on the table key) and overlap-free by construction: columns are separated by a
/// routing channel, boxes in a column are stacked, groups don't share space.
/// </summary>
public static class ErdLayout
{
    public const double ColumnGap = 100, RowGap = 36, BlockGap = 140, LooseGap = 40;

    sealed class Block(List<ErdNode> nodes)
    {
        public readonly List<ErdNode> Nodes = nodes;
        public double Width, Height;
    }

    /// <summary>Places <paramref name="nodes"/> (their X and Y) from (<paramref name="x0"/>, <paramref name="y0"/>); edges to other nodes are ignored.</summary>
    public static void Layered(IReadOnlyList<ErdNode> nodes, IReadOnlyList<ErdEdge> edges, double x0, double y0)
    {
        if (nodes.Count == 0) return;
        var order = nodes.OrderBy(n => n.Key, StringComparer.Ordinal).ToList();
        var index = new Dictionary<ErdNode, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < order.Count; i++) index[order[i]] = i;

        // Directed parent → child adjacency (deduplicated, no self loops), and components by union-find.
        var children = new List<int>[order.Count];
        var parents = new List<int>[order.Count];
        for (var i = 0; i < order.Count; i++) (children[i], parents[i]) = ([], []);
        var root = Enumerable.Range(0, order.Count).ToArray();
        int Find(int i) { while (root[i] != i) i = root[i] = root[root[i]]; return i; }
        foreach (var e in edges)
        {
            if (!index.TryGetValue(e.From, out var c) || !index.TryGetValue(e.To, out var p) || c == p || children[p].Contains(c)) continue;
            children[p].Add(c);
            parents[c].Add(p);
            root[Find(c)] = Find(p);
        }
        foreach (var l in children) l.Sort();
        foreach (var l in parents) l.Sort();

        var groups = Enumerable.Range(0, order.Count).GroupBy(Find).Select(g => g.ToList()).ToList();
        var totalArea = order.Sum(n => (n.Width + ColumnGap) * (n.Height + RowGap));
        var maxColumn = Math.Max(900, Math.Sqrt(totalArea) * 1.1);
        List<Block> blocks = [];
        List<int> loose = [];
        foreach (var g in groups.OrderByDescending(g => g.Count).ThenBy(g => g[0]))
        {
            if (g.Count == 1) loose.Add(g[0]);
            else blocks.Add(Component(g, order, children, parents, maxColumn));
        }
        if (loose.Count > 0) blocks.Add(Grid([.. loose.Order().Select(i => order[i])], Math.Max(maxColumn * 1.4, loose.Max(i => order[i].Width))));

        // Shelf packing of the blocks into rows about as wide as the drawing is tall.
        var target = Math.Max(blocks.Max(b => b.Width), Math.Sqrt(blocks.Sum(b => (b.Width + BlockGap) * (b.Height + BlockGap))) * 1.5);
        double x = 0, y = 0, rowHeight = 0;
        foreach (var b in blocks)
        {
            if (x > 0 && x + b.Width > target)
            {
                (x, y) = (0, y + rowHeight + BlockGap);
                rowHeight = 0;
            }
            foreach (var n in b.Nodes) (n.X, n.Y) = (Snap(n.X + x + x0), Snap(n.Y + y + y0));
            x += b.Width + BlockGap;
            rowHeight = Math.Max(rowHeight, b.Height);
        }
    }

    static double Snap(double v) => Math.Round(v / ErdMetrics.Grid) * ErdMetrics.Grid;

    /// <summary>One connected group: layers by longest path from its roots (cycles broken depth-first), ordered by barycentre.</summary>
    static Block Component(List<int> members, List<ErdNode> order, List<int>[] children, List<int>[] parents, double maxColumn)
    {
        var inGroup = members.ToHashSet();
        // Depth-first from each member in key order; an edge back into the current path is ignored (breaks the cycle).
        var state = new Dictionary<int, int>(); // 1 = on the path, 2 = done
        List<int> post = [];
        var reversed = new HashSet<(int, int)>();
        foreach (var start in members)
        {
            if (state.ContainsKey(start)) continue;
            var stack = new Stack<(int Node, int Next)>();
            stack.Push((start, 0));
            state[start] = 1;
            while (stack.Count > 0)
            {
                var (v, next) = stack.Pop();
                if (next < children[v].Count)
                {
                    stack.Push((v, next + 1));
                    var w = children[v][next];
                    if (!inGroup.Contains(w)) continue;
                    if (!state.TryGetValue(w, out var s)) { state[w] = 1; stack.Push((w, 0)); }
                    else if (s == 1) reversed.Add((v, w));
                }
                else
                {
                    state[v] = 2;
                    post.Add(v);
                }
            }
        }
        // Longest path layering in topological order (reverse post-order).
        var layer = members.ToDictionary(m => m, _ => 0);
        for (var i = post.Count - 1; i >= 0; i--)
        {
            var v = post[i];
            foreach (var w in children[v])
                if (inGroup.Contains(w) && !reversed.Contains((v, w))) layer[w] = Math.Max(layer[w], layer[v] + 1);
        }
        var layers = layer.GroupBy(kv => kv.Value).OrderBy(g => g.Key).Select(g => g.Select(kv => kv.Key).Order().ToList()).ToList();

        // Barycentre sweeps: position of each node in its layer, then reorder by the mean position of its neighbours.
        var pos = new Dictionary<int, double>();
        void Number(List<int> l) { for (var i = 0; i < l.Count; i++) pos[l[i]] = l.Count == 1 ? 0.5 : i / (double)(l.Count - 1); }
        foreach (var l in layers) Number(l);
        for (var sweep = 0; sweep < 4; sweep++)
        {
            var down = sweep % 2 == 0;
            for (var k = down ? 1 : layers.Count - 2; down ? k < layers.Count : k >= 0; k += down ? 1 : -1)
            {
                var l = layers[k];
                var keyed = l.Select((v, i) =>
                {
                    var near = (down ? parents[v] : children[v]).Where(pos.ContainsKey).ToList();
                    return (v, key: near.Count > 0 ? near.Average(n => pos[n]) : pos[v], i);
                }).OrderBy(t => t.key).ThenBy(t => t.i).Select(t => t.v).ToList();
                layers[k] = keyed;
                Number(keyed);
            }
        }

        // Columns: a layer taller than the limit wraps into several columns side by side.
        List<List<ErdNode>> columns = [];
        foreach (var l in layers)
        {
            List<ErdNode> col = [];
            double h = 0;
            foreach (var n in l.Select(i => order[i]))
            {
                if (col.Count > 0 && h + n.Height > maxColumn)
                {
                    columns.Add(col);
                    (col, h) = ([], 0);
                }
                col.Add(n);
                h += n.Height + RowGap;
            }
            columns.Add(col);
        }
        var heights = columns.Select(c => c.Sum(n => n.Height) + RowGap * (c.Count - 1)).ToList();
        var tallest = heights.Max();
        double x = 0;
        for (var i = 0; i < columns.Count; i++)
        {
            var width = columns[i].Max(n => n.Width);
            var y = (tallest - heights[i]) / 2;
            foreach (var n in columns[i])
            {
                (n.X, n.Y) = (x, Snap(y));
                y += n.Height + RowGap;
            }
            x += width + ColumnGap;
        }
        return new Block([.. columns.SelectMany(c => c)]) { Width = x - ColumnGap, Height = tallest };
    }

    /// <summary>Tables without relationships: rows of boxes, wrapped at <paramref name="width"/>.</summary>
    static Block Grid(List<ErdNode> nodes, double width)
    {
        double x = 0, y = 0, row = 0, right = 0;
        foreach (var n in nodes)
        {
            if (x > 0 && x + n.Width > width)
            {
                (x, y) = (0, y + row + LooseGap);
                row = 0;
            }
            (n.X, n.Y) = (x, y);
            x += n.Width + LooseGap;
            right = Math.Max(right, x - LooseGap);
            row = Math.Max(row, n.Height);
        }
        return new Block(nodes) { Width = right, Height = y + row };
    }
}

/// <summary>
/// Orthogonal routes for relationships: out of the referencing column's row, along a vertical channel in the gap between the two
/// boxes, into the referenced column's row. Channel positions are tried outward from the middle and scored by the boxes they
/// would cross and the routes already in that channel, so lines go around tables and don't run on top of each other.
/// </summary>
public static class ErdRouter
{
    public const double Stub = 18, Step = 10;

    public static void RouteAll(IEnumerable<ErdEdge> edges, ErdGrid<ErdNode> boxes)
    {
        var used = new Dictionary<int, List<(double Top, double Bottom)>>();
        List<ErdNode> hits = [];
        foreach (var e in edges.OrderBy(e => e.From.Key, StringComparer.Ordinal).ThenBy(e => e.ForeignKey.Name, StringComparer.Ordinal))
            Route(e, boxes, used, hits);
    }

    static void Route(ErdEdge e, ErdGrid<ErdNode> boxes, Dictionary<int, List<(double, double)>> used, List<ErdNode> hits)
    {
        var c = e.From.Bounds;
        var p = e.To.Bounds;
        var y1 = e.From.PortY(e.ForeignKey.Columns.FirstOrDefault() ?? "");
        var y2 = e.To.PortY(e.ForeignKey.RefColumns.FirstOrDefault() ?? "");
        double startX, endX, lo, hi;
        bool outward;
        if (ReferenceEquals(e.From, e.To))
        {
            (startX, endX, lo, outward) = (c.Right, c.Right, c.Right + Stub, true);
            hi = lo + 12 * Step;
            if (Math.Abs(y1 - y2) < 1) y2 = y1 + ErdMetrics.Row / 2;
        }
        else if (c.Right + 2 * Stub <= p.X)
            (startX, endX, lo, hi, outward) = (c.Right, p.X, c.Right + Stub, p.X - Stub, false);
        else if (p.Right + 2 * Stub <= c.X)
            (startX, endX, lo, hi, outward) = (c.X, p.Right, p.Right + Stub, c.X - Stub, false);
        else
        {
            // The boxes overlap horizontally: both ends on the right, the channel beyond the wider one.
            (startX, endX, outward) = (c.Right, p.Right, true);
            lo = Math.Max(c.Right, p.Right) + Stub;
            hi = lo + 12 * Step;
        }
        var mid = outward ? lo : Math.Round((lo + hi) / 2 / Step) * Step;
        var top = Math.Min(y1, y2);
        var bottom = Math.Max(y1, y2);

        var best = mid;
        var bestScore = double.MaxValue;
        for (var k = 0; k < 25; k++)
        {
            // mid, mid+10, mid-10, mid+20, … (outward routes only move away from the boxes)
            var x = outward ? lo + k * Step : mid + (k % 2 == 1 ? 1 : -1) * ((k + 1) / 2) * Step;
            if (x < lo - 0.01 || x > hi + 0.01) continue;
            double score = Crossings(boxes, hits, e, startX, x, y1) + Crossings(boxes, hits, e, x, x, top, bottom) + Crossings(boxes, hits, e, x, endX, y2);
            score *= 1000;
            if (used.TryGetValue((int)Math.Round(x), out var spans))
                foreach (var (t, b) in spans) if (t < bottom + 4 && b > top - 4) score += 10;
            score += Math.Abs(x - mid) * 0.01;
            if (score < bestScore) (best, bestScore) = (x, score);
            if (score < 1) break;
        }
        ErdPoint[] points = Math.Abs(y1 - y2) < 0.5 && !outward
            ? [new(startX, y1), new(endX, y2)]
            : [new(startX, y1), new(best, y1), new(best, y2), new(endX, y2)];

        // Every channel position crosses a box (a relationship that spans columns of tables): detour through a free row instead,
        // out of the source's side, along the gap between boxes, into the target's side.
        if (bestScore >= 1000)
        {
            var d1 = startX >= c.Right - 0.5 ? 1 : -1;
            var d2 = endX >= p.Right - 0.5 ? 1 : -1;
            var x1 = startX + d1 * (Stub + Lane(used, startX + d1 * Stub, d1));
            var x2 = endX + d2 * (Stub + Lane(used, endX + d2 * Stub, d2));
            var band = ErdRect.FromCorners(Math.Min(x1, x2), top - 800, Math.Max(x1, x2), bottom + 800);
            var rows = new SortedSet<double> { y1, y2 };
            foreach (var b in boxes.Query(band, hits))
            {
                rows.Add(b.Y - ErdLayout.RowGap / 2);
                rows.Add(b.Y + b.Height + ErdLayout.RowGap / 2);
            }
            foreach (var y in rows.OrderBy(y => Math.Abs(y - y1) + Math.Abs(y - y2)).Take(32))
            {
                double score = Crossings(boxes, hits, e, startX, x1, y1) + Crossings(boxes, hits, e, x1, x1, Math.Min(y1, y), Math.Max(y1, y))
                    + Crossings(boxes, hits, e, x1, x2, y) + Crossings(boxes, hits, e, x2, x2, Math.Min(y, y2), Math.Max(y, y2)) + Crossings(boxes, hits, e, x2, endX, y2);
                score = score * 1000 + (Math.Abs(y - y1) + Math.Abs(y - y2)) * 0.01 + 5;
                if (score >= bestScore) continue;
                bestScore = score;
                points = [new(startX, y1), new(x1, y1), new(x1, y), new(x2, y), new(x2, y2), new(endX, y2)];
                if (score < 1000) break;
            }
        }
        for (var i = 1; i < points.Length; i++)
            if (points[i].X == points[i - 1].X && points[i].Y != points[i - 1].Y)
            {
                if (!used.TryGetValue((int)Math.Round(points[i].X), out var list)) used[(int)Math.Round(points[i].X)] = list = [];
                list.Add((Math.Min(points[i].Y, points[i - 1].Y), Math.Max(points[i].Y, points[i - 1].Y)));
            }
        e.Points = points;
        e.Bounds = ErdRect.FromCorners(points.Min(q => q.X), points.Min(q => q.Y), points.Max(q => q.X), points.Max(q => q.Y)).Inflate(ErdNotation.Foot + 10);
    }

    /// <summary>An offset that keeps a stub's vertical clear of routes already at that x.</summary>
    static double Lane(Dictionary<int, List<(double, double)>> used, double x, int direction)
    {
        for (var k = 0; k < 5; k++)
            if (!used.ContainsKey((int)Math.Round(x + direction * k * Step))) return k * Step;
        return 0;
    }

    /// <summary>Boxes (other than the two ends) a horizontal or vertical segment passes through.</summary>
    static int Crossings(ErdGrid<ErdNode> boxes, List<ErdNode> hits, ErdEdge e, double x1, double x2, double y1, double? y2 = null)
    {
        var seg = ErdRect.FromCorners(x1, y1, x2, y2 ?? y1);
        var n = 0;
        foreach (var b in boxes.Query(seg.Inflate(1), hits))
        {
            if (ReferenceEquals(b, e.From) || ReferenceEquals(b, e.To)) continue;
            var r = b.Bounds.Inflate(-1);
            if (seg.X <= r.Right && seg.Right >= r.X && seg.Y <= r.Bottom && seg.Bottom >= r.Y) n++;
        }
        return n;
    }
}
