using System.Globalization;
using System.Windows.Input;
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
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.Views;

/// <summary>An item of the map where <see cref="PveTopologyLayout"/> put it; <see cref="Label"/> and <see cref="Sub"/> cache its shaped text.</summary>
public sealed class PveTopoPlacement(PveTopoItem item, int column)
{
    public PveTopoItem Item { get; internal set; } = item;
    public int Column { get; } = column;
    public Rect Box { get; internal set; }
    internal FormattedText? Label, Sub;
}

/// <summary>A drawn link between two placed items, with its curve and label position.</summary>
public sealed class PveTopoEdge(PveTopoLink link, PveTopoPlacement from, PveTopoPlacement to)
{
    public PveTopoLink Link { get; } = link;
    public PveTopoPlacement From { get; } = from;
    public PveTopoPlacement To { get; } = to;
    internal Geometry Curve { get; private set; } = null!;
    internal Point Mid { get; private set; }
    internal Rect Box { get; private set; }
    internal FormattedText? Label;

    /// <summary>A curve from the left item's right edge to the right item's left edge (the other way round when dragged past each other).</summary>
    internal void Shape()
    {
        var (a, b) = (From.Box, To.Box);
        if (Math.Abs(a.Center.X - b.Center.X) < a.Width / 2)
        {
            // Same column (a VLAN or VNet on a bridge): a loop out on the left, clear of the cards in between.
            var (s, e) = (new Point(a.Left, a.Center.Y), new Point(b.Left, b.Center.Y));
            var loop = 28 + Math.Min(40, Math.Abs(e.Y - s.Y) / 6);
            var g0 = new StreamGeometry();
            using (var g = g0.Open())
            {
                g.BeginFigure(s, false);
                g.CubicBezierTo(new Point(s.X - loop, s.Y), new Point(e.X - loop, e.Y), e);
                g.EndFigure(false);
            }
            Curve = g0;
            Mid = new Point(Math.Min(s.X, e.X) - loop * 0.75, (s.Y + e.Y) / 2);
            Box = new Rect(Math.Min(s.X, e.X) - loop, Math.Min(s.Y, e.Y), loop, Math.Abs(e.Y - s.Y)).Inflate(12);
            return;
        }
        var forward = a.Center.X <= b.Center.X;
        var p = forward ? new Point(a.Right, a.Center.Y) : new Point(a.Left, a.Center.Y);
        var q = forward ? new Point(b.Left, b.Center.Y) : new Point(b.Right, b.Center.Y);
        var bend = Math.Max(36, Math.Abs(q.X - p.X) / 2) * (forward ? 1 : -1);
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(p, false);
            g.CubicBezierTo(new Point(p.X + bend, p.Y), new Point(q.X - bend, q.Y), q);
            g.EndFigure(false);
        }
        Curve = geometry;
        Mid = new Point((p.X + q.X) / 2, (p.Y + q.Y) / 2);
        Box = new Rect(Math.Min(p.X, q.X) - Math.Abs(bend), Math.Min(p.Y, q.Y) - 12, Math.Abs(q.X - p.X) + 2 * Math.Abs(bend), Math.Abs(q.Y - p.Y) + 24);
    }
}

/// <summary>A node's lane: its box, its header (the node item), whether it is collapsed.</summary>
public sealed class PveTopoLane(PveTopoPlacement header, Rect box, bool collapsed, int guests)
{
    public PveTopoPlacement Header { get; } = header;
    public Rect Box { get; internal set; } = box;
    public bool Collapsed { get; } = collapsed;
    public int Guests { get; } = guests;
    internal FormattedText? Title, Sub;
    /// <summary>The chevron that collapses or expands the lane.</summary>
    public Rect Toggle => new(Header.Box.X + 8, Header.Box.Y + 8, 22, 22);
}

/// <summary>
/// Places a <see cref="PveTopology"/>: one lane per node, stacked; in a lane up to five columns, left to right: ports, bonds,
/// VLANs, bridges and VNets, guests (a kind no node has takes no column, and every lane uses the same columns). Guests stack by the bridge they use; every other item sits at the middle of what it links to on its
/// right (barycentres, pushed down so nothing overlaps), so links run mostly straight. Dragged items keep their offset by id.
/// </summary>
public sealed class PveTopologyLayout
{
    public const double ItemWidth = 176, GuestWidth = 204, ItemHeight = 44, RowGap = 10, ColumnGap = 80, GuestGap = 130, Pad = 16, Header = 40, LaneGap = 24;
    /// <summary>Each column's x: only the columns some item uses take room.</summary>
    readonly double[] _columns = new double[5];

    /// <summary>A lane's width: its header holds the node's name and summary at least.</summary>
    public double LaneWidth { get; private set; }

    readonly Dictionary<string, PveTopoPlacement> _placed = [];
    public IReadOnlyDictionary<string, PveTopoPlacement> Placed => _placed;
    internal Dictionary<string, PveTopoPlacement> Items => _placed;
    public List<PveTopoLane> Lanes { get; } = [];
    public List<PveTopoEdge> Edges { get; } = [];
    public Rect Extent { get; private set; }

    static int ColumnOf(PveTopoKind kind) => kind switch
    {
        PveTopoKind.Port => 0,
        PveTopoKind.Bond => 1,
        PveTopoKind.Vlan => 2,
        PveTopoKind.Bridge or PveTopoKind.Vnet => 3,
        _ => 4,
    };

    public void Update(PveTopology topology, IReadOnlySet<string> collapsed, IReadOnlyDictionary<string, (double X, double Y)> offsets)
    {
        // Shaped text survives an update for an item whose text didn't change.
        var old = new Dictionary<string, PveTopoPlacement>(_placed);
        _placed.Clear();
        Lanes.Clear();
        Edges.Clear();
        var neighbours = topology.Links.SelectMany(l => (KeyValuePair<string, string>[])[new(l.From, l.To), new(l.To, l.From)])
            .ToLookup(kv => kv.Key, kv => kv.Value);
        // A VLAN on a bridge (vmbr0.20: the node's own address on a VLAN) sits under its bridge, not in the VLAN column feeding it.
        var kinds = topology.Items.ToDictionary(i => i.Id, i => i.Kind);
        var onBridge = topology.Links.Where(l => kinds.GetValueOrDefault(l.To) == PveTopoKind.Vlan && kinds.GetValueOrDefault(l.From) == PveTopoKind.Bridge)
            .ToDictionary(l => l.To, l => l.From);
        int Column(PveTopoItem i) => onBridge.ContainsKey(i.Id) ? 3 : ColumnOf(i.Kind);
        var used = topology.Items.Where(i => i.Kind != PveTopoKind.Node).Select(Column).ToHashSet();
        var x = 0d;
        for (var c = 0; c < 5; c++)
        {
            _columns[c] = x;
            if (used.Contains(c)) x += c == 4 ? GuestWidth + ColumnGap : ItemWidth + (c == 3 || !used.Contains(3) && c == 2 ? GuestGap : ColumnGap);
        }
        LaneWidth = Math.Max(2 * Pad + x - ColumnGap, 560);
        var y = 0d;
        var byNode = topology.Items.Where(i => i.Kind != PveTopoKind.Node).GroupBy(i => i.Node).ToDictionary(g => g.Key);
        foreach (var lane in topology.Items.Where(i => i.Kind == PveTopoKind.Node))
        {
            var header = Place(lane, 4, old);
            header.Box = new Rect(0, y, LaneWidth, Header);
            var members = byNode.TryGetValue(lane.Node, out var g) ? g.ToList() : [];
            var isCollapsed = collapsed.Contains(lane.Id);
            var guests = members.Count(m => m.Kind == PveTopoKind.Guest);
            if (isCollapsed || members.Count == 0)
            {
                Lanes.Add(new(header, header.Box, isCollapsed, guests));
                y += Header + LaneGap;
                continue;
            }
            var top = y + Header + Pad / 2;
            var columns = members.GroupBy(Column).ToDictionary(c => c.Key, c => c.ToList());
            Dictionary<string, double> centre = [];

            // Guests first, grouped by the bridge they use (bridges in name order, VNets after them).
            var bridges = columns.GetValueOrDefault(3, []).OrderBy(b => b.Kind).ThenBy(b => b.Label, StringComparer.Ordinal).Select((b, i) => (b.Id, i)).ToDictionary(x => x.Id, x => x.i);
            var next = top;
            foreach (var guest in columns.GetValueOrDefault(4, []).OrderBy(gu => neighbours[gu.Id].Select(n => bridges.GetValueOrDefault(n, int.MaxValue)).DefaultIfEmpty(int.MaxValue).Min())
                         .ThenBy(gu => gu.VmId))
            {
                var p = Place(guest, 4, old);
                p.Box = new Rect(Pad + _columns[4], next, GuestWidth, ItemHeight);
                centre[guest.Id] = p.Box.Center.Y;
                next += ItemHeight + RowGap;
            }
            var bottom = next;

            // Then right to left: each item at the middle of what it links to on its right.
            for (var c = 3; c >= 0; c--)
            {
                var list = columns.GetValueOrDefault(c, []);
                var wanted = list.Select(item => (item, at: neighbours[item.Id].Where(centre.ContainsKey).Select(n => centre[n]).DefaultIfEmpty(double.MaxValue).Average())).ToList();
                // A VLAN on a bridge goes right after its bridge.
                var at = wanted.ToDictionary(w => w.item.Id, w => w.at);
                wanted = [.. wanted.Select(w => onBridge.TryGetValue(w.item.Id, out var b) && at.TryGetValue(b, out var bat) ? (w.item, at: bat + 0.001) : w)
                    .OrderBy(x => x.at).ThenBy(x => x.item.Label, StringComparer.Ordinal)];
                var free = top;
                foreach (var (item, at0) in wanted)
                {
                    var p = Place(item, c, old);
                    var want = at0 >= double.MaxValue / 2 ? free : at0 - ItemHeight / 2;
                    var itemTop = Math.Max(want, free);
                    p.Box = new Rect(Pad + _columns[c], itemTop, ItemWidth, ItemHeight);
                    centre[item.Id] = p.Box.Center.Y;
                    free = itemTop + ItemHeight + RowGap;
                    bottom = Math.Max(bottom, free);
                }
            }
            var box = new Rect(0, y, LaneWidth, bottom - y + Pad / 2);
            Lanes.Add(new(header, box, false, guests));
            y = box.Bottom + LaneGap;
        }

        // Dragged items keep their offset; a lane grows to hold them.
        foreach (var (id, offset) in offsets)
            if (_placed.TryGetValue(id, out var p) && p.Item.Kind != PveTopoKind.Node) p.Box = p.Box.Translate(new Vector(offset.X, offset.Y));
        for (var i = 0; i < Lanes.Count; i++)
        {
            var lane = Lanes[i];
            if (lane.Collapsed) continue;
            foreach (var p in _placed.Values.Where(p => p.Item.Node == lane.Header.Item.Node && p.Item.Kind != PveTopoKind.Node)) lane.Box = lane.Box.Union(p.Box.Inflate(Pad / 2));
        }

        foreach (var link in topology.Links)
            if (_placed.TryGetValue(link.From, out var from) && _placed.TryGetValue(link.To, out var to) && from.Item.Kind != PveTopoKind.Node && to.Item.Kind != PveTopoKind.Node)
            {
                var edge = new PveTopoEdge(link, from, to);
                edge.Shape();
                Edges.Add(edge);
            }
        Extent = Lanes.Count == 0 ? default : Lanes.Select(l => l.Box).Aggregate((a, b) => a.Union(b));
    }

    PveTopoPlacement Place(PveTopoItem item, int column, Dictionary<string, PveTopoPlacement> old)
    {
        var p = new PveTopoPlacement(item, column);
        if (old.TryGetValue(item.Id, out var was) && was.Item.Label == item.Label && was.Item.Detail == item.Detail) (p.Label, p.Sub) = (was.Label, was.Sub);
        _placed[item.Id] = p;
        return p;
    }

    /// <summary>Moves an item by <paramref name="delta"/> (a drag) and reshapes its links.</summary>
    public void Move(PveTopoPlacement p, Vector delta)
    {
        p.Box = p.Box.Translate(delta);
        foreach (var e in Edges)
            if (e.From == p || e.To == p) e.Shape();
        foreach (var lane in Lanes)
            if (lane.Header.Item.Node == p.Item.Node) lane.Box = lane.Box.Union(p.Box.Inflate(Pad / 2));
        Extent = Extent.Union(p.Box);
    }

    /// <summary>The item (or lane header) at <paramref name="world"/>.</summary>
    public PveTopoPlacement? HitTest(Point world)
    {
        foreach (var p in _placed.Values)
            if (p.Item.Kind != PveTopoKind.Node && p.Box.Contains(world)) return p;
        foreach (var lane in Lanes)
            if (lane.Header.Box.Contains(world)) return lane.Header;
        return null;
    }

    public PveTopoLane? LaneAt(Point world) => Lanes.FirstOrDefault(l => l.Header.Box.Contains(world));
}

/// <summary>
/// Draws a cluster's network (<see cref="PveTopologyLayout"/>): a lane per node (collapsible), its ports, bonds, VLANs, bridges and
/// VNets, and its guests, linked by curves labelled with the guest's device and VLAN tag; down items and links greyed and dashed,
/// pending ones marked. Drag the background or the wheel pans, Ctrl+wheel zooms; drag an item to move it (<see cref="Offsets"/>);
/// hover and selection light up an item's links; a click selects (<see cref="SelectedId"/>, two-way), a double-click or Enter runs
/// <see cref="ActivateCommand"/>, Delete <see cref="DeleteCommand"/>, a right-click or Shift+F10 raises <see cref="ItemMenuRequested"/>.
/// Arrows move the selection (up and down in a column, left and right along links). Only what is in view is drawn.
/// </summary>
public sealed class PveTopologyView : Control
{
    public static readonly StyledProperty<PveTopology?> TopologyProperty = AvaloniaProperty.Register<PveTopologyView, PveTopology?>(nameof(Topology));
    public static readonly StyledProperty<string?> SelectedIdProperty =
        AvaloniaProperty.Register<PveTopologyView, string?>(nameof(SelectedId), defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<IReadOnlySet<string>?> MatchesProperty = AvaloniaProperty.Register<PveTopologyView, IReadOnlySet<string>?>(nameof(Matches));
    public static readonly StyledProperty<ICommand?> ActivateCommandProperty = AvaloniaProperty.Register<PveTopologyView, ICommand?>(nameof(ActivateCommand));
    public static readonly StyledProperty<ICommand?> DeleteCommandProperty = AvaloniaProperty.Register<PveTopologyView, ICommand?>(nameof(DeleteCommand));
    public static readonly StyledProperty<Dictionary<string, (double X, double Y)>?> OffsetsProperty =
        AvaloniaProperty.Register<PveTopologyView, Dictionary<string, (double X, double Y)>?>(nameof(Offsets));
    public static readonly StyledProperty<HashSet<string>?> CollapsedProperty = AvaloniaProperty.Register<PveTopologyView, HashSet<string>?>(nameof(Collapsed));

    const double MinZoom = 0.15, MaxZoom = 3, LabelZoom = 0.4, ZoomStep = 1.15, Dimmed = 0.25;

    readonly PveTopologyLayout _layout = new();
    readonly Dictionary<(Symbol, PveTopoKind, string?), SymbolImage> _icons = [];
    double _zoom = 1;
    Vector _pan;
    bool _needsFit = true, _pressed, _dragging, _panning;
    /// <summary>The user panned, zoomed or moved an item: a new layout no longer refits the view.</summary>
    bool _userMoved;
    Point _pressAt, _lastAt;
    Vector _panAtPress;
    PveTopoPlacement? _hover, _pressedOn;
    Cursor? _hand, _move;

    bool _themed;
    IBrush? _text, _secondary, _cardFill, _hoverFill, _background, _accent, _halo, _pillFill, _laneFill, _up, _down, _caution;
    IPen? _edge, _edgeDown, _edgeLit, _cardPen, _selectPen, _lanePen, _hoverPen, _chevronPen;
    readonly Dictionary<(PveTopoKind, string?), (IBrush Color, IBrush Tint)> _kinds = [];
    Typeface _typeface, _strong, _mono;
    double _fontSize = 12;

    public PveTopologyView()
    {
        ClipToBounds = true;
        Focusable = true;
        ActualThemeVariantChanged += (_, _) => ResetTheme();
        DoubleTapped += (_, e) =>
        {
            if (Hit(e.GetPosition(this)) is { } p) Activate(p.Item.Id);
        };
    }

    public PveTopology? Topology { get => GetValue(TopologyProperty); set => SetValue(TopologyProperty, value); }
    public string? SelectedId { get => GetValue(SelectedIdProperty); set => SetValue(SelectedIdProperty, value); }
    /// <summary>The item ids the search lets through; null: no search, nothing dimmed.</summary>
    public IReadOnlySet<string>? Matches { get => GetValue(MatchesProperty); set => SetValue(MatchesProperty, value); }
    public ICommand? ActivateCommand { get => GetValue(ActivateCommandProperty); set => SetValue(ActivateCommandProperty, value); }
    public ICommand? DeleteCommand { get => GetValue(DeleteCommandProperty); set => SetValue(DeleteCommandProperty, value); }
    /// <summary>Where the user dragged items to, by id (the tab keeps it, so it survives a refresh).</summary>
    public Dictionary<string, (double X, double Y)>? Offsets { get => GetValue(OffsetsProperty); set => SetValue(OffsetsProperty, value); }
    /// <summary>The node lanes folded to their header, by node item id (kept by the tab).</summary>
    public HashSet<string>? Collapsed { get => GetValue(CollapsedProperty); set => SetValue(CollapsedProperty, value); }

    /// <summary>A right-click or Shift+F10 on an item: the id, and where to open the menu (view coordinates).</summary>
    public event Action<string, Point>? ItemMenuRequested;

    internal PveTopologyLayout Layout => _layout;
    internal double Zoom => _zoom;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TopologyProperty) Relayout();
        else if (change.Property == SelectedIdProperty)
        {
            if (!_pressed) Reveal(SelectedId);
            InvalidateVisual();
        }
        else if (change.Property == MatchesProperty) InvalidateVisual();
        else if (change.Property == BoundsProperty && _needsFit && Bounds.Width > 0 && _layout.Lanes.Count > 0) Fit();
    }

    void Relayout()
    {
        _layout.Update(Topology ?? PveTopology.Empty, Collapsed ?? [], Offsets ?? []);
        _hover = null;
        if (_needsFit || !_userMoved) Fit();
        InvalidateVisual();
    }

    // ---- View ----

    /// <summary>Zooms and centres so the whole map is in view (no further than 1:1), or its top at a readable zoom when it is tall.</summary>
    public void Fit()
    {
        var extent = _layout.Extent;
        if (Bounds.Width <= 0 || extent.Width <= 0)
        {
            _needsFit = true;
            return;
        }
        _needsFit = false;
        var whole = Math.Clamp(Math.Min((Bounds.Width - 32) / extent.Width, (Bounds.Height - 32) / extent.Height), MinZoom, 1);
        var readable = Math.Min(1, Math.Max(whole, Math.Min(0.7, (Bounds.Width - 32) / extent.Width)));
        _zoom = readable;
        _pan = new Vector(Bounds.Width / 2 - extent.Center.X * _zoom, _zoom > whole ? 16 - extent.Top * _zoom : Bounds.Height / 2 - extent.Center.Y * _zoom);
        InvalidateVisual();
    }

    void Reveal(string? id)
    {
        if (id is null || Bounds.Width <= 0 || !_layout.Placed.TryGetValue(id, out var p)) return;
        var at = new Point(p.Box.Center.X * _zoom + _pan.X, p.Box.Center.Y * _zoom + _pan.Y);
        if (new Rect(Bounds.Size).Deflate(40).Contains(at)) return;
        _pan = new Vector(Bounds.Width / 2 - p.Box.Center.X * _zoom, Bounds.Height / 2 - p.Box.Center.Y * _zoom);
        _needsFit = false;
    }

    public void ZoomBy(double factor, Point? at = null)
    {
        var pivot = at ?? new Point(Bounds.Width / 2, Bounds.Height / 2);
        var world = ToWorld(pivot);
        _zoom = Math.Clamp(_zoom * factor, MinZoom, MaxZoom);
        _pan = new Vector(pivot.X - world.X * _zoom, pivot.Y - world.Y * _zoom);
        (_needsFit, _userMoved) = (false, true);
        InvalidateVisual();
    }

    Point ToWorld(Point view) => new((view.X - _pan.X) / _zoom, (view.Y - _pan.Y) / _zoom);
    Point ToView(Point world) => new(world.X * _zoom + _pan.X, world.Y * _zoom + _pan.Y);

    PveTopoPlacement? Hit(Point view) => _layout.HitTest(ToWorld(view));

    void Activate(string id)
    {
        if (ActivateCommand is { } command && command.CanExecute(id)) command.Execute(id);
    }

    /// <summary>Folds or unfolds a node's lane.</summary>
    public void ToggleLane(string nodeId)
    {
        var set = Collapsed ??= [];
        if (!set.Add(nodeId)) set.Remove(nodeId);
        Relayout();
    }

    // ---- Input ----

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        var at = e.GetPosition(this);
        Focus();
        if (point.Properties.IsRightButtonPressed)
        {
            if (Hit(at) is { } p)
            {
                SelectedId = p.Item.Id;
                ItemMenuRequested?.Invoke(p.Item.Id, at);
            }
            e.Handled = true;
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;
        if (_layout.LaneAt(ToWorld(at)) is { } lane && lane.Toggle.Contains(ToWorld(at)))
        {
            ToggleLane(lane.Header.Item.Id);
            e.Handled = true;
            return;
        }
        _pressedOn = Hit(at);
        (_pressed, _dragging, _panning, _pressAt, _lastAt, _panAtPress) = (true, false, false, at, at, _pan);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var at = e.GetPosition(this);
        if (_pressed)
        {
            var delta = at - _pressAt;
            if (!_dragging && !_panning && Math.Abs(delta.X) + Math.Abs(delta.Y) < 4) return;
            if (_pressedOn is { Item.Kind: not PveTopoKind.Node } item)
            {
                // Dragging an item moves it; the tab keeps its offset.
                _dragging = true;
                var step = (at - _lastAt) / _zoom;
                _layout.Move(item, step);
                var offsets = Offsets ??= [];
                var was = offsets.GetValueOrDefault(item.Item.Id);
                offsets[item.Item.Id] = (was.X + step.X, was.Y + step.Y);
                Cursor = _move ??= new Cursor(StandardCursorType.SizeAll);
            }
            else
            {
                _panning = true;
                _pan = _panAtPress + delta;
            }
            _lastAt = at;
            (_needsFit, _userMoved) = (false, true);
            InvalidateVisual();
            return;
        }
        var hit = Hit(at);
        if (hit == _hover) return;
        _hover = hit;
        ToolTip.SetTip(this, hit is null ? null : hit.Item.Detail is { } d ? $"{hit.Item.Label}\n{d}" : hit.Item.Label);
        ToolTip.SetIsOpen(this, hit is not null);
        Cursor = hit is null ? null : _hand ??= new Cursor(StandardCursorType.Hand);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_pressed) return;
        e.Pointer.Capture(null);
        if (!_dragging && !_panning) SelectedId = _pressedOn?.Item.Id;
        else if (_dragging) Cursor = _hand;
        (_pressed, _dragging, _panning, _pressedOn) = (false, false, false, null);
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
            _pan += (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? new Vector(e.Delta.Y, e.Delta.X) : e.Delta) * 48;
            (_needsFit, _userMoved) = (false, true);
            InvalidateVisual();
        }
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var ctrl = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
        var selected = SelectedId is { } id && _layout.Placed.TryGetValue(id, out var s) ? s : null;
        switch (e.Key)
        {
            case Key.D0 or Key.NumPad0 when ctrl: Fit(); break;
            case Key.OemPlus or Key.Add when ctrl: ZoomBy(ZoomStep); break;
            case Key.OemMinus or Key.Subtract when ctrl: ZoomBy(1 / ZoomStep); break;
            case Key.Escape when SelectedId is not null: SelectedId = null; break;
            case Key.Enter when selected is not null: Activate(selected.Item.Id); break;
            case Key.Space when selected is { Item.Kind: PveTopoKind.Node }: ToggleLane(selected.Item.Id); break;
            case Key.Delete when selected is not null && DeleteCommand is { } delete && delete.CanExecute(selected.Item.Id): delete.Execute(selected.Item.Id); break;
            case Key.Apps or Key.F10 when selected is not null && (e.Key == Key.Apps || e.KeyModifiers.HasFlag(KeyModifiers.Shift)):
                ItemMenuRequested?.Invoke(selected.Item.Id, ToView(selected.Box.BottomLeft));
                break;
            case Key.Up or Key.Down or Key.Left or Key.Right: SelectedId = Step(selected, e.Key)?.Item.Id ?? SelectedId ?? First()?.Item.Id; break;
            default: return;
        }
        e.Handled = true;
    }

    PveTopoPlacement? First() => _layout.Lanes.FirstOrDefault()?.Header;

    /// <summary>The next item for an arrow key: up and down in the same column of the lane (lanes in between), left and right along a link.</summary>
    PveTopoPlacement? Step(PveTopoPlacement? from, Key key)
    {
        if (from is null) return null;
        var c = from.Box.Center;
        if (key is Key.Up or Key.Down)
        {
            var down = key == Key.Down;
            return _layout.Placed.Values.Where(p => p != from && (from.Item.Kind == PveTopoKind.Node ? p.Item.Kind == PveTopoKind.Node : Math.Abs(p.Box.Center.X - c.X) < PveTopologyLayout.ItemWidth / 2 || p.Item.Kind == PveTopoKind.Node))
                .Where(p => down ? p.Box.Center.Y > c.Y : p.Box.Center.Y < c.Y)
                .OrderBy(p => Math.Abs(p.Box.Center.Y - c.Y)).FirstOrDefault();
        }
        var right = key == Key.Right;
        var linked = _layout.Edges.Where(e => e.From == from || e.To == from).Select(e => e.From == from ? e.To : e.From)
            .Where(p => right ? p.Box.Center.X > c.X : p.Box.Center.X < c.X).OrderBy(p => Math.Abs(p.Box.Center.Y - c.Y)).FirstOrDefault();
        if (linked is not null || from.Item.Kind != PveTopoKind.Node || !right) return linked;
        // From a lane header, Right goes into the lane.
        return _layout.Placed.Values.Where(p => p.Item.Node == from.Item.Node && p.Item.Kind != PveTopoKind.Node).OrderBy(p => p.Box.Y).ThenBy(p => p.Box.X).FirstOrDefault();
    }

    // ---- Drawing ----

    void ResetTheme()
    {
        _themed = false;
        _icons.Clear();
        _kinds.Clear();
        foreach (var p in _layout.Items.Values) (p.Label, p.Sub) = (null, null);
        foreach (var l in _layout.Lanes) (l.Title, l.Sub) = (null, null);
        foreach (var e in _layout.Edges) e.Label = null;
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
        _cardFill = Brush("SolidBackgroundFillColorTertiaryBrush", Brushes.White);
        _hoverFill = Brush("SubtleFillColorSecondaryBrush", Brushes.LightGray);
        _background = Brush("SolidBackgroundFillColorBaseBrush", Brushes.White);
        _pillFill = Brush("SolidBackgroundFillColorSecondaryBrush", Brushes.WhiteSmoke);
        _laneFill = new ImmutableSolidColorBrush(ColorOf(Brush("ControlStrongStrokeColorDefaultBrush", Brushes.Gray)), 0.05);
        _accent = Brush("AccentFillColorDefaultBrush", Brushes.DodgerBlue);
        var accent = ColorOf(_accent);
        _halo = new ImmutableSolidColorBrush(accent, 0.18);
        _up = Brush("SystemFillColorSuccessBrush", Brushes.Green);
        _down = Brush("TextFillColorDisabledBrush", Brushes.Gray);
        _caution = Brush("SystemFillColorCautionBrush", Brushes.Orange);
        var stroke = ColorOf(Brush("ControlStrongStrokeColorDefaultBrush", Brushes.Gray));
        _edge = new ImmutablePen(new ImmutableSolidColorBrush(stroke, 0.65), 1.5);
        _edgeDown = new ImmutablePen(new ImmutableSolidColorBrush(stroke, 0.4), 1.25, new ImmutableDashStyle([4, 4], 0));
        _edgeLit = new ImmutablePen(_accent.ToImmutable(), 2.5);
        _cardPen = new ImmutablePen(Brush("ControlStrokeColorDefaultBrush", Brushes.Gray).ToImmutable(), 1);
        _lanePen = new ImmutablePen(new ImmutableSolidColorBrush(stroke, 0.35), 1);
        _hoverPen = new ImmutablePen(new ImmutableSolidColorBrush(accent, 0.6), 1.5);
        _selectPen = new ImmutablePen(_accent.ToImmutable(), 2);
        _chevronPen = new ImmutablePen(_secondary.ToImmutable(), 1.5);
        var family = TextElement.GetFontFamily(this);
        _typeface = new Typeface(family);
        _strong = new Typeface(family, FontStyle.Normal, FontWeight.SemiBold);
        _mono = new Typeface(this.TryFindResource("MonoFont", ActualThemeVariant, out var mono) && mono is FontFamily m ? m : family);
        _fontSize = this.TryFindResource("CaptionTextBlockFontSize", ActualThemeVariant, out var size) && size is double d ? d : 12;
    }

    /// <summary>An item kind's colour (a theme brush key), shared with the legend.</summary>
    public static string KindBrushKey(PveTopoKind kind, string? guestType = null) => kind switch
    {
        PveTopoKind.Port => "MethodWsBrush",
        PveTopoKind.Bond => "MethodPatchBrush",
        PveTopoKind.Vlan => "MethodGqlBrush",
        PveTopoKind.Bridge => "MethodPutBrush",
        PveTopoKind.Vnet => "MethodGrpcBrush",
        PveTopoKind.Guest => guestType == "lxc" ? "MethodPostBrush" : "MethodGetBrush",
        _ => "AccentFillColorDefaultBrush",
    };

    public static Symbol SymbolOf(PveTopoKind kind, string? guestType = null) => kind switch
    {
        PveTopoKind.Port => Symbol.PlugConnected,
        PveTopoKind.Bond => Symbol.Link,
        PveTopoKind.Vlan => Symbol.Tag,
        PveTopoKind.Bridge => Symbol.ArrowSplit,
        PveTopoKind.Vnet => Symbol.Cloud,
        PveTopoKind.Guest => guestType == "lxc" ? Symbol.Box : Symbol.Desktop,
        _ => Symbol.Server,
    };

    (IBrush Color, IBrush Tint) Kind(PveTopoKind kind, string? type)
    {
        if (!_kinds.TryGetValue((kind, type), out var style))
        {
            var color = ColorOf(Brush(KindBrushKey(kind, type), Brushes.Gray));
            _kinds[(kind, type)] = style = (new ImmutableSolidColorBrush(color), new ImmutableSolidColorBrush(color, 0.14));
        }
        return style;
    }

    SymbolImage Icon(PveTopoKind kind, string? type, IBrush brush)
    {
        var symbol = SymbolOf(kind, type);
        if (!_icons.TryGetValue((symbol, kind, type), out var image))
            _icons[(symbol, kind, type)] = image = new SymbolImage { Symbol = symbol, FontSize = 16, Foreground = brush };
        return image;
    }

    FormattedText Text(string text, IBrush brush, double maxWidth, Typeface typeface, double size) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, brush) { MaxTextWidth = maxWidth, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };

    public override void Render(DrawingContext context)
    {
        EnsureTheme();
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if (_layout.Lanes.Count == 0) return;
        using (context.PushTransform(Matrix.CreateScale(_zoom, _zoom) * Matrix.CreateTranslation(_pan)))
            Draw(context, new Rect(ToWorld(default), new Size(Bounds.Width / _zoom, Bounds.Height / _zoom)), _zoom >= LabelZoom);
    }

    /// <summary>The scene in world coordinates, culled to <paramref name="view"/>.</summary>
    void Draw(DrawingContext context, Rect view, bool labels)
    {
        var small = _fontSize - 1;
        var focus = _hover ?? (SelectedId is { } sid && _layout.Placed.TryGetValue(sid, out var sp) ? sp : null);
        foreach (var lane in _layout.Lanes)
        {
            if (!view.Intersects(lane.Box)) continue;
            var n = lane.Header.Item;
            var selected = n.Id == SelectedId;
            context.DrawRectangle(_laneFill, selected ? _selectPen : _lanePen, lane.Box, 10, 10);
            if (lane.Header == _hover) context.DrawRectangle(_hoverFill, null, lane.Header.Box.Deflate(2), 8, 8);
            DrawChevron(context, lane);
            var (color, _) = Kind(PveTopoKind.Node, null);
            var icon = Icon(PveTopoKind.Node, null, color);
            context.DrawImage(icon, new Rect(lane.Toggle.Right + 6, lane.Header.Box.Center.Y - icon.Size.Height / 2, icon.Size.Width, icon.Size.Height));
            var title = lane.Title ??= Text(n.Label, _text!, 260, _strong, _fontSize + 2);
            var x = lane.Toggle.Right + 30;
            context.DrawText(title, new Point(x, lane.Header.Box.Center.Y - title.Height / 2));
            context.DrawEllipse(n.Up ? _up : _down, null, new Point(x + title.Width + 10, lane.Header.Box.Center.Y), 4, 4);
            var sub = lane.Sub ??= Text(n.Detail ?? "", n.Pending ? _caution! : _secondary!, 520, _typeface, small);
            context.DrawText(sub, new Point(x + title.Width + 22, lane.Header.Box.Center.Y - sub.Height / 2));
        }

        foreach (var e in _layout.Edges)
        {
            if (!view.Intersects(e.Box)) continue;
            var lit = focus is not null && (e.From == focus || e.To == focus);
            context.DrawGeometry(null, lit ? _edgeLit : e.Link.Down ? _edgeDown : _edge, e.Curve);
            if (!labels || e.Link.Label is not { Length: > 0 } text) continue;
            var label = e.Label ??= Text(text, _secondary!, 140, _typeface, small);
            var pill = new Rect(e.Mid.X - label.Width / 2 - 6, e.Mid.Y - label.Height / 2 - 2, label.Width + 12, label.Height + 4);
            context.DrawRectangle(_pillFill, lit ? _hoverPen : _cardPen, pill, pill.Height / 2, pill.Height / 2);
            context.DrawText(label, new Point(pill.X + 6, pill.Y + 2));
        }

        var matches = Matches;
        foreach (var p in _layout.Items.Values)
        {
            if (p.Item.Kind == PveTopoKind.Node || !view.Intersects(p.Box)) continue;
            var dim = matches is not null && !matches.Contains(p.Item.Id) || !p.Item.Up;
            if (!dim) DrawItem(context, p, labels);
            else
                using (context.PushOpacity(matches is not null && !matches.Contains(p.Item.Id) ? Dimmed : 0.6))
                    DrawItem(context, p, labels);
        }
    }

    void DrawChevron(DrawingContext context, PveTopoLane lane)
    {
        var t = lane.Toggle;
        var c = t.Center;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            if (lane.Collapsed)
            {
                g.BeginFigure(new Point(c.X - 3, c.Y - 5), false);
                g.LineTo(new Point(c.X + 3, c.Y));
                g.LineTo(new Point(c.X - 3, c.Y + 5));
            }
            else
            {
                g.BeginFigure(new Point(c.X - 5, c.Y - 3), false);
                g.LineTo(new Point(c.X, c.Y + 3));
                g.LineTo(new Point(c.X + 5, c.Y - 3));
            }
            g.EndFigure(false);
        }
        context.DrawGeometry(null, _chevronPen, geometry);
    }

    /// <summary>A card: tinted fill, the kind's stripe and icon, name and detail, a status dot, a pending mark.</summary>
    void DrawItem(DrawingContext context, PveTopoPlacement p, bool labels)
    {
        var item = p.Item;
        var b = p.Box;
        var selected = item.Id == SelectedId;
        var hovered = p == _hover;
        var (color, tint) = Kind(item.Kind, item.GuestType);
        if (selected) context.DrawRectangle(_halo, null, b.Inflate(5), 11, 11);
        context.DrawRectangle(_cardFill, null, b, 8, 8);
        context.DrawRectangle(hovered ? _hoverFill : tint, selected ? _selectPen : hovered ? _hoverPen : _cardPen, b, 8, 8);
        context.DrawRectangle(color, null, new Rect(b.X, b.Y + 6, 3, b.Height - 12), 1.5, 1.5);
        var icon = Icon(item.Kind, item.GuestType, color);
        context.DrawImage(icon, new Rect(b.X + 10, b.Center.Y - icon.Size.Height / 2, icon.Size.Width, icon.Size.Height));
        context.DrawEllipse(item.Up ? _up : _down, null, new Point(b.Right - 10, b.Y + 10), 3.5, 3.5);
        if (item.Pending) context.DrawEllipse(_caution, null, new Point(b.Right - 20, b.Y + 10), 3.5, 3.5);
        if (!labels) return;
        var textX = b.X + 34;
        var width = b.Width - 34 - 24;
        var label = p.Label ??= Text(item.Label, _text!, width, _strong, _fontSize);
        var sub = item.Detail is { Length: > 0 } detail ? p.Sub ??= Text(detail, _secondary!, width + 14, _mono, _fontSize - 1) : null;
        var top = b.Center.Y - (label.Height + (sub?.Height ?? 0)) / 2;
        context.DrawText(label, new Point(textX, top));
        if (sub is not null) context.DrawText(sub, new Point(textX, top + label.Height));
    }

    /// <summary>The whole map as PNG bytes (at most 4096 px on its longer side), on the theme's background (UI thread).</summary>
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
