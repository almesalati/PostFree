using System.Globalization;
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
/// A query plan as a diagram, drawn by one control. Data flows left to right: the scans at the left feed the joins, sorts and
/// aggregates to their right, into the result node at the far right. Each node is a card (operation, relation, its own time or cost
/// share, actual vs estimated rows, ⚠ when they are off tenfold); its left strip and border warm with its share of the plan
/// (<see cref="PlanNode.Heat"/>). An edge grows thicker with the rows it carries. Drag pans, the wheel zooms around the pointer,
/// double-click fits, a click selects a node (<see cref="SelectedNode"/>, two-way). Only cards in view are drawn; texts are cached
/// per plan and theme.
/// </summary>
public sealed class ExplainDiagram : Control
{
    public static readonly StyledProperty<PlanNode?> RootProperty = AvaloniaProperty.Register<ExplainDiagram, PlanNode?>(nameof(Root));
    public static readonly StyledProperty<PlanNode?> SelectedNodeProperty =
        AvaloniaProperty.Register<ExplainDiagram, PlanNode?>(nameof(SelectedNode), defaultBindingMode: BindingMode.TwoWay);

    const double MinZoom = 0.15, MaxZoom = 3, ReadableZoom = 0.8, FitMargin = 24, Strip = 5, DragThreshold = 4;

    static ExplainDiagram() => AffectsRender<ExplainDiagram>(SelectedNodeProperty);

    readonly Dictionary<PlanNode, Rect> _boxes = [];
    /// <summary>The edge into each node's parent (the curve from the child's card).</summary>
    readonly Dictionary<PlanNode, StreamGeometry> _edges = [];
    readonly Dictionary<PlanNode, (TextLayout Title, TextLayout Detail, TextLayout Numbers, TextLayout Rows)> _texts = [];
    Size _extent;
    Vector _pan;
    double _zoom = 1;
    bool _fitPending = true, _dragging;
    Point? _press;
    Vector _panAtPress;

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

    double FontSize => TextElement.GetFontSize(this);
    double CardWidth => Math.Ceiling(FontSize * 21);
    double CardHeight => Math.Ceiling(FontSize * 5);
    double GapX => Math.Ceiling(FontSize * 4);
    double GapY => Math.Ceiling(FontSize * 0.9);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != RootProperty) return;
        Layout();
        _fitPending = true;
        InvalidateVisual();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_fitPending) InvalidateVisual();
    }

    /// <summary>A tidy tree on its side: depth from the right (the root), leaves stacked top to bottom, a parent centred on its children.</summary>
    void Layout()
    {
        _boxes.Clear();
        _edges.Clear();
        ClearTexts();
        if (Root is not { } root) { _extent = default; return; }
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
                var ys = node.Children.Select(c => Place(c, level + 1)).ToList();
                y = (ys[0] + ys[^1]) / 2;
            }
            _boxes[node] = new Rect((depth - level) * (w + gx), y, w, h);
            return y;
        }
        Place(root, 0);
        _extent = new Size((depth + 1) * (w + gx) - gx, Math.Max(h, nextY - gy));
    }

    static int Depth(PlanNode n) => n.Children.Count == 0 ? 0 : 1 + n.Children.Max(Depth);

    void ClearTexts()
    {
        foreach (var (title, detail, numbers, rows) in _texts.Values)
        {
            title.Dispose();
            detail.Dispose();
            numbers.Dispose();
            rows.Dispose();
        }
        _texts.Clear();
    }

    /// <summary>The whole plan in view, at most at 100%.</summary>
    public void Fit()
    {
        FitView(MinZoom); // the whole plan, however small
        InvalidateVisual();
    }

    /// <summary>Fit's zoom and pan without a redraw request: Render calls it for a new plan (invalidating there would throw).</summary>
    void FitView(double floor = ReadableZoom)
    {
        if (_extent.Width <= 0 || Bounds.Width <= 0) return;
        // Never below a readable size on the first view: a plan larger than that starts at its result (the right) and pans.
        _zoom = Math.Clamp(Math.Min((Bounds.Width - 2 * FitMargin) / _extent.Width, (Bounds.Height - 2 * FitMargin) / _extent.Height), floor, 1);
        var (w, h) = (_extent.Width * _zoom, _extent.Height * _zoom);
        var root = Root is { } r && _boxes.TryGetValue(r, out var box) ? box.Center.Y * _zoom : h / 2;
        _pan = new Vector(w <= Bounds.Width ? (Bounds.Width - w) / 2 : Bounds.Width - w - FitMargin,
            h <= Bounds.Height ? (Bounds.Height - h) / 2 : Bounds.Height / 2 - root);
        _fitPending = false;
    }

    IBrush? Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var v) ? v as IBrush : null;

    /// <summary>One trimmed line, laid out once (a TextLayout keeps its shaped line; a FormattedText is laid out again on every draw).</summary>
    TextLayout Text(string text, double size, IBrush? brush, FontWeight weight = FontWeight.Normal, bool mono = false) =>
        new(text, new Typeface(mono && this.TryFindResource("MonoFont", ActualThemeVariant, out var f) && f is FontFamily ff ? ff : TextElement.GetFontFamily(this), FontStyle.Normal, weight),
            size, brush, textTrimming: TextTrimming.CharacterEllipsis, maxWidth: CardWidth - Strip - 16, maxLines: 1);

    (TextLayout Title, TextLayout Detail, TextLayout Numbers, TextLayout Rows) TextsOf(PlanNode n)
    {
        if (_texts.TryGetValue(n, out var t)) return t;
        var caption = this.TryFindResource("CaptionTextBlockFontSize", ActualThemeVariant, out var c) && c is double d ? d : FontSize - 2;
        var (primary, secondary) = (Brush("TextFillColorPrimaryBrush"), Brush("TextFillColorSecondaryBrush"));
        var share = n.Heat >= 0.01 ? $" · {n.Heat.ToString("0%", CultureInfo.CurrentCulture)}" : "";
        var numbers = n.ActualTotalMs is not null ? $"{ExplainPlan.Ms(n.ExclusiveMs)} self{share}"
            : n.TotalCost is { } cost ? $"cost {cost.ToString("0.##", CultureInfo.CurrentCulture)}{share}" : share.TrimStart(' ', '·');
        var misestimated = n.Misestimate is { } m && (m >= 10 || m <= 0.1);
        var rows = n.PlanRows is { } p
            ? n.ActualRows is { } a ? $"{a.ToString("N0", CultureInfo.CurrentCulture)} of {p.ToString("N0", CultureInfo.CurrentCulture)} rows{(misestimated ? " ⚠" : "")}"
            : $"{p.ToString("N0", CultureInfo.CurrentCulture)} rows est."
            : "";
        return _texts[n] = (Text(n.Title, FontSize, primary, FontWeight.SemiBold), Text(n.Details.FirstOrDefault() ?? "", caption, secondary, mono: true),
            Text(numbers, caption, secondary), Text(rows, caption, misestimated ? Brush("SystemFillColorCautionBrush") : secondary));
    }

    public override void Render(DrawingContext context)
    {
        if (Root is null) return;
        if (_fitPending && Bounds.Width > 0) FitView();
        using var _ = context.PushTransform(Matrix.CreateScale(_zoom, _zoom) * Matrix.CreateTranslation(_pan));
        var view = new Rect(-_pan.X / _zoom, -_pan.Y / _zoom, Bounds.Width / _zoom, Bounds.Height / _zoom);

        // Edges first: from each child's right edge into its parent's left edge, thicker with more rows.
        var (edge, hot) = (Brush("TextFillColorTertiaryBrush"), Brush("SystemFillColorCriticalBrush"));
        foreach (var (node, box) in _boxes)
            foreach (var child in node.Children)
            {
                var from = _boxes[child];
                var (a, b) = (new Point(from.Right, from.Center.Y), new Point(box.Left, box.Center.Y));
                if (!view.Intersects(new Rect(a, b).Normalize().Inflate(8))) continue;
                var rows = child.ActualRows ?? child.PlanRows ?? 1;
                var pen = new Pen(child.Heat >= 0.3 ? hot : edge, Math.Clamp(1 + Math.Log10(rows * (child.Loops ?? 1) + 1), 1, 8) / Math.Sqrt(_zoom),
                    lineCap: PenLineCap.Round);
                if (!_edges.TryGetValue(child, out var geometry)) // in plan space: built once per layout, not per frame
                {
                    _edges[child] = geometry = new StreamGeometry();
                    using var g = geometry.Open();
                    var mid = (a.X + b.X) / 2;
                    g.BeginFigure(a, false);
                    g.CubicBezierTo(new Point(mid, a.Y), new Point(mid, b.Y), b);
                    g.EndFigure(false);
                }
                context.DrawGeometry(null, pen, geometry);
            }

        var (card, stroke, accent, critical) = (Brush("CardBackgroundFillColorDefaultBrush"), Brush("CardStrokeColorDefaultBrush"),
            Brush("AccentFillColorDefaultBrush"), (Brush("SystemFillColorCriticalBrush") as ISolidColorBrush)?.Color ?? Colors.OrangeRed);
        var lineHeight = FontSize * 1.35;
        foreach (var (node, box) in _boxes)
        {
            if (!view.Intersects(box)) continue;
            var selected = ReferenceEquals(node, SelectedNode);
            var heat = new SolidColorBrush(critical, 0.15 + 0.85 * node.Heat);
            context.DrawRectangle(card, new Pen(selected ? accent : node.Heat >= 0.3 ? heat : stroke, selected ? 2 : 1), box, 4, 4);
            using (context.PushClip(new RoundedRect(box, 4)))
                context.DrawRectangle(heat, null, new Rect(box.X, box.Y, Strip, box.Height));
            if (_zoom < 0.35) continue; // too small to read: cards and heat only
            var t = TextsOf(node);
            var x = box.X + Strip + 8;
            var y = box.Y + 6;
            t.Title.Draw(context, new Point(x, y));
            t.Detail.Draw(context, new Point(x, y += lineHeight));
            t.Numbers.Draw(context, new Point(x, y += lineHeight * 0.9));
            t.Rows.Draw(context, new Point(x, y + lineHeight * 0.9));
        }
    }

    /// <summary>Where <paramref name="node"/>'s card is on screen, at the current pan and zoom (null when it isn't in the plan).</summary>
    internal Rect? ScreenRectOf(PlanNode node) =>
        _boxes.TryGetValue(node, out var b) ? new Rect(b.X * _zoom + _pan.X, b.Y * _zoom + _pan.Y, b.Width * _zoom, b.Height * _zoom) : null;

    PlanNode? NodeAt(Point p)
    {
        var world = new Point((p.X - _pan.X) / _zoom, (p.Y - _pan.Y) / _zoom);
        foreach (var (node, box) in _boxes) if (box.Contains(world)) return node;
        return null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        if (e.ClickCount == 2)
        {
            Fit();
            return;
        }
        (_press, _panAtPress, _dragging) = (e.GetPosition(this), _pan, false);
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_press is not { } press) return;
        var delta = e.GetPosition(this) - press;
        if (!_dragging && Math.Abs(delta.X) + Math.Abs(delta.Y) < DragThreshold) return;
        _dragging = true;
        _pan = _panAtPress + delta;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_press is { } p && !_dragging && NodeAt(p) is { } node) SelectedNode = node;
        _press = null;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var at = e.GetPosition(this);
        var zoom = Math.Clamp(_zoom * (e.Delta.Y > 0 ? 1.15 : 1 / 1.15), MinZoom, MaxZoom);
        _pan = at - (at - _pan) * (zoom / _zoom);
        _zoom = zoom;
        InvalidateVisual();
        e.Handled = true;
    }

    /// <summary>Arrows walk the plan: left to a node's first input, right to the node it feeds, up / down among siblings.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Root is not { } root || SelectedNode is not { } at) return;
        var parent = root.DepthFirst().FirstOrDefault(n => n.Children.Contains(at));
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
