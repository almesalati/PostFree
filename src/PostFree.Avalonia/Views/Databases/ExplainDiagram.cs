using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using PostFree.Core.Sql;

namespace PostFree.Desktop.Views;

/// <summary>
/// A query plan as an editable diagram, drawn by one control. Data flows left to right: the scans at the left feed the joins, sorts
/// and aggregates to their right, into the result node at the far right. Each node is a card (operation, relation, its own time or
/// cost share, actual vs estimated rows, ⚠ when they are off tenfold, a share bar); its left strip and border warm with its share of
/// the plan (<see cref="PlanNode.Heat"/>). An edge is an arrow into the node it feeds, thicker with the rows it carries and labelled
/// with them. Drag a node to move it (8 px grid; its edges follow, <see cref="ResetLayout"/> undoes), drag the background to pan,
/// the wheel zooms around the pointer, double-click fits, a click selects a node (<see cref="SelectedNode"/>, two-way), hovering
/// lights a node's edges and shows its details. Only cards in view are drawn; texts are cached per plan and theme.
/// </summary>
// NOTE: moved nodes are kept for the plan on screen only; a new Explain starts from the automatic layout. Keying positions by the
// node's path in the plan would keep them across runs of the same statement.
public sealed class ExplainDiagram : Control
{
    public static readonly StyledProperty<PlanNode?> RootProperty = AvaloniaProperty.Register<ExplainDiagram, PlanNode?>(nameof(Root));
    public static readonly StyledProperty<PlanNode?> SelectedNodeProperty =
        AvaloniaProperty.Register<ExplainDiagram, PlanNode?>(nameof(SelectedNode), defaultBindingMode: BindingMode.TwoWay);
    public static readonly DirectProperty<ExplainDiagram, double> ZoomProperty = AvaloniaProperty.RegisterDirect<ExplainDiagram, double>(nameof(Zoom), d => d.Zoom);
    public static readonly DirectProperty<ExplainDiagram, bool> HasMovedNodesProperty =
        AvaloniaProperty.RegisterDirect<ExplainDiagram, bool>(nameof(HasMovedNodes), d => d.HasMovedNodes);

    const double MinZoom = 0.15, MaxZoom = 3, ReadableZoom = 0.8, FitMargin = 24, Strip = 5, DragThreshold = 4, Snap = 8, LabelZoom = 0.6;

    static ExplainDiagram() => AffectsRender<ExplainDiagram>(SelectedNodeProperty);

    /// <summary>The automatic layout; <see cref="_moved"/> overrides it for the nodes dragged elsewhere.</summary>
    readonly Dictionary<PlanNode, Rect> _boxes = [];
    readonly Dictionary<PlanNode, Point> _moved = [];
    /// <summary>Each node's parent (the node it feeds); the root has none.</summary>
    readonly Dictionary<PlanNode, PlanNode> _parents = [];
    /// <summary>The arrow from each child into its parent, in plan space: built once per layout or move, not per frame.</summary>
    readonly Dictionary<PlanNode, (StreamGeometry Curve, StreamGeometry Head, Point Mid)> _edges = [];
    readonly Dictionary<PlanNode, (TextLayout Title, TextLayout? Detail, TextLayout Numbers, TextLayout Rows)> _texts = [];
    readonly Dictionary<PlanNode, TextLayout> _edgeLabels = [];
    Vector _pan;
    double _zoom = 1;
    bool _fitPending = true, _dragging, _hasMoved;
    Point? _press;
    Vector _panAtPress, _grip;
    PlanNode? _held, _hover;
    Cursor? _hand, _move;

    public ExplainDiagram()
    {
        ClipToBounds = true;
        Focusable = true;
        ActualThemeVariantChanged += (_, _) =>
        {
            ClearTexts();
            InvalidateVisual();
        };
    }

    public PlanNode? Root { get => GetValue(RootProperty); set => SetValue(RootProperty, value); }
    public PlanNode? SelectedNode { get => GetValue(SelectedNodeProperty); set => SetValue(SelectedNodeProperty, value); }

    /// <summary>1 = 100%.</summary>
    public double Zoom { get => _zoom; private set => SetAndRaise(ZoomProperty, ref _zoom, value); }

    /// <summary>Some node was dragged away from the automatic layout.</summary>
    public bool HasMovedNodes { get => _hasMoved; private set => SetAndRaise(HasMovedNodesProperty, ref _hasMoved, value); }

    double FontSize => TextElement.GetFontSize(this);
    double CaptionSize => this.TryFindResource("CaptionTextBlockFontSize", ActualThemeVariant, out var c) && c is double d ? d : FontSize - 2;
    double CardWidth => Math.Ceiling(FontSize * 21);
    /// <summary>Title, detail, numbers and rows lines, the share bar and padding.</summary>
    double CardHeight => Math.Ceiling(FontSize * 1.4 + CaptionSize * 1.4 * 3 + 26);
    double GapX => Math.Ceiling(FontSize * 7); // room for an edge's rows label
    double GapY => Math.Ceiling(FontSize * 1.2);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SelectedNodeProperty && change.NewValue is PlanNode selected) BringIntoView(selected);
        if (change.Property != RootProperty) return;
        Layout();
        _fitPending = true;
        if (IsEffectivelyVisible) FitView();
        InvalidateVisual();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (!_fitPending) return;
        FitView();
        InvalidateVisual();
    }

    /// <summary>A tidy tree on its side: depth from the right (the root), leaves stacked top to bottom, a parent centred on its children.</summary>
    void Layout()
    {
        _boxes.Clear();
        _moved.Clear();
        _parents.Clear();
        _edges.Clear();
        ClearTexts();
        (_held, _hover, _press) = (null, null, null);
        HasMovedNodes = false;
        if (Root is not { } root) return;
        var (w, h, gx, gy) = (CardWidth, CardHeight, GapX, GapY);
        var depth = Depth(root);
        var nextY = 0.0;
        double Place(PlanNode node, int level)
        {
            double y;
            if (node.Children.Count == 0)
            {
                y = nextY;
                nextY += h + gy;
            }
            else
            {
                foreach (var c in node.Children) _parents[c] = node;
                var ys = node.Children.Select(c => Place(c, level + 1)).ToList();
                y = (ys[0] + ys[^1]) / 2;
            }
            _boxes[node] = new Rect((depth - level) * (w + gx), y, w, h);
            return y;
        }
        Place(root, 0);
    }

    static int Depth(PlanNode n) => n.Children.Count == 0 ? 0 : 1 + n.Children.Max(Depth);

    /// <summary>A node's card: where it was dragged to, else its place in the automatic layout.</summary>
    Rect Box(PlanNode n) => _moved.Count > 0 && _moved.TryGetValue(n, out var p) ? new Rect(p, _boxes[n].Size) : _boxes[n];

    /// <summary>Every card's extent, in plan space.</summary>
    Rect ContentBounds()
    {
        Rect? all = null;
        foreach (var n in _boxes.Keys) all = all is { } a ? a.Union(Box(n)) : Box(n);
        return all ?? default;
    }

    void ClearTexts()
    {
        foreach (var (title, detail, numbers, rows) in _texts.Values)
        {
            title.Dispose();
            detail?.Dispose();
            numbers.Dispose();
            rows.Dispose();
        }
        _texts.Clear();
        foreach (var label in _edgeLabels.Values) label.Dispose();
        _edgeLabels.Clear();
    }

    /// <summary>The whole plan in view, at most at 100%.</summary>
    public void Fit()
    {
        FitView(MinZoom); // the whole plan, however small
        InvalidateVisual();
    }

    /// <summary>Puts every node back where the automatic layout has it.</summary>
    public void ResetLayout()
    {
        if (_moved.Count == 0) return;
        _moved.Clear();
        _edges.Clear();
        HasMovedNodes = false;
        InvalidateVisual();
    }

    /// <summary>Zooms around the middle of the view by <paramref name="factor"/>.</summary>
    public void ZoomBy(double factor) => ZoomAt(new Point(Bounds.Width / 2, Bounds.Height / 2), factor);

    void ZoomAt(Point at, double factor)
    {
        var zoom = Math.Clamp(_zoom * factor, MinZoom, MaxZoom);
        _pan = at - (at - _pan) * (zoom / _zoom);
        Zoom = zoom;
        InvalidateVisual();
    }

    /// <summary>Fit's zoom and pan without a redraw request. Never from Render: <see cref="Zoom"/> is bound (the zoom label), and a
    /// binding that changes a visual during the render pass throws. A new plan fits here or, before its first size, on that size.</summary>
    void FitView(double floor = ReadableZoom)
    {
        var content = ContentBounds();
        if (content.Width <= 0 || Bounds.Width <= 0) return;
        // Never below a readable size on the first view: a plan larger than that starts at its result (the right) and pans.
        var zoom = Math.Clamp(Math.Min((Bounds.Width - 2 * FitMargin) / content.Width, (Bounds.Height - 2 * FitMargin) / content.Height), floor, 1);
        var (w, h) = (content.Width * zoom, content.Height * zoom);
        var root = Root is { } r && _boxes.ContainsKey(r) ? (Box(r).Center.Y - content.Y) * zoom : h / 2;
        var x = w <= Bounds.Width ? (Bounds.Width - w) / 2 : Bounds.Width - w - FitMargin;
        var y = h <= Bounds.Height ? (Bounds.Height - h) / 2 : Bounds.Height / 2 - root;
        _pan = new Vector(x - content.X * zoom, y - content.Y * zoom);
        Zoom = zoom;
        _fitPending = false;
        if (SelectedNode is { } selected) BringIntoView(selected); // a plan wider than the view starts at its root, the selection may be off it
    }

    /// <summary>Pans just enough to show <paramref name="node"/> (arrows walking off screen).</summary>
    void BringIntoView(PlanNode node)
    {
        if (ScreenRectOf(node) is not { } r || Bounds.Width <= 0 || new Rect(Bounds.Size).Contains(r)) return;
        var dx = r.Left < FitMargin ? FitMargin - r.Left : r.Right > Bounds.Width - FitMargin ? Bounds.Width - FitMargin - r.Right : 0;
        var dy = r.Top < FitMargin ? FitMargin - r.Top : r.Bottom > Bounds.Height - FitMargin ? Bounds.Height - FitMargin - r.Bottom : 0;
        _pan += new Vector(dx, dy);
        InvalidateVisual();
    }

    IBrush? Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var v) ? v as IBrush : null;

    /// <summary>One trimmed line, laid out once (a TextLayout keeps its shaped line; a FormattedText is laid out again on every draw).</summary>
    TextLayout Text(string text, double size, IBrush? brush, FontWeight weight = FontWeight.Normal, bool mono = false, double? maxWidth = null) =>
        new(text, new Typeface(mono && this.TryFindResource("MonoFont", ActualThemeVariant, out var f) && f is FontFamily ff ? ff : TextElement.GetFontFamily(this), FontStyle.Normal, weight),
            size, brush, textTrimming: TextTrimming.CharacterEllipsis, maxWidth: maxWidth ?? CardWidth - Strip - 16, maxLines: 1);

    static string RowCount(double rows) => rows == 1 ? "1 row" : $"{rows.ToString("N0", CultureInfo.CurrentCulture)} rows";

    static string Numbers(PlanNode n)
    {
        var share = n.Heat >= 0.01 ? $" · {n.Heat.ToString("0%", CultureInfo.CurrentCulture)}" : "";
        return n.ActualTotalMs is not null ? $"{ExplainPlan.Ms(n.ExclusiveMs)} self{share}"
            : n.TotalCost is { } cost ? $"cost {cost.ToString("0.##", CultureInfo.CurrentCulture)}{share}" : share.TrimStart(' ', '·');
    }

    static bool Misestimated(PlanNode n) => n.Misestimate is { } m && (m >= 10 || m <= 0.1);

    static string Rows(PlanNode n) => n.PlanRows is { } p
        ? n.ActualRows is { } a ? $"{a.ToString("N0", CultureInfo.CurrentCulture)} of {RowCount(p)}{(Misestimated(n) ? " ⚠" : "")}" : $"{RowCount(p)} est."
        : "";

    (TextLayout Title, TextLayout? Detail, TextLayout Numbers, TextLayout Rows) TextsOf(PlanNode n)
    {
        if (_texts.TryGetValue(n, out var t)) return t;
        var caption = CaptionSize;
        var (primary, secondary) = (Brush("TextFillColorPrimaryBrush"), Brush("TextFillColorSecondaryBrush"));
        var detail = n.Details.FirstOrDefault() is { Length: > 0 } d ? Text(d, caption, secondary, mono: true) : null;
        return _texts[n] = (Text(n.Title, FontSize, primary, FontWeight.SemiBold), detail, Text(Numbers(n), caption, secondary),
            Text(Rows(n), caption, Misestimated(n) ? Brush("SystemFillColorCautionBrush") : secondary));
    }

    /// <summary>The arrow from <paramref name="child"/> into its parent: out of the side facing the parent, into the parent's near side
    /// (stacked cards loop out to the right), with a head sized to the edge's width.</summary>
    (StreamGeometry Curve, StreamGeometry Head, Point Mid) EdgeOf(PlanNode child, PlanNode parent, double width)
    {
        if (_edges.TryGetValue(child, out var cached)) return cached;
        var (from, to) = (Box(child), Box(parent));
        var forward = to.Left >= from.Right;
        var dir = forward ? 1 : -1;
        var outward = forward || to.Right > from.Left ? 1 : -1;
        var headLength = 6 + width * 1.5;
        var tip = new Point(forward ? to.Left : to.Right, to.Center.Y);
        var (a, b) = (new Point(outward > 0 ? from.Right : from.Left, from.Center.Y), new Point(tip.X - headLength * dir, tip.Y));
        var bend = Math.Max(40, Math.Abs(b.X - a.X) / 2);
        var (c1, c2) = (new Point(a.X + outward * bend, a.Y), new Point(b.X - dir * Math.Min(bend, GapX), b.Y));
        var curve = new StreamGeometry();
        using (var g = curve.Open())
        {
            g.BeginFigure(a, false);
            g.CubicBezierTo(c1, c2, b);
            g.EndFigure(false);
        }
        var head = new StreamGeometry();
        var half = 3 + width;
        using (var g = head.Open())
        {
            g.BeginFigure(tip, true);
            g.LineTo(new Point(tip.X - headLength * dir, tip.Y - half));
            g.LineTo(new Point(tip.X - headLength * dir, tip.Y + half));
            g.EndFigure(true);
        }
        var mid = Bezier(a, c1, c2, b, 0.5);
        return _edges[child] = (curve, head, mid);
    }

    static Point Bezier(Point a, Point b, Point c, Point d, double t)
    {
        var u = 1 - t;
        return a * (u * u * u) + b * (3 * u * u * t) + c * (3 * u * t * t) + d * (t * t * t);
    }

    /// <summary>The rows an edge carries per run of its parent: actual (all loops) when analyzed, else the estimate.</summary>
    static double? EdgeRows(PlanNode child) => child.ActualRows is { } a ? a * (child.Loops ?? 1) : child.PlanRows;

    public override void Render(DrawingContext context)
    {
        if (Root is null) return;
        using var _ = context.PushTransform(Matrix.CreateScale(_zoom, _zoom) * Matrix.CreateTranslation(_pan));
        var view = new Rect(-_pan.X / _zoom, -_pan.Y / _zoom, Bounds.Width / _zoom, Bounds.Height / _zoom);
        var focus = _held ?? _hover ?? SelectedNode;

        // Edges first: arrows from each input into the node it feeds, thicker with more rows; the focused node's lit.
        var (edge, hot, accent, card, stroke) = (Brush("TextFillColorTertiaryBrush"), Brush("SystemFillColorCriticalBrush"),
            Brush("AccentFillColorDefaultBrush"), Brush("CardBackgroundFillColorDefaultBrush"), Brush("CardStrokeColorDefaultBrush"));
        var labels = _zoom >= LabelZoom;
        var pillFill = Brush("SolidBackgroundFillColorBaseBrush");
        foreach (var (child, parent) in _parents)
        {
            var (from, to) = (Box(child), Box(parent));
            if (!from.Union(to).Inflate(new Thickness(60, 16)).Intersects(view)) continue;
            var rows = EdgeRows(child);
            var width = Math.Clamp(1 + Math.Log10((rows ?? 1) + 1), 1, 8);
            var lit = focus is not null && (ReferenceEquals(focus, child) || ReferenceEquals(focus, parent));
            var brush = lit ? accent : child.Heat >= 0.3 ? hot : edge;
            var (curve, head, mid) = EdgeOf(child, parent, width);
            context.DrawGeometry(null, new Pen(brush, width / Math.Sqrt(_zoom), lineCap: PenLineCap.Round), curve);
            context.DrawGeometry(brush, null, head);
            if (!labels || rows is not { } r) continue;
            if (!_edgeLabels.TryGetValue(child, out var label))
                _edgeLabels[child] = label = Text(RowCount(r), CaptionSize, Brush("TextFillColorSecondaryBrush"), maxWidth: GapX * 2);
            if (Math.Abs(to.Center.X - from.Center.X) - from.Width < label.Width + 24) continue; // no room beside the arrow
            var pill = new Rect(mid.X - label.Width / 2 - 5, mid.Y - label.Height / 2 - 1, label.Width + 10, label.Height + 2);
            context.DrawRectangle(pillFill, new Pen(lit ? accent : stroke), pill, pill.Height / 2, pill.Height / 2); // opaque: the line stops under it
            label.Draw(context, new Point(pill.X + 5, pill.Y + 1));
        }

        // Cards; the one held or hovered last, over any it was moved onto.
        var top = _held ?? _hover;
        foreach (var node in _boxes.Keys)
            if (!ReferenceEquals(node, top)) DrawCard(context, node, view, card, stroke, accent);
        if (top is not null) DrawCard(context, top, view, card, stroke, accent);
    }

    void DrawCard(DrawingContext context, PlanNode node, Rect view, IBrush? card, IBrush? stroke, IBrush? accent)
    {
        var box = Box(node);
        if (!view.Intersects(box)) return;
        var critical = (Brush("SystemFillColorCriticalBrush") as ISolidColorBrush)?.Color ?? Colors.OrangeRed;
        var selected = ReferenceEquals(node, SelectedNode);
        var hovered = ReferenceEquals(node, _hover) || ReferenceEquals(node, _held);
        var heat = new SolidColorBrush(critical, 0.15 + 0.85 * node.Heat);
        var border = selected ? new Pen(accent, 2) : hovered ? new Pen(accent, 1) : new Pen(node.Heat >= 0.3 ? heat : stroke, 1);
        context.DrawRectangle(card, border, box, 4, 4);
        using (context.PushClip(new RoundedRect(box, 4)))
            context.DrawRectangle(heat, null, new Rect(box.X, box.Y, Strip, box.Height));
        if (_zoom < 0.35) return; // too small to read: cards and heat only
        var t = TextsOf(node);
        var x = box.X + Strip + 8;
        var y = box.Y + 7;
        t.Title.Draw(context, new Point(x, y));
        y += t.Title.Height + 2;
        if (t.Detail is { } detail)
        {
            detail.Draw(context, new Point(x, y));
            y += detail.Height + 1;
        }
        t.Numbers.Draw(context, new Point(x, y));
        t.Rows.Draw(context, new Point(x, y + t.Numbers.Height + 1));
        // The node's share of the plan's time (or cost) as a bar along the bottom.
        var track = new Rect(x, box.Bottom - 8, box.Right - 8 - x, 3);
        context.DrawRectangle(Brush("SubtleFillColorSecondaryBrush"), null, track, 1.5, 1.5);
        if (node.Heat > 0) context.DrawRectangle(new SolidColorBrush(critical, 0.45 + 0.55 * node.Heat), null, track.WithWidth(Math.Max(3, track.Width * node.Heat)), 1.5, 1.5);
    }

    /// <summary>Where <paramref name="node"/>'s card is on screen, at the current pan and zoom (null when it isn't in the plan).</summary>
    internal Rect? ScreenRectOf(PlanNode node) =>
        _boxes.ContainsKey(node) && Box(node) is var b ? new Rect(b.X * _zoom + _pan.X, b.Y * _zoom + _pan.Y, b.Width * _zoom, b.Height * _zoom) : null;

    Point World(Point p) => new((p.X - _pan.X) / _zoom, (p.Y - _pan.Y) / _zoom);

    /// <summary>The card under <paramref name="p"/>, the one drawn on top first.</summary>
    PlanNode? NodeAt(Point p)
    {
        var world = World(p);
        if ((_held ?? _hover) is { } top && Box(top).Contains(world)) return top;
        foreach (var node in _boxes.Keys) if (Box(node).Contains(world)) return node;
        return null;
    }

    /// <summary>A node's full details, for the hover tip.</summary>
    static string Describe(PlanNode n)
    {
        var text = new StringBuilder(n.Title);
        foreach (var d in n.Details) text.Append('\n').Append(d);
        if (Numbers(n) is { Length: > 0 } numbers) text.Append('\n').Append(numbers);
        if (Rows(n) is { Length: > 0 } rows) text.Append('\n').Append(rows);
        if (n.Loops is { } loops and > 1) text.Append('\n').Append(loops.ToString("N0", CultureInfo.CurrentCulture)).Append(" loops");
        return text.Append("\n\nDrag to move it, click for its details").ToString();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        var at = e.GetPosition(this);
        if (e.ClickCount == 2)
        {
            if (NodeAt(at) is null) Fit();
            return;
        }
        (_press, _panAtPress, _dragging, _held) = (at, _pan, false, NodeAt(at));
        if (_held is not null) _grip = World(at) - Box(_held).TopLeft;
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var at = e.GetPosition(this);
        if (_press is not { } press)
        {
            Hover(NodeAt(at));
            return;
        }
        var delta = at - press;
        if (!_dragging && Math.Abs(delta.X) + Math.Abs(delta.Y) < DragThreshold) return;
        _dragging = true;
        if (_held is { } node)
        {
            Cursor = _move ??= new Cursor(StandardCursorType.SizeAll);
            ToolTip.SetTip(this, null);
            var to = World(at) - _grip;
            _moved[node] = new Point(Math.Round(to.X / Snap) * Snap, Math.Round(to.Y / Snap) * Snap);
            _edges.Remove(node); // its arrow out and its inputs' arrows in follow it
            foreach (var child in node.Children) _edges.Remove(child);
            HasMovedNodes = true;
        }
        else _pan = _panAtPress + delta;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_press is null) return;
        if (_held is { } node && (!_dragging || _moved.ContainsKey(node))) SelectedNode = node; // a click, or the node just moved
        (_press, _held) = (null, null);
        e.Pointer.Capture(null);
        (Cursor, _hover) = (null, null);
        Hover(NodeAt(e.GetPosition(this)));
        InvalidateVisual();
    }

    void Hover(PlanNode? node)
    {
        if (ReferenceEquals(node, _hover)) return;
        _hover = node;
        Cursor = node is null ? null : _hand ??= new Cursor(StandardCursorType.Hand);
        ToolTip.SetTip(this, node is null ? null : Describe(node));
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_press is null) Hover(null);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        ZoomAt(e.GetPosition(this), e.Delta.Y > 0 ? 1.15 : 1 / 1.15);
        e.Handled = true;
    }

    /// <summary>Arrows walk the plan: left to a node's first input, right to the node it feeds, up / down among siblings.
    /// + and - zoom, 0 fits.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.Key)
        {
            case Key.Add or Key.OemPlus: ZoomBy(1.15); e.Handled = true; return;
            case Key.Subtract or Key.OemMinus: ZoomBy(1 / 1.15); e.Handled = true; return;
            case Key.D0 or Key.NumPad0: Fit(); e.Handled = true; return;
        }
        if (Root is null || SelectedNode is not { } at) return;
        var parent = _parents.GetValueOrDefault(at);
        PlanNode? next = e.Key switch
        {
            Key.Left => at.Children.FirstOrDefault(),
            Key.Right => parent,
            Key.Up when parent is not null => parent.Children.ElementAtOrDefault(parent.Children.IndexOf(at) - 1),
            Key.Down when parent is not null => parent.Children.ElementAtOrDefault(parent.Children.IndexOf(at) + 1),
            _ => null,
        };
        if (next is null) return;
        SelectedNode = next;
        e.Handled = true;
    }
}
