using System.Globalization;
using System.Text;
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

/// <summary>A node of the map where <see cref="NetworkMapLayout"/> put it; <see cref="Label"/> and <see cref="Sub"/> cache its shaped text.</summary>
public sealed class MapPlacement(MapNode node)
{
    public MapNode Node { get; internal set; } = node;
    /// <summary>Where edges meet it: the icon's centre (a segment: the top middle of its region).</summary>
    public Point Center { get; internal set; }
    /// <summary>What it covers (icon and label): drawing, culling and hit testing.</summary>
    public Rect Bounds { get; internal set; }
    public int Group { get; internal set; } = -1;
    internal FormattedText? Label, Sub;
}

/// <summary>A segment's rounded region around its devices.</summary>
public sealed record MapRegion(string Key, string Title, Rect Box, int Color, int Count)
{
    internal FormattedText? Text, CountText;
}

/// <summary>A drawn edge: a straight line or a curve from a router down to a segment, with its label (adapter, VLAN) on it.</summary>
public sealed class MapLink(Point from, Point to, string? label, bool curved)
{
    public Point From { get; } = from;
    public Point To { get; } = to;
    public string? Text { get; } = label;
    internal Geometry? Curve { get; } = curved ? Bend(from, to) : null;
    internal Rect Box { get; } = new Rect(Math.Min(from.X, to.X), Math.Min(from.Y, to.Y), Math.Abs(from.X - to.X), Math.Abs(from.Y - to.Y)).Inflate(2);
    internal FormattedText? Label;

    static StreamGeometry Bend(Point a, Point b)
    {
        var geometry = new StreamGeometry();
        using var g = geometry.Open();
        var mid = (a.Y + b.Y) / 2;
        g.BeginFigure(a, false);
        g.CubicBezierTo(new Point(a.X, mid), new Point(b.X, mid), b);
        g.EndFigure(false);
        return geometry;
    }
}

/// <summary>
/// Deterministic layout of a <see cref="NetworkMap"/>: the internet at the top, the traceroute (one "N hops" pill while
/// <see cref="CollapseRoute"/>, else every hop) below it, the routers, then one region per segment (VLAN or subnet) side by side
/// with its devices on a grid, like kinds next to each other. Positions are kept by id across updates: a segment keeps its column
/// and x once placed, a device its grid slot in its segment, so a rescan moves nothing that is still there.
/// </summary>
public sealed class NetworkMapLayout(int maxColumns = 8)
{
    public const double CellWidth = 132, CellHeight = 96, NodeRadius = 20, BigRadius = 26, HopGap = 44, RegionPad = 16, RegionHeader = 34, RegionGap = 40;
    public const string RouteId = "route";
    const double RegionTop = 120;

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
    public List<MapLink> Links { get; } = [];
    public Rect Extent { get; private set; }
    /// <summary>The x of the internet → router → segments axis: a first view centres on it, not on the labels beside it.</summary>
    public double AxisX { get; private set; }
    /// <summary>The widest a segment's grid gets: the view's width at a readable zoom, so a first view needs no sideways scroll.</summary>
    public int MaxColumns { get; } = Math.Clamp(maxColumns, 3, 8);
    /// <summary>The traceroute as one pill (<see cref="RouteId"/>) between the router and the internet.</summary>
    public bool CollapseRoute { get; set; } = true;

    /// <summary>Order of the kinds in a segment: the computers people work on first, the many look-alike phones last.</summary>
    static int Rank(MapNode n) => n.Device switch
    {
        DeviceKind.ThisComputer => 0,
        DeviceKind.Server => 1,
        DeviceKind.Nas => 2,
        DeviceKind.Computer => 3,
        DeviceKind.NetworkGear => 4,
        DeviceKind.Printer => 5,
        DeviceKind.Tv => 6,
        DeviceKind.Speaker => 7,
        DeviceKind.GameConsole => 8,
        DeviceKind.Camera => 9,
        DeviceKind.Iot => 10,
        DeviceKind.Tablet => 11,
        DeviceKind.Phone => 12,
        _ => 13,
    };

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
                if (p.Node.Address != n.Address || p.Node.RttMs != n.RttMs) p.Sub = null;
                p.Node = n;
            }
            return p;
        }

        Regions.Clear();
        Links.Clear();
        Dictionary<string, MapRegion> regionOf = [];
        double left = double.MaxValue, right = double.MinValue, bottom = RegionTop;
        foreach (var key in keys)
        {
            // Kinds together: new devices take their slots in kind order (a slot, once taken, is kept).
            var list = members[key].OrderBy(Rank).ToList();
            if (!_groups.TryGetValue(key, out var g))
            {
                var columns = Math.Clamp((int)Math.Ceiling(Math.Sqrt(Math.Max(1, list.Count) * 1.6)), 3, MaxColumns);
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
                p.Center = new Point(x + CellWidth / 2, y + 8 + NodeRadius);
                p.Bounds = new Rect(x + 4, y + 2, CellWidth - 8, CellHeight - 6);
                p.Group = g.Order;
            }
            var rows = Math.Max(1, maxSlot / g.Columns + 1);
            var box = new Rect(g.X, RegionTop, g.Columns * CellWidth + 2 * RegionPad, RegionHeader + rows * CellHeight + RegionPad / 2);
            var segment = segments.GetValueOrDefault(key);
            var region = new MapRegion(key, segment?.Label ?? (key.Length > 0 ? key : "Other devices"), box, g.Order, list.Count);
            Regions.Add(region);
            regionOf[key] = region;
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
        AxisX = cx;

        // Routers side by side above the segments; the route up to the internet.
        var routers = map.Nodes.Where(n => n.Kind == MapNodeKind.Router).ToList();
        for (var i = 0; i < routers.Count; i++)
            PlaceIcon(Place(routers[i]), new Point(cx + (i - (routers.Count - 1) / 2.0) * CellWidth * 2, 0), BigRadius);
        var hops = map.Nodes.Where(n => n.Kind == MapNodeKind.Hop).ToList();
        var internetY = -BigRadius - HopGap;
        if (hops.Count > 0 && CollapseRoute)
        {
            var pill = Place(RouteNode(hops));
            var center = new Point(cx, -BigRadius - HopGap * 1.25);
            pill.Center = center;
            pill.Bounds = new Rect(center.X - 70, center.Y - 13, 140, 26);
            internetY = -BigRadius - HopGap * 2.5 - BigRadius;
        }
        else
        {
            for (var i = 0; i < hops.Count; i++)
            {
                var p = Place(hops[i]);
                var center = new Point(cx, -BigRadius - HopGap * (i + 1));
                p.Center = center;
                p.Bounds = new Rect(center.X - 8, center.Y - HopGap / 2 + 2, 2 * CellWidth + 8, HopGap - 4);
            }
            internetY = -BigRadius - HopGap * (hops.Count + 1) - BigRadius;
        }
        foreach (var n in map.Nodes.Where(n => n.Kind == MapNodeKind.Internet))
            PlaceIcon(Place(n), new Point(cx, internetY), BigRadius);

        foreach (var id in _nodes.Keys.Where(id => !seen.Contains(id)).ToList()) _nodes.Remove(id);

        // Edges: inside a region they are implied; a collapsed route is router → pill → internet.
        var route = _nodes.GetValueOrDefault(RouteId);
        if (route is not null)
        {
            if (routers.Count > 0) Links.Add(new MapLink(_nodes[routers[0].Id].Center, route.Center, null, false));
            if (_nodes.TryGetValue(NetworkMapBuilder.InternetId, out var internet)) Links.Add(new MapLink(route.Center, internet.Center, null, false));
        }
        foreach (var e in map.Edges)
        {
            if (route is not null && (e.From.StartsWith("hop:", StringComparison.Ordinal) || e.To.StartsWith("hop:", StringComparison.Ordinal))) continue;
            if (!_nodes.TryGetValue(e.From, out var a) || !_nodes.TryGetValue(e.To, out var b)) continue;
            if (a.Node.Kind == MapNodeKind.Segment && b.Group == a.Group) continue;
            Links.Add(new MapLink(a.Center, b.Center, e.Label, a.Node.Kind == MapNodeKind.Router && b.Node.Kind == MapNodeKind.Segment));
        }

        var extent = Regions.Count > 0 ? new Rect(new Point(left, RegionTop), new Point(right, bottom)) : default;
        foreach (var p in _nodes.Values) extent = extent == default ? p.Bounds : extent.Union(p.Bounds);
        Extent = extent;
    }

    /// <summary>The pill that stands for the whole traceroute: hop count, the last hop's time, every hop in its tooltip.</summary>
    static MapNode RouteNode(List<MapNode> hops)
    {
        var detail = new StringBuilder("Route to the internet (click to show every hop)");
        for (var i = 0; i < hops.Count; i++)
        {
            var h = hops[i];
            detail.Append('\n').Append(i + 1).Append(". ").Append(h.Label);
            if (h.Address is { } address && address != h.Label) detail.Append("  ").Append(address);
            if (h.RttMs is double rtt) detail.Append("  ").Append(rtt.ToString("0.#", CultureInfo.CurrentCulture)).Append(" ms");
        }
        var label = hops.Count == 1 ? "1 hop" : $"{hops.Count} hops";
        return new MapNode(RouteId, label, MapNodeKind.Hop, DeviceKind.Unknown, detail.ToString(), null, null, hops[^1].RttMs);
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
/// Draws a <see cref="NetworkMap"/> (<see cref="NetworkMapLayout"/>): segment regions with their device counts, curved links,
/// devices tinted by kind with a response-time dot, name and address labels, all in theme brushes. Ctrl+wheel or
/// <see cref="ZoomBy"/> zooms, dragging or the wheel pans, hover shows a node's detail, a click selects (<see cref="SelectedId"/>,
/// two-way; a selection made elsewhere is scrolled into view), a double-click runs <see cref="ActivateCommand"/> with the node id.
/// Nodes outside <see cref="Matches"/> (when set) are dimmed. Only what is in view is drawn; shaped text, icons and brushes are
/// cached per node and per theme, so a frame allocates nothing.
/// </summary>
// NOTE: mouse only, no keyboard navigation of nodes; the device list beside it is the keyboard and screen-reader path.
public sealed class NetworkMapView : Control
{
    public static readonly StyledProperty<NetworkMap?> MapProperty = AvaloniaProperty.Register<NetworkMapView, NetworkMap?>(nameof(Map));
    public static readonly StyledProperty<string?> SelectedIdProperty =
        AvaloniaProperty.Register<NetworkMapView, string?>(nameof(SelectedId), defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<ICommand?> ActivateCommandProperty = AvaloniaProperty.Register<NetworkMapView, ICommand?>(nameof(ActivateCommand));
    public static readonly StyledProperty<IReadOnlySet<string>?> MatchesProperty = AvaloniaProperty.Register<NetworkMapView, IReadOnlySet<string>?>(nameof(Matches));
    public static readonly StyledProperty<bool> ShowRouteProperty =
        AvaloniaProperty.Register<NetworkMapView, bool>(nameof(ShowRoute), defaultBindingMode: BindingMode.TwoWay);

    const double MinZoom = 0.2, MaxZoom = 3, LabelZoom = 0.45, ZoomStep = 1.15, Dimmed = 0.22;
    static readonly string[] GroupBrushes = ["MethodPutBrush", "MethodGetBrush", "MethodPostBrush", "MethodGqlBrush", "MethodWsBrush", "MethodPatchBrush", "MethodGrpcBrush"];

    /// <summary>A device kind's colour (a theme brush key), shared with the legend.</summary>
    public static string KindBrushKey(DeviceKind kind) => kind switch
    {
        DeviceKind.ThisComputer => "AccentFillColorDefaultBrush",
        DeviceKind.Router or DeviceKind.NetworkGear => "MethodWsBrush",
        DeviceKind.Computer or DeviceKind.Server or DeviceKind.Nas => "MethodPutBrush",
        DeviceKind.Phone or DeviceKind.Tablet => "MethodGetBrush",
        DeviceKind.Camera => "MethodDeleteBrush",
        DeviceKind.Tv or DeviceKind.Speaker or DeviceKind.GameConsole => "MethodPatchBrush",
        DeviceKind.Printer => "MethodPostBrush",
        DeviceKind.Iot => "MethodGqlBrush",
        _ => "MethodOtherBrush",
    };

    NetworkMapLayout _layout = new();
    readonly Dictionary<(Symbol, double, DeviceKind), SymbolImage> _icons = [];
    double _zoom = 1;
    Vector _pan;
    bool _needsFit = true, _pressed, _dragging;
    Point _pressAt;
    Vector _panAtPress;
    MapPlacement? _hover;
    Cursor? _hand;

    // Theme resources, looked up once per theme.
    bool _themed;
    IBrush? _text, _secondary, _nodeFill, _hoverFill, _background, _accent, _halo, _pillFill;
    IPen? _edge, _nodePen, _selectPen, _selfPen, _hoverPen, _cutout;
    IBrush[] _status = [];
    (IBrush Fill, IPen Stroke, IBrush Text)[] _groupStyles = [];
    readonly Dictionary<DeviceKind, (IBrush Color, IBrush Tint, IPen Ring)> _kinds = [];
    Typeface _typeface, _strong, _mono;
    double _fontSize = 12;

    public NetworkMapView()
    {
        ClipToBounds = true;
        Focusable = true;
        ActualThemeVariantChanged += (_, _) => ResetTheme();
        DoubleTapped += (_, e) =>
        {
            if (Hit(e.GetPosition(this)) is { } p && p.Node.Id != NetworkMapLayout.RouteId && ActivateCommand is { } command && command.CanExecute(p.Node.Id))
                command.Execute(p.Node.Id);
        };
    }

    public NetworkMap? Map { get => GetValue(MapProperty); set => SetValue(MapProperty, value); }
    public string? SelectedId { get => GetValue(SelectedIdProperty); set => SetValue(SelectedIdProperty, value); }
    public ICommand? ActivateCommand { get => GetValue(ActivateCommandProperty); set => SetValue(ActivateCommandProperty, value); }
    /// <summary>The node ids the list's search and kind filter let through; null: no filter, nothing dimmed.</summary>
    public IReadOnlySet<string>? Matches { get => GetValue(MatchesProperty); set => SetValue(MatchesProperty, value); }
    /// <summary>Every traceroute hop instead of one "N hops" pill.</summary>
    public bool ShowRoute { get => GetValue(ShowRouteProperty); set => SetValue(ShowRouteProperty, value); }

    internal NetworkMapLayout Layout => _layout;
    internal double Zoom => _zoom;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MapProperty || change.Property == ShowRouteProperty) Relayout();
        else if (change.Property == SelectedIdProperty)
        {
            if (!_pressed) Reveal(SelectedId);
            InvalidateVisual();
        }
        else if (change.Property == MatchesProperty) InvalidateVisual();
        else if (change.Property == BoundsProperty && _needsFit && Bounds.Width > 0)
        {
            if (Math.Clamp(ColumnsFor(Bounds.Width), 3, 8) != _layout.MaxColumns) Relayout();
            else if (_layout.Nodes.Count > 0) Fit(readable: true);
        }
    }

    /// <summary>Segment columns that fit <paramref name="width"/> at the readable zoom.</summary>
    static int ColumnsFor(double width) =>
        width <= 0 ? 8 : (int)((width - 48) / ReadableZoom - 2 * NetworkMapLayout.RegionPad) / (int)NetworkMapLayout.CellWidth;

    void Relayout()
    {
        // Until the user moves the view, the grid follows the view's width; after that, positions never jump.
        if (_needsFit && Bounds.Width > 0 && ColumnsFor(Bounds.Width) is var columns && Math.Clamp(columns, 3, 8) != _layout.MaxColumns)
            _layout = new NetworkMapLayout(columns);
        _layout.CollapseRoute = !ShowRoute;
        if (Map is { } map) _layout.Update(map);
        _hover = null;
        if (_needsFit) Fit(readable: true);
        InvalidateVisual();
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
            ? new Vector(Bounds.Width / 2 - _layout.AxisX * _zoom, 24 - extent.Top * _zoom)
            : new Vector(Bounds.Width / 2 - extent.Center.X * _zoom, Bounds.Height / 2 - extent.Center.Y * _zoom);
        InvalidateVisual();
    }

    /// <summary>Pans a node selected elsewhere (the device list) into the middle of the view when it is outside it.</summary>
    void Reveal(string? id)
    {
        if (id is null || Bounds.Width <= 0 || !_layout.Nodes.TryGetValue(id, out var p)) return;
        var at = new Point(p.Center.X * _zoom + _pan.X, p.Center.Y * _zoom + _pan.Y);
        if (new Rect(Bounds.Size).Deflate(48).Contains(at)) return;
        _pan = new Vector(Bounds.Width / 2 - p.Center.X * _zoom, Bounds.Height / 2 - p.Center.Y * _zoom);
        _needsFit = false;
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
        e.Pointer.Capture(null);
        if (!_dragging)
        {
            var hit = Hit(e.GetPosition(this));
            if (hit?.Node.Id == NetworkMapLayout.RouteId) ShowRoute = true;
            else SelectedId = hit?.Node.Id;
        }
        (_pressed, _dragging) = (false, false);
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
        _kinds.Clear();
        foreach (var p in _layout.Placed.Values) (p.Label, p.Sub) = (null, null);
        foreach (var r in _layout.Regions) (r.Text, r.CountText) = (null, null);
        foreach (var l in _layout.Links) l.Label = null;
        InvalidateVisual();
    }

    IBrush Brush(string key, IBrush fallback) => this.TryFindResource(key, ActualThemeVariant, out var v) && v is IBrush b ? b : fallback;

    static Color ColorOf(IBrush brush) => brush is ISolidColorBrush s ? s.Color : Colors.Gray;

    void EnsureTheme()
    {
        if (_themed) return;
        _themed = true;
        _text = Brush("TextFillColorPrimaryBrush", Brushes.Black);
        _secondary = Brush("TextFillColorSecondaryBrush", Brushes.Gray);
        _nodeFill = Brush("SolidBackgroundFillColorTertiaryBrush", Brushes.White);
        _hoverFill = Brush("SubtleFillColorSecondaryBrush", Brushes.LightGray);
        _background = Brush("SolidBackgroundFillColorBaseBrush", Brushes.White);
        _pillFill = Brush("SolidBackgroundFillColorSecondaryBrush", Brushes.WhiteSmoke);
        _accent = Brush("AccentFillColorDefaultBrush", Brushes.DodgerBlue);
        var accent = ColorOf(_accent);
        _halo = new ImmutableSolidColorBrush(accent, 0.22);
        _edge = new ImmutablePen(new ImmutableSolidColorBrush(ColorOf(Brush("ControlStrongStrokeColorDefaultBrush", Brushes.Gray)), 0.7), 1.5);
        _nodePen = new ImmutablePen(Brush("ControlStrokeColorDefaultBrush", Brushes.Gray).ToImmutable(), 1);
        _hoverPen = new ImmutablePen(new ImmutableSolidColorBrush(accent, 0.6), 1.5);
        _selectPen = new ImmutablePen(_accent.ToImmutable(), 2.5);
        _selfPen = new ImmutablePen(_accent.ToImmutable(), 2.5);
        _cutout = new ImmutablePen(_nodeFill.ToImmutable(), 2);
        _status = [Brush("SystemFillColorSuccessBrush", Brushes.Green), Brush("SystemFillColorCautionBrush", Brushes.Orange), Brush("SystemFillColorCriticalBrush", Brushes.Red)];
        _groupStyles = [.. GroupBrushes.Select(key =>
        {
            var color = ColorOf(Brush(key, Brushes.Gray));
            return ((IBrush)new ImmutableSolidColorBrush(color, 0.05), (IPen)new ImmutablePen(new ImmutableSolidColorBrush(color, 0.45), 1), (IBrush)new ImmutableSolidColorBrush(color));
        })];
        var family = TextElement.GetFontFamily(this);
        _typeface = new Typeface(family);
        _strong = new Typeface(family, FontStyle.Normal, FontWeight.SemiBold);
        _mono = new Typeface(this.TryFindResource("MonoFont", ActualThemeVariant, out var mono) && mono is FontFamily m ? m : family);
        _fontSize = this.TryFindResource("CaptionTextBlockFontSize", ActualThemeVariant, out var size) && size is double d ? d : 12;
    }

    (IBrush Color, IBrush Tint, IPen Ring) Kind(DeviceKind kind)
    {
        if (!_kinds.TryGetValue(kind, out var style))
        {
            var color = ColorOf(Brush(KindBrushKey(kind), Brushes.Gray));
            _kinds[kind] = style = (new ImmutableSolidColorBrush(color), new ImmutableSolidColorBrush(color, 0.16), new ImmutablePen(new ImmutableSolidColorBrush(color, 0.85), 1.5));
        }
        return style;
    }

    FormattedText Text(string text, IBrush brush, double maxWidth, Typeface typeface, double size) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, brush)
        {
            MaxTextWidth = maxWidth,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };

    SymbolImage Icon(Symbol symbol, double size, DeviceKind kind, IBrush brush)
    {
        if (!_icons.TryGetValue((symbol, size, kind), out var image))
            _icons[(symbol, size, kind)] = image = new SymbolImage { Symbol = symbol, FontSize = size, Foreground = brush };
        return image;
    }

    static Symbol SymbolOf(MapNode n) => n.Kind switch
    {
        MapNodeKind.Internet => Symbol.Globe,
        MapNodeKind.Router => Symbol.Router,
        MapNodeKind.ThisComputer => Symbol.Desktop,
        _ => ShellMenu.Icon(Network.Icon(n.Device)) ?? Symbol.QuestionCircle,
    };

    /// <summary>Response time → good (under 20 ms), slow (under 150 ms) or bad.</summary>
    IBrush Status(double rtt) => _status[rtt < 20 ? 0 : rtt < 150 ? 1 : 2];

    static string Ms(double rtt) => rtt.ToString(rtt < 10 ? "0.#" : "0", CultureInfo.CurrentCulture) + " ms";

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
        var small = _fontSize - 1;
        foreach (var r in _layout.Regions)
        {
            if (!view.Intersects(r.Box)) continue;
            var (fill, stroke, text) = _groupStyles[r.Color % _groupStyles.Length];
            context.DrawRectangle(fill, stroke, r.Box, 10, 10);
            if (!labels) continue;
            var title = r.Text ??= Text(r.Title, text, r.Box.Width - 140, _strong, _fontSize + 1);
            context.DrawText(title, r.Box.TopLeft + new Vector(14, 10));
            var count = r.CountText ??= Text(r.Count == 1 ? "1 device" : $"{r.Count} devices", _secondary!, 120, _typeface, small);
            context.DrawText(count, new Point(r.Box.Right - 14 - count.Width, r.Box.Top + 11));
        }

        foreach (var l in _layout.Links)
        {
            if (!view.Intersects(l.Box)) continue;
            if (l.Curve is { } curve) context.DrawGeometry(null, _edge, curve);
            else context.DrawLine(_edge!, l.From, l.To);
            if (!labels || l.Text is null) continue;
            var label = l.Label ??= Text(l.Text, _secondary!, 160, _typeface, small);
            var mid = new Point((l.From.X + l.To.X) / 2, (l.From.Y + l.To.Y) / 2);
            var pill = new Rect(mid.X - label.Width / 2 - 8, mid.Y - label.Height / 2 - 3, label.Width + 16, label.Height + 6);
            context.DrawRectangle(_pillFill, _nodePen, pill, pill.Height / 2, pill.Height / 2);
            context.DrawText(label, new Point(pill.X + 8, pill.Y + 3));
        }

        var matches = Matches;
        foreach (var p in _layout.Placed.Values)
        {
            if (!view.Intersects(p.Bounds)) continue;
            var n = p.Node;
            var selected = n.Id == SelectedId;
            var hovered = p == _hover;
            if (n.Kind == MapNodeKind.Segment)
            {
                if (selected || hovered) context.DrawRectangle(selected ? null : _hoverFill, selected ? _selectPen : null, p.Bounds, 10, 10);
                continue;
            }
            if (n.Id == NetworkMapLayout.RouteId)
            {
                DrawRoute(context, p, hovered);
                continue;
            }
            if (n.Kind == MapNodeKind.Hop)
            {
                context.DrawEllipse(hovered ? _accent : _nodeFill, selected ? _selectPen : _nodePen, p.Center, 6, 6);
                if (!labels) continue;
                var hop = p.Label ??= Text(n.Label, _text!, NetworkMapLayout.CellWidth, _typeface, _fontSize);
                context.DrawText(hop, new Point(p.Center.X + 14, p.Center.Y - hop.Height / 2));
                if (n.RttMs is double hopRtt)
                {
                    var time = p.Sub ??= Text(Ms(hopRtt), Status(hopRtt), 80, _typeface, small);
                    context.DrawText(time, new Point(p.Center.X + 22 + hop.Width, p.Center.Y - time.Height / 2));
                }
                continue;
            }

            var dim = matches is not null && n.Kind is MapNodeKind.Device or MapNodeKind.ThisComputer && !matches.Contains(n.Id);
            if (!dim) DrawNode(context, p, selected, hovered, labels);
            else
                using (context.PushOpacity(Dimmed))
                    DrawNode(context, p, selected, hovered, labels);
        }
    }

    /// <summary>A device, this computer, a router or the internet: tinted circle, kind icon, response-time dot, name and address.</summary>
    void DrawNode(DrawingContext context, MapPlacement p, bool selected, bool hovered, bool labels)
    {
        var n = p.Node;
        var small = _fontSize - 1;
            var big = n.Kind is MapNodeKind.Router or MapNodeKind.Internet;
            var radius = big ? NetworkMapLayout.BigRadius : NetworkMapLayout.NodeRadius;
            var kind = n.Kind == MapNodeKind.Internet ? DeviceKind.Unknown : n.Device;
            var (color, tint, ring) = Kind(kind);
            if (selected) context.DrawEllipse(_halo, null, p.Center, radius + 8, radius + 8);
            context.DrawEllipse(_nodeFill, null, p.Center, radius, radius);
            context.DrawEllipse(hovered ? _hoverFill : tint, n.Kind == MapNodeKind.ThisComputer || selected ? _selfPen : hovered ? _hoverPen : ring, p.Center, radius, radius);
            if (n.Kind == MapNodeKind.ThisComputer) context.DrawEllipse(null, _selfPen, p.Center, radius + 4, radius + 4);
            var icon = Icon(SymbolOf(n), big ? radius : radius * 0.95, kind, n.Kind == MapNodeKind.Internet ? _text! : color);
            var size = icon.Size;
            context.DrawImage(icon, new Rect(p.Center.X - size.Width / 2, p.Center.Y - size.Height / 2, size.Width, size.Height));
            if (n.RttMs is double rtt)
            {
                var dot = new Point(p.Center.X + radius * 0.72, p.Center.Y - radius * 0.72);
                context.DrawEllipse(Status(rtt), _cutout, dot, 5, 5);
            }
            if (!labels) return;

            var weight = n.Kind == MapNodeKind.Device ? _typeface : _strong;
            var label = p.Label ??= Text(n.Label, _text!, big ? 2 * NetworkMapLayout.CellWidth : NetworkMapLayout.CellWidth - 10, weight, _fontSize);
            var sub = n.Address is { } address && address != n.Label
                ? p.Sub ??= Text(address, _secondary!, big ? 2 * NetworkMapLayout.CellWidth : NetworkMapLayout.CellWidth - 10, _mono, small)
                : null;
            if (big)
            {
                var top = p.Center.Y - (label.Height + (sub?.Height ?? 0)) / 2;
                context.DrawText(label, new Point(p.Center.X + radius + 10, top));
                if (sub is not null) context.DrawText(sub, new Point(p.Center.X + radius + 10, top + label.Height));
            }
            else
            {
                var y = p.Center.Y + radius + 6;
                context.DrawText(label, new Point(p.Center.X - label.Width / 2, y));
                if (sub is not null) context.DrawText(sub, new Point(p.Center.X - sub.Width / 2, y + label.Height));
            }
    }

    /// <summary>The collapsed traceroute: a pill with the hop count and the last hop's time; a click shows every hop.</summary>
    void DrawRoute(DrawingContext context, MapPlacement p, bool hovered)
    {
        var b = p.Bounds;
        context.DrawRectangle(hovered ? _hoverFill : _pillFill, hovered ? _hoverPen : _nodePen, b, b.Height / 2, b.Height / 2);
        var label = p.Label ??= Text(p.Node.Label, _text!, 90, _strong, _fontSize);
        var time = p.Node.RttMs is double rtt ? p.Sub ??= Text(Ms(rtt), Status(rtt), 60, _typeface, _fontSize - 1) : null;
        var width = label.Width + (time is null ? 0 : time.Width + 8);
        var x = b.Center.X - width / 2;
        context.DrawText(label, new Point(x, b.Center.Y - label.Height / 2));
        if (time is not null) context.DrawText(time, new Point(x + label.Width + 8, b.Center.Y - time.Height / 2));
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
