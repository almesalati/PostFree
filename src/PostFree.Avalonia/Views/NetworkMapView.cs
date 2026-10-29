using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Core.Network;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>A node of the map where <see cref="NetworkMapLayout"/> put it; <see cref="Label"/> caches its shaped text.</summary>
public sealed class MapPlacement(MapNode node)
{
    public MapNode Node { get; internal set; } = node;
    /// <summary>Where edges meet it: the icon's centre (a segment: the top middle of its region).</summary>
    public Point Center { get; internal set; }
    /// <summary>What it covers (icon and label): drawing, culling and hit testing.</summary>
    public Rect Bounds { get; internal set; }
    public int Group { get; internal set; } = -1;
    internal FormattedText? Label;
}

/// <summary>A segment's rounded region around its devices.</summary>
public sealed record MapRegion(string Key, string Title, Rect Box, int Color)
{
    internal FormattedText? Text;
}

/// <summary>
/// Deterministic layout of a <see cref="NetworkMap"/>: the internet at the top, the traceroute hops below it, the router, then one
/// region per segment (VLAN or subnet) side by side with its devices on a grid. Positions are kept by id across updates: a
/// segment keeps its column and x once placed, a device its grid slot in its segment, so a rescan moves nothing that is still there.
/// </summary>
public sealed class NetworkMapLayout
{
    public const double CellWidth = 112, CellHeight = 84, NodeRadius = 20, BigRadius = 26, HopGap = 44, RegionPad = 16, RegionHeader = 30, RegionGap = 32;
    const double RegionTop = 110;

    sealed class GroupState(int order, int columns, double x)
    {
        public int Order { get; } = order;
        public int Columns { get; } = columns;
        public double X { get; } = x;
        public int NextSlot { get; set; }
    }

    readonly Dictionary<string, GroupState> _groups = [];
    readonly Dictionary<string, int> _slots = []; // "group\nid" → slot
    readonly Dictionary<string, MapPlacement> _nodes = [];
    double _right;

    public IReadOnlyDictionary<string, MapPlacement> Nodes => _nodes;
    /// <summary>The same, concrete: its enumerator is a struct (no allocation per frame).</summary>
    internal Dictionary<string, MapPlacement> Placed => _nodes;
    public List<MapRegion> Regions { get; } = [];
    public Rect Extent { get; private set; }

    public void Update(NetworkMap map)
    {
        // Segment nodes by their group key and id; devices by the group they name (either form).
        Dictionary<string, MapNode> segments = [];
        foreach (var n in map.Nodes)
            if (n.Kind == MapNodeKind.Segment)
            {
                segments.TryAdd(n.Group ?? n.Id, n);
                segments.TryAdd(n.Id, n);
            }
        string KeyOf(MapNode n) => n.Group is { } g && segments.TryGetValue(g, out var s) ? s.Group ?? s.Id : n.Group ?? "";

        List<string> keys = [];
        Dictionary<string, List<MapNode>> members = [];
        void Touch(string key)
        {
            if (members.ContainsKey(key)) return;
            members[key] = [];
            keys.Add(key);
        }
        foreach (var n in map.Nodes)
            if (n.Kind == MapNodeKind.Segment) Touch(n.Group ?? n.Id);
            else if (n.Kind is MapNodeKind.Device or MapNodeKind.ThisComputer)
            {
                var key = KeyOf(n);
                Touch(key);
                members[key].Add(n);
            }

        var seen = new HashSet<string>();
        MapPlacement Place(MapNode n)
        {
            seen.Add(n.Id);
            if (!_nodes.TryGetValue(n.Id, out var p)) _nodes[n.Id] = p = new MapPlacement(n);
            else if (p.Node != n)
            {
                if (p.Node.Label != n.Label) p.Label = null;
                p.Node = n;
            }
            return p;
        }

        Regions.Clear();
        double left = double.MaxValue, right = double.MinValue, bottom = RegionTop;
        foreach (var key in keys)
        {
            var list = members[key];
            if (!_groups.TryGetValue(key, out var g))
            {
                var columns = Math.Clamp((int)Math.Ceiling(Math.Sqrt(Math.Max(1, list.Count) * 2.0)), 3, 8);
                _groups[key] = g = new GroupState(_groups.Count, columns, _right);
                _right += columns * CellWidth + 2 * RegionPad + RegionGap;
            }
            var maxSlot = -1;
            foreach (var n in list)
            {
                var slotKey = key + "\n" + n.Id;
                if (!_slots.TryGetValue(slotKey, out var slot)) _slots[slotKey] = slot = g.NextSlot++;
                maxSlot = Math.Max(maxSlot, slot);
                var p = Place(n);
                var (col, row) = (slot % g.Columns, slot / g.Columns);
                var x = g.X + RegionPad + col * CellWidth;
                var y = RegionTop + RegionHeader + row * CellHeight;
                p.Center = new Point(x + CellWidth / 2, y + 4 + NodeRadius);
                p.Bounds = new Rect(x + 4, y, CellWidth - 8, CellHeight - 4);
                p.Group = g.Order;
            }
            var rows = Math.Max(1, maxSlot / g.Columns + 1);
            var box = new Rect(g.X, RegionTop, g.Columns * CellWidth + 2 * RegionPad, RegionHeader + rows * CellHeight + RegionPad / 2);
            var segment = segments.GetValueOrDefault(key);
            Regions.Add(new(key, segment?.Label ?? (key.Length > 0 ? key : "Other devices"), box, g.Order));
            if (segment is not null)
            {
                var p = Place(segment);
                p.Center = new Point(box.Center.X, box.Top);
                p.Bounds = new Rect(box.X, box.Y, box.Width, RegionHeader);
                p.Group = g.Order;
            }
            (left, right, bottom) = (Math.Min(left, box.Left), Math.Max(right, box.Right), Math.Max(bottom, box.Bottom));
        }
        var cx = keys.Count == 0 ? 0 : (left + right) / 2;

        // Routers side by side above the segments; hops in a chain up to the internet.
        var routers = map.Nodes.Where(n => n.Kind == MapNodeKind.Router).ToList();
        for (var i = 0; i < routers.Count; i++)
            PlaceIcon(Place(routers[i]), new Point(cx + (i - (routers.Count - 1) / 2.0) * CellWidth * 2, 0), BigRadius);
        var hops = map.Nodes.Where(n => n.Kind == MapNodeKind.Hop).ToList();
        for (var i = 0; i < hops.Count; i++)
        {
            var p = Place(hops[i]);
            var center = new Point(cx, -BigRadius - HopGap * (i + 1));
            p.Center = center;
            p.Bounds = new Rect(center.X - 8, center.Y - HopGap / 2 + 2, 2 * CellWidth + 8, HopGap - 4);
        }
        foreach (var n in map.Nodes.Where(n => n.Kind == MapNodeKind.Internet))
            PlaceIcon(Place(n), new Point(cx, -BigRadius - HopGap * (hops.Count + 1) - BigRadius), BigRadius);

        foreach (var id in _nodes.Keys.Where(id => !seen.Contains(id)).ToList()) _nodes.Remove(id);
        var extent = Regions.Count > 0 ? new Rect(new Point(left, RegionTop), new Point(right, bottom)) : default;
        foreach (var p in _nodes.Values) extent = extent == default ? p.Bounds : extent.Union(p.Bounds);
        Extent = extent;
    }

    /// <summary>A big node (internet, router): its label goes to the right, clear of the edges above and below it.</summary>
    static void PlaceIcon(MapPlacement p, Point center, double radius)
    {
        p.Center = center;
        p.Bounds = new Rect(center.X - radius - 4, center.Y - radius - 4, 2 * radius + 8 + CellWidth, 2 * radius + 8);
    }

    /// <summary>The topmost node at a point (segment headers last, so devices win), or null.</summary>
    public MapPlacement? HitTest(Point world)
    {
        MapPlacement? segment = null;
        foreach (var p in _nodes.Values)
            if (p.Bounds.Contains(world))
            {
                if (p.Node.Kind != MapNodeKind.Segment) return p;
                segment = p;
            }
        return segment;
    }
}

/// <summary>
/// Draws a <see cref="NetworkMap"/> (<see cref="NetworkMapLayout"/>): segment regions, edges, kind icons and labels in theme
/// brushes. Ctrl+wheel or <see cref="ZoomBy"/> zooms, dragging or the wheel pans, hover shows a node's detail, a click selects
/// (<see cref="SelectedId"/>, two-way), a double-click runs <see cref="ActivateCommand"/> with the node id. Only what is in view is
/// drawn; shaped labels and icons are cached per node and per theme, so a frame allocates nothing.
/// </summary>
// NOTE: mouse only, no keyboard navigation of nodes; the device list beside it is the keyboard and screen-reader path.
public sealed class NetworkMapView : Control
{
    public static readonly StyledProperty<NetworkMap?> MapProperty = AvaloniaProperty.Register<NetworkMapView, NetworkMap?>(nameof(Map));
    public static readonly StyledProperty<string?> SelectedIdProperty =
        AvaloniaProperty.Register<NetworkMapView, string?>(nameof(SelectedId), defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<ICommand?> ActivateCommandProperty = AvaloniaProperty.Register<NetworkMapView, ICommand?>(nameof(ActivateCommand));

    const double MinZoom = 0.2, MaxZoom = 3, LabelZoom = 0.45, ZoomStep = 1.15;
    static readonly string[] GroupBrushes = ["MethodGetBrush", "MethodPostBrush", "MethodPutBrush", "MethodGqlBrush", "MethodWsBrush", "MethodPatchBrush", "MethodGrpcBrush"];

    readonly NetworkMapLayout _layout = new();
    readonly Dictionary<(Symbol, double), SymbolImage> _icons = [];
    double _zoom = 1;
    Vector _pan;
    bool _needsFit = true, _pressed, _dragging;
    Point _pressAt;
    Vector _panAtPress;
    MapPlacement? _hover;
    Cursor? _hand;

    // Theme resources, looked up once per theme.
    bool _themed;
    IBrush? _text, _nodeFill, _hoverFill, _background, _accent;
    IPen? _edge, _nodePen, _selectPen, _selfPen;
    (IBrush Fill, IPen Stroke, IBrush Text)[] _groupStyles = [];
    Typeface _typeface;
    double _fontSize = 12;

    public NetworkMapView()
    {
        ClipToBounds = true;
        Focusable = true;
        ActualThemeVariantChanged += (_, _) => ResetTheme();
        DoubleTapped += (_, e) =>
        {
            if (Hit(e.GetPosition(this)) is { } p && ActivateCommand is { } command && command.CanExecute(p.Node.Id)) command.Execute(p.Node.Id);
        };
    }

    public NetworkMap? Map { get => GetValue(MapProperty); set => SetValue(MapProperty, value); }
    public string? SelectedId { get => GetValue(SelectedIdProperty); set => SetValue(SelectedIdProperty, value); }
    public ICommand? ActivateCommand { get => GetValue(ActivateCommandProperty); set => SetValue(ActivateCommandProperty, value); }

    internal NetworkMapLayout Layout => _layout;
    internal double Zoom => _zoom;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MapProperty)
        {
            if (Map is { } map) _layout.Update(map);
            _hover = null;
            if (_needsFit) Fit(readable: true);
            InvalidateVisual();
        }
        else if (change.Property == SelectedIdProperty) InvalidateVisual();
        else if (change.Property == BoundsProperty && _needsFit && Bounds.Width > 0 && _layout.Nodes.Count > 0) Fit(readable: true);
    }

    // ---- View ----

    /// <summary>A first view below this zoom would be unreadable: it opens at this zoom from the top instead.</summary>
    const double ReadableZoom = 0.75;

    /// <summary>Zooms and centres so the whole map is in view (no further than 1:1): the Fit button.</summary>
    public void Fit() => Fit(readable: false);

    /// <summary><paramref name="readable"/> (the first view of a map): a map that only fits below <see cref="ReadableZoom"/> (a long
    /// route, hundreds of devices) opens at that zoom, centred and from its top (internet, route, router), instead of as a speck.</summary>
    void Fit(bool readable)
    {
        var extent = _layout.Extent;
        if (Bounds.Width <= 0 || extent.Width <= 0)
        {
            _needsFit = true;
            return;
        }
        _needsFit = false;
        var whole = Math.Clamp(Math.Min((Bounds.Width - 48) / extent.Width, (Bounds.Height - 48) / extent.Height), MinZoom, 1);
        _zoom = readable ? Math.Max(whole, Math.Min(ReadableZoom, 1)) : whole;
        _pan = _zoom > whole
            ? new Vector(Bounds.Width / 2 - extent.Center.X * _zoom, 24 - extent.Top * _zoom)
            : new Vector(Bounds.Width / 2 - extent.Center.X * _zoom, Bounds.Height / 2 - extent.Center.Y * _zoom);
        InvalidateVisual();
    }

    /// <summary>Zooms by <paramref name="factor"/> around <paramref name="at"/> (view coordinates; default the centre).</summary>
    public void ZoomBy(double factor, Point? at = null)
    {
        var pivot = at ?? new Point(Bounds.Width / 2, Bounds.Height / 2);
        var zoom = Math.Clamp(_zoom * factor, MinZoom, MaxZoom);
        var world = ToWorld(pivot);
        _zoom = zoom;
        _pan = new Vector(pivot.X - world.X * zoom, pivot.Y - world.Y * zoom);
        _needsFit = false;
        InvalidateVisual();
    }

    Point ToWorld(Point view) => new((view.X - _pan.X) / _zoom, (view.Y - _pan.Y) / _zoom);

    MapPlacement? Hit(Point view) => _layout.HitTest(ToWorld(view));

    // ---- Input ----

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        (_pressed, _dragging, _pressAt, _panAtPress) = (true, false, e.GetPosition(this), _pan);
        e.Pointer.Capture(this);
        Focus();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var at = e.GetPosition(this);
        if (_pressed)
        {
            var delta = at - _pressAt;
            if (!_dragging && Math.Abs(delta.X) + Math.Abs(delta.Y) < 4) return;
            _dragging = true;
            _pan = _panAtPress + delta;
            _needsFit = false;
            InvalidateVisual();
            return;
        }
        var hit = Hit(at);
        if (hit == _hover) return;
        _hover = hit;
        ToolTip.SetTip(this, hit is null ? null : hit.Node.Detail ?? hit.Node.Label);
        ToolTip.SetIsOpen(this, hit is not null);
        Cursor = hit is null ? null : _hand ??= new Cursor(StandardCursorType.Hand);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_pressed) return;
        _pressed = false;
        e.Pointer.Capture(null);
        if (!_dragging) SelectedId = Hit(e.GetPosition(this))?.Node.Id;
        _dragging = false;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hover is null) return;
        _hover = null;
        ToolTip.SetIsOpen(this, false);
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0) ZoomBy(Math.Pow(ZoomStep, e.Delta.Y), e.GetPosition(this));
        else
        {
            var delta = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? new Vector(e.Delta.Y, e.Delta.X) : e.Delta;
            _pan += delta * 48;
            _needsFit = false;
            InvalidateVisual();
        }
        e.Handled = true;
    }

    // ---- Drawing ----

    void ResetTheme()
    {
        _themed = false;
        _icons.Clear();
        foreach (var p in _layout.Placed.Values) p.Label = null;
        foreach (var r in _layout.Regions) r.Text = null;
        InvalidateVisual();
    }

    IBrush Brush(string key, IBrush fallback) => this.TryFindResource(key, ActualThemeVariant, out var v) && v is IBrush b ? b : fallback;

    void EnsureTheme()
    {
        if (_themed) return;
        _themed = true;
        _text = Brush("TextFillColorPrimaryBrush", Brushes.Black);
        _nodeFill = Brush("SolidBackgroundFillColorTertiaryBrush", Brushes.White);
        _hoverFill = Brush("SubtleFillColorSecondaryBrush", Brushes.LightGray);
        _background = Brush("SolidBackgroundFillColorBaseBrush", Brushes.White);
        _accent = Brush("AccentFillColorDefaultBrush", Brushes.DodgerBlue);
        _edge = new ImmutablePen(Brush("ControlStrongStrokeColorDefaultBrush", Brushes.Gray).ToImmutable(), 1.5);
        _nodePen = new ImmutablePen(Brush("ControlStrokeColorDefaultBrush", Brushes.Gray).ToImmutable(), 1);
        _selectPen = new ImmutablePen(_accent.ToImmutable(), 3);
        _selfPen = new ImmutablePen(_accent.ToImmutable(), 1.5);
        _groupStyles = [.. GroupBrushes.Select(key =>
        {
            var color = Brush(key, Brushes.Gray) is ISolidColorBrush s ? s.Color : Colors.Gray;
            return ((IBrush)new ImmutableSolidColorBrush(color, 0.07), (IPen)new ImmutablePen(new ImmutableSolidColorBrush(color, 0.55), 1), (IBrush)new ImmutableSolidColorBrush(color));
        })];
        _typeface = new Typeface(TextElement.GetFontFamily(this));
        _fontSize = this.TryFindResource("CaptionTextBlockFontSize", ActualThemeVariant, out var size) && size is double d ? d : 12;
    }

    FormattedText Text(string text, IBrush brush, double maxWidth, FontWeight weight = FontWeight.Normal) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(_typeface.FontFamily, FontStyle.Normal, weight), _fontSize, brush)
        {
            MaxTextWidth = maxWidth,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };

    SymbolImage Icon(Symbol symbol, double size)
    {
        if (!_icons.TryGetValue((symbol, size), out var image))
            _icons[(symbol, size)] = image = new SymbolImage { Symbol = symbol, FontSize = size, Foreground = _text };
        return image;
    }

    static Symbol SymbolOf(MapNode n) => n.Kind switch
    {
        MapNodeKind.Internet => Symbol.Globe,
        MapNodeKind.Router => Symbol.Router,
        MapNodeKind.ThisComputer => Symbol.Desktop,
        _ => ShellMenu.Icon(Network.Icon(n.Device)) ?? Symbol.QuestionCircle,
    };

    public override void Render(DrawingContext context)
    {
        EnsureTheme();
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size)); // hit testing everywhere
        if (_layout.Nodes.Count == 0) return;
        using (context.PushTransform(Matrix.CreateScale(_zoom, _zoom) * Matrix.CreateTranslation(_pan)))
            Draw(context, new Rect(ToWorld(default), new Size(Bounds.Width / _zoom, Bounds.Height / _zoom)), _zoom >= LabelZoom);
    }

    /// <summary>The scene in world coordinates, culled to <paramref name="view"/>.</summary>
    void Draw(DrawingContext context, Rect view, bool labels)
    {
        var nodes = _layout.Placed;
        foreach (var r in _layout.Regions)
        {
            if (!view.Intersects(r.Box)) continue;
            var (fill, stroke, text) = _groupStyles[r.Color % _groupStyles.Length];
            context.DrawRectangle(fill, stroke, r.Box, 8, 8);
            if (labels) context.DrawText(r.Text ??= Text(r.Title, text, r.Box.Width - 24, FontWeight.SemiBold), r.Box.TopLeft + new Vector(12, 8));
        }
        if (Map is { Edges: var edges })
            for (var i = 0; i < edges.Count; i++)
            {
                var e = edges[i];
                if (!nodes.TryGetValue(e.From, out var from) || !nodes.TryGetValue(e.To, out var to)) continue;
                if (from.Node.Kind == MapNodeKind.Segment && to.Group == from.Group) continue; // inside its region
                var (a, b) = (from.Center, to.Center);
                if (!view.Intersects(new Rect(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y)).Inflate(1))) continue;
                context.DrawLine(_edge!, a, b);
            }
        foreach (var p in nodes.Values)
        {
            if (!view.Intersects(p.Bounds)) continue;
            var n = p.Node;
            var selected = n.Id == SelectedId;
            if (n.Kind == MapNodeKind.Segment)
            {
                if (selected || p == _hover) context.DrawRectangle(selected ? null : _hoverFill, selected ? _selectPen : null, p.Bounds, 8, 8);
                continue;
            }
            if (n.Kind == MapNodeKind.Hop)
            {
                context.DrawEllipse(p == _hover ? _accent : _nodeFill, selected ? _selectPen : _nodePen, p.Center, 6, 6);
                if (!labels) continue;
                var hop = p.Label ??= Text(n.Label, _text!, 2 * NetworkMapLayout.CellWidth - 16);
                context.DrawText(hop, new Point(p.Center.X + 14, p.Center.Y - hop.Height / 2));
                continue;
            }
            var radius = n.Kind is MapNodeKind.Router or MapNodeKind.Internet ? NetworkMapLayout.BigRadius : NetworkMapLayout.NodeRadius;
            var groupPen = p.Group >= 0 ? _groupStyles[p.Group % _groupStyles.Length].Stroke : _nodePen;
            context.DrawEllipse(p == _hover ? _hoverFill : _nodeFill, n.Kind == MapNodeKind.ThisComputer ? _selfPen : groupPen, p.Center, radius, radius);
            if (selected) context.DrawEllipse(null, _selectPen, p.Center, radius + 4, radius + 4);
            var icon = Icon(SymbolOf(n), radius);
            var size = icon.Size;
            context.DrawImage(icon, new Rect(p.Center.X - size.Width / 2, p.Center.Y - size.Height / 2, size.Width, size.Height));
            if (!labels) continue;
            var label = p.Label ??= Text(n.Label, _text!, NetworkMapLayout.CellWidth - 8, n.Kind == MapNodeKind.Device ? FontWeight.Normal : FontWeight.SemiBold);
            context.DrawText(label, radius == NetworkMapLayout.BigRadius
                ? new Point(p.Center.X + radius + 8, p.Center.Y - label.Height / 2)
                : new Point(p.Center.X - label.Width / 2, p.Center.Y + radius + 4));
        }
    }

    /// <summary>The whole map as PNG bytes (at most 4096 px on its longer side), on the theme's background (UI thread; the caller writes the file).</summary>
    public byte[] RenderPng()
    {
        EnsureTheme();
        var extent = _layout.Extent.Inflate(24);
        var scale = Math.Min(2, 4096 / Math.Max(1, Math.Max(extent.Width, extent.Height)));
        var pixels = new PixelSize(Math.Max(1, (int)Math.Ceiling(extent.Width * scale)), Math.Max(1, (int)Math.Ceiling(extent.Height * scale)));
        using var bitmap = new RenderTargetBitmap(pixels, new Vector(96 * scale, 96 * scale));
        using (var context = bitmap.CreateDrawingContext())
        {
            context.FillRectangle(_background!, new Rect(extent.Size));
            using (context.PushTransform(Matrix.CreateTranslation(-extent.X, -extent.Y)))
                Draw(context, extent, labels: true);
        }
        using var png = new MemoryStream();
        bitmap.Save(png, new PngBitmapEncoderOptions());
        return png.ToArray();
    }
}
