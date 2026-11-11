using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.VisualTree;
using PostFree.Core.Brokers;

namespace PostFree.Desktop.Views;

/// <summary>
/// A virtual host's routing drawn as a map (<see cref="RabbitTopology"/>): exchanges on the left, the exchanges they feed next,
/// queues on the right, each binding a curve labelled with its routing keys. A node's colour stripe is its type, a queue's bar
/// its depth against the deepest queue. Hovering a node lights its bindings and dims the rest; double-click opens its tab,
/// right-click its actions (<see cref="NodeMenu"/>). Drag a node to move it (on an 8 px grid): <see cref="Positions"/> holds the
/// moved ones, the others keep the layered layout, and <see cref="LayoutChanged"/> reports a move when it ends. Bindings follow
/// whichever way the nodes now face.
/// One control, sized to the map (it scrolls in a ScrollViewer): only the nodes and bindings in view are drawn, and a node's
/// text is shaped the first time it comes into view, kept until the map or the theme changes.
/// </summary>
public sealed class BrokerTopologyMap : Control
{
    public static readonly StyledProperty<RabbitTopology?> TopologyProperty = AvaloniaProperty.Register<BrokerTopologyMap, RabbitTopology?>(nameof(Topology));

    /// <summary>Moved nodes' top-left corners by <see cref="TopologyNode.Key"/> (the rest keep the automatic layout).</summary>
    public static readonly StyledProperty<IReadOnlyDictionary<string, (double X, double Y)>?> PositionsProperty =
        AvaloniaProperty.Register<BrokerTopologyMap, IReadOnlyDictionary<string, (double X, double Y)>?>(nameof(Positions));

    const double NodeW = 250, NodeH = 50, Gap = 140, RowH = 64, Pad = 16;

    /// <summary>Colour slot by type: exchanges direct, fanout, topic, headers (others: violet); queues classic, quorum, stream.</summary>
    public static int Slot(TopologyNode n) => n.IsQueue
        ? n.Type switch { "quorum" => 5, "stream" => 7, _ => 4 }
        : n.Type.Split(' ')[0] switch { "direct" => 0, "fanout" => 1, "topic" => 2, "headers" => 3, _ => 6 };

    FormattedText?[] _names = [], _details = [], _keys = [];
    bool[] _keyShaped = [];
    /// <summary>Each binding's curve and arrowhead, built once per layout (cleared when the map or a node's place changes).</summary>
    StreamGeometry?[] _curves = [], _heads = [];
    Look? _theme;
    ScrollViewer? _scroller;
    int _hover = -1;
    double _maxLoad;
    Cursor? _hand, _move;
    readonly Dictionary<string, Point> _moved = new(StringComparer.Ordinal);
    /// <summary>The node being dragged (-1: none), where the pointer holds it, and whether it has moved yet.</summary>
    (int Node, Vector Grip, Point Start, bool Moved) _drag = (-1, default, default, false);
    const double Snap = 8, DragStart = 4;

    static BrokerTopologyMap() => AffectsMeasure<BrokerTopologyMap>(TopologyProperty, PositionsProperty);

    public BrokerTopologyMap()
    {
        ActualThemeVariantChanged += (_, _) =>
        {
            _theme = null;
            Forget();
            InvalidateVisual();
        };
        DoubleTapped += (_, e) =>
        {
            if (_hover >= 0 && Topology is { } map && _hover < map.Nodes.Count) NodeOpened?.Invoke(map.Nodes[_hover]);
            e.Handled = true;
        };
    }

    public RabbitTopology? Topology { get => GetValue(TopologyProperty); set => SetValue(TopologyProperty, value); }
    public IReadOnlyDictionary<string, (double X, double Y)>? Positions { get => GetValue(PositionsProperty); set => SetValue(PositionsProperty, value); }

    /// <summary>A drag ended: every moved node's position, to keep.</summary>
    public event Action<IReadOnlyDictionary<string, (double X, double Y)>>? LayoutChanged;

    /// <summary>A node was double-clicked.</summary>
    public event Action<TopologyNode>? NodeOpened;

    /// <summary>A node was right-clicked: the view opens its menu.</summary>
    public event Action<TopologyNode>? NodeMenu;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_hover < 0 || Topology is not { } map || _hover >= map.Nodes.Count) return;
        var point = e.GetCurrentPoint(this);
        if (point.Properties.IsRightButtonPressed) NodeMenu?.Invoke(map.Nodes[_hover]);
        else if (point.Properties.IsLeftButtonPressed && e.ClickCount == 1)
        {
            _drag = (_hover, point.Position - Box(map.Nodes[_hover]).TopLeft, point.Position, false);
            e.Pointer.Capture(this);
        }
        else return;
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag.Node < 0) return;
        var moved = _drag.Moved;
        _drag = (-1, default, default, false);
        e.Pointer.Capture(null);
        Cursor = _hover < 0 ? null : _hand;
        if (moved) LayoutChanged?.Invoke(_moved.ToDictionary(kv => kv.Key, kv => (kv.Value.X, kv.Value.Y), StringComparer.Ordinal));
    }

    /// <summary>Drags the held node: snapped to the grid, kept on the map; the map grows to hold it.</summary>
    void DragTo(Point p)
    {
        if (Topology is not { } map || _drag.Node >= map.Nodes.Count) return;
        if (!_drag.Moved && Math.Abs(p.X - _drag.Start.X) < DragStart && Math.Abs(p.Y - _drag.Start.Y) < DragStart) return; // a click, not a drag yet
        _drag.Moved = true;
        Cursor = _move ??= new Cursor(StandardCursorType.SizeAll);
        ToolTip.SetTip(this, null);
        var at = p - _drag.Grip;
        _moved[map.Nodes[_drag.Node].Key] = new(Math.Max(0, Math.Round(at.X / Snap) * Snap), Math.Max(0, Math.Round(at.Y / Snap) * Snap));
        Array.Clear(_curves);
        Array.Clear(_heads);
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PositionsProperty)
        {
            _moved.Clear();
            foreach (var (key, (x, y)) in Positions ?? new Dictionary<string, (double X, double Y)>()) _moved[key] = new(x, y);
            Array.Clear(_curves);
            Array.Clear(_heads);
            InvalidateVisual();
            return;
        }
        if (change.Property != TopologyProperty) return;
        Forget();
        if (_drag.Node >= 0 && change.GetOldValue<RabbitTopology?>() is { } was && _drag.Node < was.Nodes.Count)
        {
            // A refresh while dragging: the node stays in hand wherever it now is in the list (gone: the drag ends).
            var key = was.Nodes[_drag.Node].Key;
            _drag.Node = _hover = Topology?.Nodes.ToList().FindIndex(n => n.Key == key) ?? -1;
        }
        else _hover = -1;
        _maxLoad = Topology?.Nodes.Where(n => n.IsQueue).Select(n => n.Load).DefaultIfEmpty().Max() ?? 0;
        InvalidateVisual();
    }

    void Forget()
    {
        var (nodes, edges) = (Topology?.Nodes.Count ?? 0, Topology?.Edges.Count ?? 0);
        (_names, _details, _keys, _keyShaped) = (new FormattedText?[nodes], new FormattedText?[nodes], new FormattedText?[edges], new bool[edges]);
        (_curves, _heads) = (new StreamGeometry?[edges], new StreamGeometry?[edges]);
    }

    // Scrolling or resizing shows other nodes: draw again for the new view.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _scroller = this.FindAncestorOfType<ScrollViewer>();
        if (_scroller is not null) _scroller.ScrollChanged += OnScrolled;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_scroller is not null) _scroller.ScrollChanged -= OnScrolled;
        _scroller = null;
    }

    void OnScrolled(object? sender, ScrollChangedEventArgs e) => InvalidateVisual();

    /// <summary>The part of the map in view (the map sits at the scroll content's origin), with a margin for labels.</summary>
    Rect View() => (_scroller is { } s ? new Rect(new Point(s.Offset.X, s.Offset.Y), s.Viewport) : new Rect(Bounds.Size)).Inflate(24);

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Topology is not { Columns: > 0 } map) return default;
        var size = new Size(Pad * 2 + map.Columns * NodeW + (map.Columns - 1) * Gap, Pad * 2 + map.Rows * RowH - (RowH - NodeH));
        if (_moved.Count == 0) return size;
        foreach (var n in map.Nodes)
            if (_moved.TryGetValue(n.Key, out var p)) size = new(Math.Max(size.Width, p.X + NodeW + Pad), Math.Max(size.Height, p.Y + NodeH + Pad));
        return size;
    }

    /// <summary>A node's box: where it was moved to, else its place in the layered layout.</summary>
    Rect Box(TopologyNode n) => _moved.Count > 0 && _moved.TryGetValue(n.Key, out var p)
        ? new(p, new Size(NodeW, NodeH)) : new(Pad + n.Column * (NodeW + Gap), Pad + n.Y * RowH, NodeW, NodeH);

    sealed record Look(IBrush Text, IBrush Secondary, IBrush Fill, IPen Border, IPen HoverBorder, IPen Edge, IPen EdgeLit, IPen EdgeDim,
        IBrush Arrow, IBrush ArrowLit, IBrush Pill, IBrush Accent, IBrush Track, Typeface Face, Typeface Strong, Typeface Mono, double Size);

    Look T()
    {
        if (_theme is not null) return _theme;
        IBrush B(string key, IBrush fallback) => this.TryFindResource(key, ActualThemeVariant, out var v) && v is IBrush b ? b : fallback;
        static Color C(IBrush b) => b is ISolidColorBrush s ? s.Color : Colors.Gray;
        var strong = C(B("ControlStrongStrokeColorDefaultBrush", Brushes.Gray));
        var accent = B("AccentFillColorDefaultBrush", Brushes.DodgerBlue);
        var family = TextElement.GetFontFamily(this);
        return _theme = new(B("TextFillColorPrimaryBrush", Brushes.Black), B("TextFillColorSecondaryBrush", Brushes.Gray),
            B("SolidBackgroundFillColorTertiaryBrush", Brushes.White), new ImmutablePen(B("ControlStrokeColorDefaultBrush", Brushes.Gray).ToImmutable(), 1),
            new ImmutablePen(accent.ToImmutable(), 2),
            new ImmutablePen(new ImmutableSolidColorBrush(strong, 0.55), 1.5), new ImmutablePen(accent.ToImmutable(), 2), new ImmutablePen(new ImmutableSolidColorBrush(strong, 0.14), 1.5),
            new ImmutableSolidColorBrush(strong, 0.7), accent.ToImmutable(), B("SolidBackgroundFillColorBaseBrush", Brushes.White), accent,
            new ImmutableSolidColorBrush(strong, 0.18),
            new Typeface(family), new Typeface(family, FontStyle.Normal, FontWeight.SemiBold),
            new Typeface(this.TryFindResource("MonoFont", ActualThemeVariant, out var mono) && mono is FontFamily m ? m : family),
            this.TryFindResource("CaptionTextBlockFontSize", ActualThemeVariant, out var size) && size is double d ? d : 12);
    }

    FormattedText Text(string text, IBrush brush, Typeface face, double size, double width) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, size, brush) { MaxTextWidth = width, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };

    public override void Render(DrawingContext context)
    {
        if (Topology is not { Nodes.Count: > 0 } map) return;
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size)); // hit-testable between nodes: leaving a node clears its hover
        var t = T();
        if (_names.Length != map.Nodes.Count || _keys.Length != map.Edges.Count) Forget();
        var view = View();

        // Bindings under the nodes: lit when they touch the hovered node, dimmed when another is hovered. Labels of bindings into
        // the same node step back along their curves, one gap each, so they don't sit on each other.
        var into = new int[map.Nodes.Count];
        for (var i = 0; i < map.Edges.Count; i++)
        {
            var e = map.Edges[i];
            var (from, to) = (Box(map.Nodes[e.From]), Box(map.Nodes[e.To]));
            var step = e.Keys.Length > 0 ? into[e.To]++ : 0; // counted for every binding, so a label keeps its place as the view moves
            if (!from.Union(to).Inflate(new Thickness(60, 12)).Intersects(view)) continue;
            var lit = _hover >= 0 && (e.From == _hover || e.To == _hover);
            var (pen, arrow) = _hover < 0 ? (t.Edge, t.Arrow) : lit ? (t.EdgeLit, t.ArrowLit) : (t.EdgeDim, (IBrush)Brushes.Transparent);
            // Out of the side facing the target, into its near side (dir +1: from the left); stacked boxes loop out to the right.
            var forward = to.Left >= from.Right;
            var dir = forward ? 1 : -1;
            var outward = forward || to.Right > from.Left ? 1 : -1;
            var tip = new Point(forward ? to.Left : to.Right, to.Center.Y);
            var (a, b) = (new Point(outward > 0 ? from.Right : from.Left, from.Center.Y), new Point(tip.X - 6 * dir, tip.Y));
            var bend = Math.Max(40, Math.Abs(b.X - a.X) / 2);
            var (c1, c2) = (new Point(a.X + outward * bend, a.Y), new Point(b.X - dir * Math.Min(bend, Gap / 2), b.Y));
            if (_curves[i] is not { } curve)
            {
                _curves[i] = curve = new StreamGeometry();
                using var g = curve.Open();
                g.BeginFigure(a, false);
                g.CubicBezierTo(c1, c2, b);
                g.EndFigure(false);
            }
            context.DrawGeometry(null, pen, curve);
            if (view.Contains(tip))
            {
                if (_heads[i] is not { } head)
                {
                    _heads[i] = head = new StreamGeometry();
                    using var g = head.Open();
                    g.BeginFigure(tip, true);
                    g.LineTo(new Point(tip.X - 7 * dir, tip.Y - 4));
                    g.LineTo(new Point(tip.X - 7 * dir, tip.Y + 4));
                    g.EndFigure(true);
                }
                context.DrawGeometry(arrow, null, head);
            }
            if (e.Keys.Length > 0 && (_hover < 0 || lit))
            {
                // The label sits in the gap before the target, on the curve: the point of the curve closest to the gap's middle
                // (a binding drawn backwards or looping: halfway along, stepped back the same way).
                var at = b;
                if (forward)
                {
                    var gx = Math.Max(from.Right + Gap / 2, to.Left - Gap / 2 - step * Gap * 0.6);
                    for (var s = 0; s <= 24; s++)
                    {
                        var p = Bezier(a, c1, c2, b, s / 24.0);
                        if (Math.Abs(p.X - gx) < Math.Abs(at.X - gx)) at = p;
                    }
                }
                else at = Bezier(a, c1, c2, b, Math.Max(0.2, 0.6 - step * 0.12));
                // Only a label in view is shaped and drawn: a fan of bindings from one exchange crosses the view, but its labels sit
                // by their (mostly off-screen) targets. A label is never wider than the gap.
                if (!new Rect(at.X - Gap / 2, at.Y - 12, Gap, 24).Intersects(view)) continue;
                if (!_keyShaped[i]) (_keys[i], _keyShaped[i]) = (Text(e.Keys, t.Secondary, t.Mono, t.Size - 1, Gap - 20), true);
                if (_keys[i] is not { } key) continue;
                var r = new Rect(at.X - key.Width / 2 - 4, at.Y - key.Height / 2 - 1, key.Width + 8, key.Height + 2);
                context.DrawRectangle(t.Pill, null, r, 3, 3);
                context.DrawText(key, new Point(r.X + 4, r.Y + 1));
            }
        }

        // Nodes; the hovered (or dragged) one last, over any it was moved onto.
        for (var k = 0; k <= map.Nodes.Count; k++)
        {
            var i = k == map.Nodes.Count ? _hover : k == _hover ? -1 : k;
            if (i < 0 || i >= map.Nodes.Count) continue;
            var n = map.Nodes[i];
            var box = Box(n);
            if (!box.Intersects(view)) continue;
            var name = _names[i] ??= Text(n.Name, t.Text, t.Strong, t.Size + 1, NodeW - 24);
            var detail = _details[i] ??= Text($"{n.Type} · {n.Detail}", t.Secondary, t.Face, t.Size - 1, NodeW - 24);
            context.DrawRectangle(t.Fill, i == _hover ? t.HoverBorder : t.Border, box, 6, 6);
            using (context.PushClip(new RoundedRect(box, 6)))
                context.DrawRectangle(BrokerTimeChart.SeriesBrush(this, Slot(n)), null, new Rect(box.X, box.Y, 4, box.Height));
            context.DrawText(name, new Point(box.X + 14, box.Y + 7));
            context.DrawText(detail, new Point(box.X + 14, box.Y + 26));
            if (n.IsQueue && _maxLoad > 0)
            {
                var track = new Rect(box.X + 14, box.Bottom - 7, NodeW - 28, 3);
                context.DrawRectangle(t.Track, null, track, 1.5, 1.5);
                if (n.Load > 0) context.DrawRectangle(t.Accent, null, track.WithWidth(Math.Max(3, track.Width * n.Load / _maxLoad)), 1.5, 1.5);
            }
        }
    }

    static Point Bezier(Point a, Point b, Point c, Point d, double t)
    {
        var u = 1 - t;
        return new(u * u * u * a.X + 3 * u * u * t * b.X + 3 * u * t * t * c.X + t * t * t * d.X, u * u * u * a.Y + 3 * u * u * t * b.Y + 3 * u * t * t * c.Y + t * t * t * d.Y);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        if (_drag.Node >= 0)
        {
            DragTo(p);
            return;
        }
        var hover = -1;
        if (Topology is { } map)
            for (var i = map.Nodes.Count - 1; i >= 0 && hover < 0; i--) // the topmost (drawn last) first
                if (Box(map.Nodes[i]).Contains(p)) hover = i;
        if (_hover >= 0 && Topology is { } m2 && _hover < m2.Nodes.Count && Box(m2.Nodes[_hover]).Contains(p)) hover = _hover; // drawn on top
        if (hover == _hover) return;
        _hover = hover;
        Cursor = hover < 0 ? null : _hand ??= new Cursor(StandardCursorType.Hand);
        ToolTip.SetTip(this, hover < 0 ? null : Tip(Topology!, hover));
        InvalidateVisual();
    }

    /// <summary>A node's full name, details and bindings (names and keys are cut to fit the map).</summary>
    static string Tip(RabbitTopology map, int i)
    {
        var n = map.Nodes[i];
        var lines = new List<string> { $"{(n.IsQueue ? "Queue" : "Exchange")} {n.Name} ({n.Type})", n.Detail };
        lines.AddRange(map.Edges.Where(e => e.From == i).Select(e => $"→ {map.Nodes[e.To].Name}{(e.Keys.Length > 0 ? $"  [{e.Keys}]" : "")}"));
        lines.AddRange(map.Edges.Where(e => e.To == i).Select(e => $"← {map.Nodes[e.From].Name}{(e.Keys.Length > 0 ? $"  [{e.Keys}]" : "")}"));
        lines.Add("Drag to move, double-click to open, right-click for its actions");
        return string.Join('\n', lines);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hover < 0 || _drag.Node >= 0) return;
        _hover = -1;
        Cursor = null;
        InvalidateVisual();
    }
}
