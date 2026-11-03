using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using PostFree.Core.Erd;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The diagram canvas: tables, crow's foot relationships, notes and areas, drawn (no control per table). Only what is in view is
/// drawn, found through the scene's grid; shaped text is cached on each table node and edge, brushes and pens per theme, so a
/// frame of pan or zoom allocates almost nothing. Level of detail: below <see cref="ColumnsZoom"/> the column rows go, below
/// <see cref="NamesZoom"/> only tinted boxes remain. A minimap sits in the corner.
/// Mouse: drag a table (or the selection) to move it; drag on empty space for a marquee (Shift/Ctrl add); middle-drag, Space+drag
/// or the wheel to pan; Ctrl+wheel to zoom at the pointer; drag the dot at a column's right end onto another table's column to
/// draw a foreign key; double-click a table to edit it, empty space for a new table, a note or area title to edit its text.
/// </summary>
public sealed class ErdCanvas : Control
{
    public static readonly StyledProperty<ErdTabViewModel?> ViewModelProperty = AvaloniaProperty.Register<ErdCanvas, ErdTabViewModel?>(nameof(ViewModel));
    public static readonly StyledProperty<bool> ShowMinimapProperty = AvaloniaProperty.Register<ErdCanvas, bool>(nameof(ShowMinimap), true);

    public const double MinZoom = 0.04, MaxZoom = 2.5, ColumnsZoom = 0.6, NamesZoom = 0.25, ZoomStep = 1.15;
    const double MiniWidth = 200, MiniHeight = 140, Handle = 5;

    double _zoom = 1;
    Vector _pan;
    ErdScene? _scene;

    enum Drag { None, Pan, Marquee, Move, Connect, MoveItem, ResizeItem, Minimap }
    Drag _drag;
    bool _pressed, _dragging, _space;
    Point _pressAt;
    Point _pressWorld;
    Vector _panAtPress;
    Point _pointerWorld;
    readonly List<(string Key, double X, double Y)> _moveBefore = [];
    readonly List<(ErdNode Node, double X, double Y)> _moveStart = [];
    readonly List<(object Item, int X, int Y)> _itemStart = [];
    (List<ErdNote>, List<ErdArea>)? _itemsBefore;
    object? _resizing;
    (int W, int H) _resizeStart;
    ErdNode? _connectFrom;
    ErdColumn? _connectColumn;

    ErdNode? _hoverNode;
    ErdColumn? _hoverColumn;
    ErdEdge? _hoverEdge;
    ErdEdge? _selectedEdge;
    readonly List<ErdNode> _visible = [];
    readonly List<ErdEdge> _visibleEdges = [];
    readonly List<(ErdPoint A, ErdPoint B)> _marks = [];
    readonly List<(ErdPoint Center, double Radius)> _circles = [];

    // Theme resources, looked up once per theme.
    bool _themed;
    IBrush _text = Brushes.Black, _secondary = Brushes.Gray, _box = Brushes.White, _canvas = Brushes.White, _accent = Brushes.DodgerBlue, _hoverRow = Brushes.LightGray,
        _accentTint = Brushes.LightBlue, _noteFill = Brushes.LightYellow, _gridBrush = Brushes.LightGray, _miniFill = Brushes.WhiteSmoke, _marquee = Brushes.LightBlue, _caution = Brushes.Orange;
    IPen _boxPen = new Pen(Brushes.Gray), _edgePen = new Pen(Brushes.Gray), _edgeHot = new Pen(Brushes.Blue), _selectPen = new Pen(Brushes.Blue), _gridPen = new Pen(Brushes.LightGray),
        _miniView = new Pen(Brushes.Blue), _marqueePen = new Pen(Brushes.Blue), _connectPen = new Pen(Brushes.Blue);
    (IBrush Solid, IBrush Tint, IBrush Strong, IPen Pen)[] _schemaStyles = [];
    readonly Dictionary<string, (IBrush Solid, IBrush Tint, IBrush Strong, IPen Pen)> _paletteStyles = [];
    (IBrush Solid, IBrush Tint, IBrush Strong, IPen Pen) _neutral;
    Typeface _typeface, _strong, _mono, _italic;
    double _fontSize = 12;
    SymbolImage? _keyIcon, _linkIcon;
    StreamGeometry? _miniGeometry;
    ErdScene? _miniScene;

    /// <summary>Palette names → theme brushes; schemas cycle through the same list.</summary>
    public static readonly string[] PaletteBrushes = ["MethodPutBrush", "MethodGetBrush", "MethodPostBrush", "MethodGqlBrush", "MethodWsBrush", "MethodPatchBrush", "MethodDeleteBrush", "MethodOtherBrush"];

    public ErdCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
        ActualThemeVariantChanged += (_, _) => ResetTheme();
        DoubleTapped += OnDoubleTapped;
        ContextRequested += OnContextRequested;
    }

    public ErdTabViewModel? ViewModel { get => GetValue(ViewModelProperty); set => SetValue(ViewModelProperty, value); }
    public bool ShowMinimap { get => GetValue(ShowMinimapProperty); set => SetValue(ShowMinimapProperty, value); }

    internal double Zoom => _zoom;
    internal Vector Pan => _pan;
    /// <summary>Time to record the last frame's drawing, and how many frames were drawn (tests, --perf).</summary>
    internal double LastRenderMs { get; private set; }
    internal int RenderCount { get; private set; }

    /// <summary>A note's text or an area's title is to be edited in place (the view shows a text box over it).</summary>
    public event Action<object, Rect>? EditTextRequested;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ViewModelProperty)
        {
            if (change.OldValue is ErdTabViewModel old)
            {
                old.PropertyChanged -= OnVmChanged;
                old.Changed -= Redraw;
                old.RevealRequested -= Reveal;
            }
            if (change.NewValue is ErdTabViewModel vm)
            {
                vm.PropertyChanged += OnVmChanged;
                vm.Changed += Redraw;
                vm.RevealRequested += Reveal;
            }
            SetScene(ViewModel?.Scene);
        }
        else if (change.Property == BoundsProperty && ViewModel is { PendingFit: true }) Fit();
        else if (change.Property == ShowMinimapProperty) InvalidateVisual();
    }

    void Redraw()
    {
        _miniGeometry = null; // boxes may have moved
        InvalidateVisual();
    }

    void OnVmChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ErdTabViewModel.Scene)) SetScene(ViewModel?.Scene);
    }

    void SetScene(ErdScene? scene)
    {
        _scene = scene;
        (_hoverNode, _hoverEdge, _hoverColumn, _selectedEdge) = (null, null, null, null);
        if (ViewModel is { PendingFit: true } && scene is { Nodes.Count: > 0 } && Bounds.Width > 0) Fit();
        InvalidateVisual();
    }

    // ---- View ----

    /// <summary>The whole diagram in view (not closer than 1:1).</summary>
    public void Fit()
    {
        if (ViewModel is { } vm) vm.PendingFit = false;
        var extent = Extent();
        if (Bounds.Width <= 0 || extent.Width <= 0)
        {
            if (ViewModel is { } v && _scene is null) v.PendingFit = true;
            InvalidateVisual();
            return;
        }
        _zoom = Math.Clamp(Math.Min((Bounds.Width - 48) / extent.Width, (Bounds.Height - 48) / extent.Height), MinZoom, 1);
        _pan = new Vector(Bounds.Width / 2 - (extent.X + extent.Width / 2) * _zoom, Bounds.Height / 2 - (extent.Y + extent.Height / 2) * _zoom);
        InvalidateVisual();
    }

    ErdRect Extent()
    {
        var e = _scene?.Extent ?? default;
        if (ViewModel is { } vm)
        {
            foreach (var a in vm.Areas) e = e.Union(new ErdRect(a.X, a.Y, a.Width, a.Height));
            foreach (var n in vm.Notes) e = e.Union(new ErdRect(n.X, n.Y, n.Width, n.Height));
        }
        return e;
    }

    public void ZoomBy(double factor, Point? at = null)
    {
        var pivot = at ?? new Point(Bounds.Width / 2, Bounds.Height / 2);
        var world = ToWorld(pivot);
        _zoom = Math.Clamp(_zoom * factor, MinZoom, MaxZoom);
        _pan = new Vector(pivot.X - world.X * _zoom, pivot.Y - world.Y * _zoom);
        // While the zoom changes, column rows are left out: every new scale re-rasterizes all their glyphs. They come back once
        // the wheel rests.
        _zooming = true;
        _zoomRest ??= new Avalonia.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(150), Avalonia.Threading.DispatcherPriority.Background, (_, _) =>
        {
            _zoomRest!.Stop();
            _zooming = false;
            InvalidateVisual();
        });
        _zoomRest.Stop();
        _zoomRest.Start();
        InvalidateVisual();
    }

    bool _zooming;
    Avalonia.Threading.DispatcherTimer? _zoomRest;

    /// <summary>The zoom has been still long enough for full detail (tests).</summary>
    internal bool IsZooming => _zooming;

    /// <summary>Centres a table (readable: at least the zoom where columns show).</summary>
    public void Reveal(ErdNode node)
    {
        if (Bounds.Width <= 0) return;
        if (_zoom < ColumnsZoom) _zoom = 0.9;
        _pan = new Vector(Bounds.Width / 2 - (node.X + node.Width / 2) * _zoom, Bounds.Height / 2 - (node.Y + node.Height / 2) * _zoom);
        InvalidateVisual();
    }

    /// <summary>Pans by a view distance (tests, keyboard).</summary>
    public void PanBy(double dx, double dy)
    {
        _pan += new Vector(dx, dy);
        InvalidateVisual();
    }

    Point ToWorld(Point view) => new((view.X - _pan.X) / _zoom, (view.Y - _pan.Y) / _zoom);
    Point ToView(double x, double y) => new(x * _zoom + _pan.X, y * _zoom + _pan.Y);

    Rect MiniRect => new(Bounds.Width - MiniWidth - 12, Bounds.Height - MiniHeight - 12, MiniWidth, MiniHeight);
    bool MinimapShown => ShowMinimap && _scene is { Nodes.Count: > 0 } && Bounds.Width > MiniWidth * 2.5 && Bounds.Height > MiniHeight * 2;

    (double Scale, double X, double Y) MiniTransform()
    {
        var e = Extent().Inflate(40);
        var r = MiniRect;
        var scale = Math.Min(r.Width / Math.Max(1, e.Width), r.Height / Math.Max(1, e.Height));
        return (scale, r.X + (r.Width - e.Width * scale) / 2 - e.X * scale, r.Y + (r.Height - e.Height * scale) / 2 - e.Y * scale);
    }

    void CenterFromMinimap(Point view)
    {
        var (scale, ox, oy) = MiniTransform();
        var world = new Point((view.X - ox) / scale, (view.Y - oy) / scale);
        _pan = new Vector(Bounds.Width / 2 - world.X * _zoom, Bounds.Height / 2 - world.Y * _zoom);
        InvalidateVisual();
    }

    // ---- Hit testing ----

    enum HitKind { None, Node, Handle, Edge, Note, NoteCorner, Area, AreaCorner }

    (HitKind Kind, ErdNode? Node, ErdColumn? Column, ErdEdge? Edge, object? Item) Hit(Point world)
    {
        var vm = ViewModel;
        var corner = 12 / Math.Max(_zoom, 0.25);
        if (vm is not null)
            for (var i = vm.Notes.Count - 1; i >= 0; i--)
            {
                var n = vm.Notes[i];
                if (!new Rect(n.X, n.Y, n.Width, n.Height).Contains(world)) continue;
                return (world.X > n.X + n.Width - corner && world.Y > n.Y + n.Height - corner ? HitKind.NoteCorner : HitKind.Note, null, null, null, n);
            }
        if (_scene?.HitNode(world.X, world.Y) is { } node)
        {
            var column = _zoom >= ColumnsZoom ? node.ColumnAt(world.Y) : null;
            var handle = column is not null && vm?.CanEdit == true && !node.Table.IsView && Math.Abs(world.X - (node.X + node.Width - 9)) <= Handle + 2 / _zoom;
            return (handle ? HitKind.Handle : HitKind.Node, node, column, null, null);
        }
        if (_scene?.HitEdge(world.X, world.Y, 5 / _zoom) is { } edge) return (HitKind.Edge, null, null, edge, null);
        if (vm is not null)
            for (var i = vm.Areas.Count - 1; i >= 0; i--)
            {
                var a = vm.Areas[i];
                var r = new Rect(a.X, a.Y, a.Width, a.Height);
                if (!r.Contains(world)) continue;
                if (world.X > a.X + a.Width - corner && world.Y > a.Y + a.Height - corner) return (HitKind.AreaCorner, null, null, null, a);
                if (world.Y < a.Y + 34) return (HitKind.Area, null, null, null, a);
            }
        return (HitKind.None, null, null, null, null);
    }

    // ---- Input ----

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var point = e.GetCurrentPoint(this);
        var at = e.GetPosition(this);
        (_pressAt, _pressWorld, _panAtPress, _pressed, _dragging) = (at, ToWorld(at), _pan, true, false);
        _drag = Drag.None;
        if (point.Properties.IsMiddleButtonPressed || point.Properties.IsLeftButtonPressed && _space)
        {
            _drag = Drag.Pan;
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }
        if (!point.Properties.IsLeftButtonPressed || ViewModel is not { } vm) { _pressed = false; return; }
        e.Pointer.Capture(this);
        e.Handled = true;
        if (MinimapShown && MiniRect.Contains(at))
        {
            _drag = Drag.Minimap;
            CenterFromMinimap(at);
            return;
        }
        var add = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        var toggle = (e.KeyModifiers & ShortcutKeys.CommandModifier) != 0;
        var hit = Hit(_pressWorld);
        _selectedEdge = hit.Kind == HitKind.Edge ? hit.Edge : null;
        switch (hit.Kind)
        {
            case HitKind.Handle:
                (_drag, _connectFrom, _connectColumn, _pointerWorld) = (Drag.Connect, hit.Node, hit.Column, _pressWorld);
                break;
            case HitKind.Node:
                if (toggle) vm.Select([hit.Node!], toggle: true);
                else if (!vm.IsSelected(hit.Node!)) vm.Select([hit.Node!], add: add);
                if (vm.IsSelected(hit.Node!)) StartMove(vm);
                break;
            case HitKind.Note or HitKind.Area:
                var id = hit.Item is ErdNote note ? note.Id : ((ErdArea)hit.Item!).Id;
                if (toggle) vm.Select([], [id], toggle: true);
                else if (!vm.IsSelected(id)) vm.Select([], [id], add: add);
                if (vm.IsSelected(id)) StartMove(vm);
                break;
            case HitKind.NoteCorner or HitKind.AreaCorner:
                _drag = Drag.ResizeItem;
                _resizing = hit.Item;
                _itemsBefore = vm.SnapshotItems();
                _resizeStart = hit.Item is ErdNote n ? (n.Width, n.Height) : (((ErdArea)hit.Item!).Width, ((ErdArea)hit.Item!).Height);
                break;
            case HitKind.Edge:
                InvalidateVisual();
                break;
            default:
                if (!add && !toggle) vm.ClearSelection();
                _drag = Drag.Marquee;
                break;
        }
    }

    void StartMove(ErdTabViewModel vm)
    {
        if (!vm.CanEdit && vm.SelectedNodes.Any()) { _drag = Drag.None; return; }
        _drag = Drag.Move;
        _moveBefore.Clear();
        _moveStart.Clear();
        _itemStart.Clear();
        foreach (var n in vm.SelectedNodes)
        {
            _moveBefore.Add((n.Key, n.X, n.Y));
            _moveStart.Add((n, n.X, n.Y));
        }
        foreach (var note in vm.Notes.Where(n => vm.IsSelected(n.Id))) _itemStart.Add((note, note.X, note.Y));
        foreach (var area in vm.Areas.Where(a => vm.IsSelected(a.Id)))
        {
            _itemStart.Add((area, area.X, area.Y));
            // An area carries the tables inside it.
            if (_scene is { } s)
                foreach (var n in s.Nodes)
                    if (!n.Hidden && !vm.IsSelected(n) && n.X >= area.X && n.Y >= area.Y && n.X + n.Width <= area.X + area.Width && n.Y + n.Height <= area.Y + area.Height)
                    {
                        _moveBefore.Add((n.Key, n.X, n.Y));
                        _moveStart.Add((n, n.X, n.Y));
                    }
        }
        _itemsBefore = _itemStart.Count > 0 ? vm.SnapshotItems() : null;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var at = e.GetPosition(this);
        var world = ToWorld(at);
        if (_pressed)
        {
            if (!_dragging && Math.Abs(at.X - _pressAt.X) + Math.Abs(at.Y - _pressAt.Y) < 4) return;
            _dragging = true;
            var dx = world.X - _pressWorld.X;
            var dy = world.Y - _pressWorld.Y;
            switch (_drag)
            {
                case Drag.Pan:
                    _pan = _panAtPress + (at - _pressAt);
                    break;
                case Drag.Minimap:
                    CenterFromMinimap(at);
                    break;
                case Drag.Move:
                    foreach (var (n, x, y) in _moveStart) (n.X, n.Y) = (x + dx, y + dy);
                    foreach (var (item, x, y) in _itemStart)
                        if (item is ErdNote note) (note.X, note.Y) = (x + (int)dx, y + (int)dy);
                        else if (item is ErdArea area) (area.X, area.Y) = (x + (int)dx, y + (int)dy);
                    if (_moveStart.Count > 0) _scene?.RerouteAround([.. _moveStart.Select(m => m.Node)]);
                    break;
                case Drag.ResizeItem:
                    var w = (int)Math.Max(80, _resizeStart.W + dx);
                    var h = (int)Math.Max(48, _resizeStart.H + dy);
                    if (_resizing is ErdNote rn) (rn.Width, rn.Height) = (w, h);
                    else if (_resizing is ErdArea ra) (ra.Width, ra.Height) = (w, h);
                    break;
                case Drag.Connect or Drag.Marquee:
                    _pointerWorld = world;
                    break;
            }
            InvalidateVisual();
            return;
        }
        Hover(world);
    }

    void Hover(Point world)
    {
        var hit = Hit(world);
        var node = hit.Node;
        var column = hit.Column;
        var edge = hit.Edge;
        if (node == _hoverNode && column == _hoverColumn && edge == _hoverEdge) return;
        (_hoverNode, _hoverColumn, _hoverEdge) = (node, column, edge);
        Cursor = hit.Kind switch
        {
            HitKind.Handle => CursorOf(StandardCursorType.Cross),
            HitKind.NoteCorner or HitKind.AreaCorner => CursorOf(StandardCursorType.BottomRightCorner),
            HitKind.Node or HitKind.Note or HitKind.Area => CursorOf(StandardCursorType.SizeAll),
            HitKind.Edge => CursorOf(StandardCursorType.Hand),
            _ => null,
        };
        ToolTip.SetTip(this, edge is not null ? EdgeTip(edge) : column is not null && node is not null ? ColumnTip(node, column) : null);
        ToolTip.SetIsOpen(this, edge is not null || column is not null);
        InvalidateVisual();
    }

    readonly Dictionary<StandardCursorType, Cursor> _cursors = [];

    Cursor CursorOf(StandardCursorType type) => _cursors.TryGetValue(type, out var c) ? c : _cursors[type] = new Cursor(type);

    static string EdgeTip(ErdEdge e) =>
        $"{e.From.Table.Name} ({string.Join(", ", e.ForeignKey.Columns)}) → {e.To.Table.Name} ({string.Join(", ", e.ForeignKey.RefColumns)})"
        + $"\n{(e.OneToOne ? "one to one" : "many to one")}{(e.Optional ? ", optional" : "")}"
        + (e.ForeignKey.OnDelete != ErdFkAction.NoAction ? $"\nON DELETE {Action(e.ForeignKey.OnDelete)}" : "")
        + (e.ForeignKey.OnUpdate != ErdFkAction.NoAction ? $"\nON UPDATE {Action(e.ForeignKey.OnUpdate)}" : "");

    static string ColumnTip(ErdNode n, ErdColumn c) =>
        $"{c.Name}  {c.Type}{(c.PrimaryKey ? "  primary key" : "")}{(c.Unique ? "  unique" : "")}{(c.Nullable ? "  null" : "  not null")}"
        + (c.Default is { } d ? $"\ndefault {d}" : "") + (c.Comment is { } m ? $"\n{m}" : "")
        + (n.Table.ForeignKeys.Find(f => f.Columns.Contains(c.Name)) is { } fk ? $"\n→ {fk.RefKey} ({string.Join(", ", fk.RefColumns)})" : "");

    internal static string Action(ErdFkAction a) => a switch
    {
        ErdFkAction.SetNull => "SET NULL",
        ErdFkAction.SetDefault => "SET DEFAULT",
        ErdFkAction.NoAction => "NO ACTION",
        _ => a.ToString().ToUpperInvariant(),
    };

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_pressed) return;
        e.Pointer.Capture(null);
        _pressed = false;
        var vm = ViewModel;
        var drag = _drag;
        _drag = Drag.None;
        if (vm is null) return;
        var world = ToWorld(e.GetPosition(this));
        switch (drag)
        {
            case Drag.Move when _dragging:
                vm.CommitMove([.. _moveBefore], _itemsBefore);
                break;
            case Drag.Move when (e.KeyModifiers & (KeyModifiers.Shift | ShortcutKeys.CommandModifier)) == 0:
                // A click (no drag) on one of several selected tables selects just it.
                var hit = Hit(world);
                if (hit.Node is { } node) vm.Select([node]);
                else if (hit.Item is ErdNote n) vm.Select([], [n.Id]);
                else if (hit.Item is ErdArea a) vm.Select([], [a.Id]);
                break;
            case Drag.ResizeItem when _dragging && _itemsBefore is { } before:
                vm.CommitItems("resize", before);
                break;
            case Drag.Marquee when _dragging:
                var r = ErdRect.FromCorners(_pressWorld.X, _pressWorld.Y, world.X, world.Y);
                var nodes = _scene?.NodesIn(r, []) ?? [];
                var items = vm.Notes.Where(n => r.Intersects(new ErdRect(n.X, n.Y, n.Width, n.Height))).Select(n => n.Id)
                    .Concat(vm.Areas.Where(a => r.X <= a.X && r.Y <= a.Y && r.Right >= a.X + a.Width && r.Bottom >= a.Y + a.Height).Select(a => a.Id));
                vm.Select(nodes, items, add: true);
                break;
            case Drag.Connect when _connectFrom is { } from && _connectColumn is { } column:
                var target = Hit(world);
                if (target.Node is { } to && ViewModel?.Connect(from.Key, column.Name, to.Key, target.Column?.Name) is { } error)
                    _ = Ui.AlertAsync("Relationship", error);
                break;
        }
        (_connectFrom, _connectColumn, _resizing, _itemsBefore, _dragging) = (null, null, null, null, false);
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoverNode is null && _hoverEdge is null) return;
        (_hoverNode, _hoverColumn, _hoverEdge) = (null, null, null);
        ToolTip.SetIsOpen(this, false);
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0) ZoomBy(Math.Pow(ZoomStep, e.Delta.Y), e.GetPosition(this));
        else PanBy((e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? e.Delta.Y : e.Delta.X) * 48, (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0 : e.Delta.Y) * 48);
        e.Handled = true;
    }

    void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        var world = ToWorld(e.GetPosition(this));
        var hit = Hit(world);
        switch (hit.Kind)
        {
            case HitKind.Note or HitKind.NoteCorner:
                var n = (ErdNote)hit.Item!;
                EditTextRequested?.Invoke(n, ViewRect(n.X, n.Y, n.Width, n.Height));
                break;
            case HitKind.Area:
                var a = (ErdArea)hit.Item!;
                EditTextRequested?.Invoke(a, ViewRect(a.X, a.Y, Math.Min(a.Width, 320), 30));
                break;
            case HitKind.Node or HitKind.Handle:
                vm.Select([hit.Node!]);
                break;
            case HitKind.None when vm.CanEdit:
                vm.AddTable(world.X, world.Y);
                break;
        }
        e.Handled = true;
    }

    Rect ViewRect(double x, double y, double w, double h)
    {
        var p = ToView(x, y);
        return new Rect(p.X, p.Y, Math.Max(120, w * _zoom), Math.Max(28, h * _zoom));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (ViewModel is not { } vm) return;
        var step = ErdMetrics.Grid * (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10 : 1);
        if (e.Key == Key.Space) _space = true;
        else if (ShortcutKeys.Matches(AppShortcuts.ErdUndo, e)) vm.Undo();
        else if (ShortcutKeys.Matches(AppShortcuts.ErdRedo, e) || e.Key == Key.Z && e.KeyModifiers == (ShortcutKeys.CommandModifier | KeyModifiers.Shift)) vm.Redo();
        else if (ShortcutKeys.Matches(AppShortcuts.ErdSelectAll, e)) vm.SelectAll();
        else if (ShortcutKeys.Matches(AppShortcuts.ErdCopyDdl, e)) _ = Ui.CopyTextAsync(vm.SelectionDdl());
        else if (ShortcutKeys.Matches(AppShortcuts.ErdFit, e)) Fit();
        else if (ShortcutKeys.Matches(AppShortcuts.ErdNewTable, e) && vm.CanEdit)
        {
            var c = ToWorld(new Point(Bounds.Width / 2, Bounds.Height / 2));
            vm.AddTable(c.X, c.Y);
        }
        else if (ShortcutKeys.Matches(AppShortcuts.ErdDelete, e))
        {
            if (_selectedEdge is { } edge && vm.CanEdit) vm.DeleteRelationship(edge);
            else if (vm.CanEdit || !vm.SelectedNodes.Any()) vm.DeleteSelection();
            _selectedEdge = null;
        }
        else if (e.Key is Key.OemPlus or Key.Add && e.KeyModifiers == KeyModifiers.None) ZoomBy(ZoomStep);
        else if (e.Key is Key.OemMinus or Key.Subtract && e.KeyModifiers == KeyModifiers.None) ZoomBy(1 / ZoomStep);
        else if (e.Key == Key.Escape) { vm.ClearSelection(); _selectedEdge = null; InvalidateVisual(); }
        else if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down && (e.KeyModifiers & ~KeyModifiers.Shift) == 0 && vm.HasSelection && vm.CanEdit)
            vm.Nudge(e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0, e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0);
        else return;
        e.Handled = true;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.Key == Key.Space) _space = false;
    }

    // ---- Context menu ----

    void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {

        if (ViewModel is not { } vm) return;
        var view = e.TryGetPosition(this, out var p) ? p : new Point(Bounds.Width / 2, Bounds.Height / 2);
        var world = ToWorld(view);
        var hit = Hit(world);
        var menu = new ContextMenu();
        MenuItem Item(string header, string icon, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = header, Icon = new SymbolIcon { Symbol = Enum.TryParse<Symbol>(icon, out var s) ? s : Symbol.Circle, FontSize = 16 }, IsEnabled = enabled };
            item.Click += (_, _) => action();
            return item;
        }
        void Sep() { if (menu.Items.Count > 0 && menu.Items[^1] is not Separator) menu.Items.Add(new Separator()); }
        var edit = vm.CanEdit;

        if (hit.Node is { } node)
        {
            if (!vm.IsSelected(node)) vm.Select([node]);
            var tables = vm.SelectedNodes.Count(n => !n.Table.IsView);
            menu.Items.Add(Item("Copy DDL", "Code", () => _ = Ui.CopyTextAsync(vm.SelectionDdl())));
            menu.Items.Add(Item(vm.SelectedNodes.All(n => n.Collapsed) ? "Show all columns" : "Collapse to keys", "ArrowMinimize", vm.ToggleCollapsed));
            menu.Items.Add(ColorMenu(vm));
            Sep();
            menu.Items.Add(Item("Add column", "AddSquare", () => vm.EditTable(node.Key, "add column", (_, t) =>
                t.Columns.Add(new ErdColumn { Name = ErdOps.UniqueColumnName(t, "column"), Type = ErdTypes.Default(vm.EngineKind) })), edit && !node.Table.IsView));
            if (vm.IsSqlite)
            {
                var uuid = new MenuItem { Header = "Uuid primary key", Icon = new SymbolIcon { Symbol = Symbol.Key, FontSize = 16 }, IsEnabled = edit && tables > 0 };
                uuid.Items.Add(Item("As TEXT (36 characters)", "TextT", () => vm.UuidKey("text")));
                uuid.Items.Add(Item("As BLOB (16 bytes)", "Code", () => vm.UuidKey("blob")));
                menu.Items.Add(uuid);
            }
            else menu.Items.Add(Item("Uuid primary key", "Key", () => vm.UuidKey(null), edit && tables > 0));
            if (vm.SelectedNodes.Count() > 1)
            {
                Sep();
                menu.Items.Add(AlignMenu(vm));
            }
            Sep();
            menu.Items.Add(Item(tables > 1 ? $"Delete {tables} tables" : "Delete table", "Delete", vm.DeleteSelection, edit && tables > 0));
        }
        else if (hit.Edge is { } edge)
        {
            _selectedEdge = edge;
            menu.Items.Add(ActionMenu("On delete", edge.ForeignKey.OnDelete, a => vm.SetRelationshipAction(edge, onDelete: true, a), edit));
            menu.Items.Add(ActionMenu("On update", edge.ForeignKey.OnUpdate, a => vm.SetRelationshipAction(edge, onDelete: false, a), edit));
            menu.Items.Add(Item($"Go to {edge.To.Table.Name}", "ArrowRight", () => vm.Reveal(edge.To.Key)));
            Sep();
            menu.Items.Add(Item("Delete relationship", "Delete", () => vm.DeleteRelationship(edge), edit));
        }
        else if (hit.Item is { } item)
        {
            var id = item is ErdNote n ? n.Id : ((ErdArea)item).Id;
            if (!vm.IsSelected(id)) vm.Select([], [id]);
            menu.Items.Add(Item(item is ErdNote ? "Edit text" : "Rename", "Edit", () =>
                EditTextRequested?.Invoke(item, item is ErdNote note ? ViewRect(note.X, note.Y, note.Width, note.Height) : ViewRect(((ErdArea)item).X, ((ErdArea)item).Y, 320, 30))));
            menu.Items.Add(ColorMenu(vm));
            Sep();
            menu.Items.Add(Item("Delete", "Delete", vm.DeleteSelection));
        }
        else
        {
            menu.Items.Add(Item("New table here", "TableAdd", () => vm.AddTable(world.X, world.Y), edit));
            menu.Items.Add(Item("Note here", "Note", () => vm.AddNote(world.X, world.Y)));
            menu.Items.Add(Item(vm.SelectedNodes.Any() ? "Area around the selection" : "Area here", "SelectObject", () => vm.AddArea(world.X, world.Y)));
            Sep();
            menu.Items.Add(Item("Fit", "ZoomFit", Fit));
            menu.Items.Add(Item("Auto layout", "Organization", vm.AutoLayout));
            menu.Items.Add(Item("Select all", "SelectAllOn", vm.SelectAll));
        }
        menu.Open(this);
        e.Handled = true;
    }

    MenuItem ColorMenu(ErdTabViewModel vm)
    {
        var menu = new MenuItem { Header = "Colour", Icon = new SymbolIcon { Symbol = Symbol.Color, FontSize = 16 } };
        var none = new MenuItem { Header = "Default" };
        none.Click += (_, _) => vm.SetColor(null);
        menu.Items.Add(none);
        for (var i = 0; i < ErdPalette.Names.Length; i++)
        {
            var name = ErdPalette.Names[i];
            var swatch = new Avalonia.Controls.Shapes.Rectangle { Width = 14, Height = 14, RadiusX = 3, RadiusY = 3 };
            swatch.Bind(Avalonia.Controls.Shapes.Shape.FillProperty, swatch.GetResourceObservable(PaletteBrushes[i]));
            var item = new MenuItem { Header = char.ToUpperInvariant(name[0]) + name[1..], Icon = swatch };
            item.Click += (_, _) => vm.SetColor(name);
            menu.Items.Add(item);
        }
        return menu;
    }

    static MenuItem AlignMenu(ErdTabViewModel vm)
    {
        var menu = new MenuItem { Header = "Align and distribute", Icon = new SymbolIcon { Symbol = Symbol.AlignLeft, FontSize = 16 } };
        foreach (var (header, edge) in new[] { ("Align left", "left"), ("Align centres", "center"), ("Align right", "right"), ("Align top", "top"), ("Align middles", "middle"), ("Align bottom", "bottom") })
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => vm.Align(edge);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        foreach (var (header, axis) in new[] { ("Distribute horizontally", "horizontal"), ("Distribute vertically", "vertical") })
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => vm.Distribute(axis);
            menu.Items.Add(item);
        }
        return menu;
    }

    static MenuItem ActionMenu(string header, ErdFkAction current, Action<ErdFkAction> set, bool enabled)
    {
        var menu = new MenuItem { Header = $"{header}: {Action(current)}", IsEnabled = enabled };
        foreach (var a in Enum.GetValues<ErdFkAction>())
        {
            var item = new MenuItem { Header = Action(a), ToggleType = MenuItemToggleType.Radio, IsChecked = a == current };
            item.Click += (_, _) => set(a);
            menu.Items.Add(item);
        }
        return menu;
    }

    // ---- Drawing ----

    void ResetTheme()
    {
        _themed = false;
        _paletteStyles.Clear();
        if (_scene is { } s)
        {
            foreach (var n in s.Nodes) n.Cache = null;
            foreach (var e in s.Edges) e.Cache = null;
        }
        InvalidateVisual();
    }

    IBrush Brush(string key, IBrush fallback) => this.TryFindResource(key, ActualThemeVariant, out var v) && v is IBrush b ? b : fallback;

    static Color ColorOf(IBrush brush) => brush is ISolidColorBrush s ? s.Color : Colors.Gray;

    (IBrush, IBrush, IBrush, IPen) Style(Color c) =>
        (new ImmutableSolidColorBrush(c), new ImmutableSolidColorBrush(c, 0.14), new ImmutableSolidColorBrush(c, 0.55), new ImmutablePen(new ImmutableSolidColorBrush(c, 0.7), 1.2));

    void EnsureTheme()
    {
        if (_themed) return;
        _themed = true;
        _text = Brush("TextFillColorPrimaryBrush", Brushes.Black);
        _secondary = Brush("TextFillColorSecondaryBrush", Brushes.Gray);
        _box = Brush("SolidBackgroundFillColorTertiaryBrush", Brushes.White);
        _canvas = Brush("SolidBackgroundFillColorBaseBrush", Brushes.White);
        _accent = Brush("AccentFillColorDefaultBrush", Brushes.DodgerBlue);
        _caution = Brush("SystemFillColorCautionBrush", Brushes.Orange);
        var accent = ColorOf(_accent);
        _accentTint = new ImmutableSolidColorBrush(accent, 0.16);
        _marquee = new ImmutableSolidColorBrush(accent, 0.08);
        _hoverRow = Brush("SubtleFillColorSecondaryBrush", Brushes.LightGray);
        _noteFill = new ImmutableSolidColorBrush(ColorOf(Brush("MethodPostBrush", Brushes.Orange)), 0.18);
        _miniFill = new ImmutableSolidColorBrush(ColorOf(Brush("SolidBackgroundFillColorSecondaryBrush", Brushes.WhiteSmoke)), 0.92);
        var stroke = ColorOf(Brush("ControlStrongStrokeColorDefaultBrush", Brushes.Gray));
        _gridBrush = new ImmutableSolidColorBrush(stroke, 0.07);
        _gridPen = new ImmutablePen(_gridBrush.ToImmutable(), 1);
        _boxPen = new ImmutablePen(Brush("ControlStrokeColorDefaultBrush", Brushes.Gray).ToImmutable(), 1);
        _edgePen = new ImmutablePen(new ImmutableSolidColorBrush(stroke, 0.75), 1.3);
        _edgeHot = new ImmutablePen(_accent.ToImmutable(), 2.2);
        _selectPen = new ImmutablePen(_accent.ToImmutable(), 2);
        _miniView = new ImmutablePen(_accent.ToImmutable(), 1.5);
        _marqueePen = new ImmutablePen(new ImmutableSolidColorBrush(accent, 0.8), 1, new ImmutableDashStyle([4, 3], 0));
        _connectPen = new ImmutablePen(_accent.ToImmutable(), 2, new ImmutableDashStyle([5, 3], 0));
        _schemaStyles = [.. PaletteBrushes.Take(PaletteBrushes.Length - 1).Select(k => Style(ColorOf(Brush(k, Brushes.Gray))))];
        _neutral = Style(stroke);
        var family = TextElement.GetFontFamily(this);
        _typeface = new Typeface(family);
        _strong = new Typeface(family, FontStyle.Normal, FontWeight.SemiBold);
        _italic = new Typeface(family, FontStyle.Italic, FontWeight.SemiBold);
        _mono = new Typeface(this.TryFindResource("MonoFont", ActualThemeVariant, out var mono) && mono is FontFamily m ? m : family);
        _fontSize = this.TryFindResource("CaptionTextBlockFontSize", ActualThemeVariant, out var size) && size is double d ? d : 12;
        _keyIcon = new SymbolImage { Symbol = Symbol.Key, FontSize = 12, Foreground = _caution, IconVariant = IconVariant.Filled };
        _linkIcon = new SymbolImage { Symbol = Symbol.Link, FontSize = 12, Foreground = _accent };
    }

    (IBrush Solid, IBrush Tint, IBrush Strong, IPen Pen) Tint(ErdNode n)
    {
        if (ViewModel?.ColorBySchema != false)
            return n.SchemaIndex >= 0 && _schemaStyles.Length > 0 ? _schemaStyles[n.SchemaIndex % _schemaStyles.Length] : _neutral;
        return PaletteStyle(n.Color);
    }

    (IBrush Solid, IBrush Tint, IBrush Strong, IPen Pen) PaletteStyle(string? color)
    {
        if (color is null) return _neutral;
        if (_paletteStyles.TryGetValue(color, out var style)) return style;
        var i = Array.IndexOf(ErdPalette.Names, color);
        return _paletteStyles[color] = i < 0 ? _neutral : Style(ColorOf(Brush(PaletteBrushes[i], Brushes.Gray)));
    }

    FormattedText Text(string text, IBrush brush, double maxWidth, Typeface typeface, double size)
    {
        _shaped++;
        return new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, brush)
        {
            MaxTextWidth = Math.Max(1, maxWidth),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
    }

    /// <summary>A table's shaped text, made the first time it is drawn at that level of detail.</summary>
    sealed class NodeText
    {
        public FormattedText? Name, Big, Schema;
        public FormattedText?[] Names = [], Types = [];
    }

    /// <summary>A relationship's drawn line, kept while its route is the same.</summary>
    sealed class EdgeGeometry(ErdPoint[] points, StreamGeometry geometry)
    {
        public readonly ErdPoint[] Points = points;
        public readonly StreamGeometry Geometry = geometry;
    }

    public override void Render(DrawingContext context)
    {
        var t0 = _frameStart = Perf.Now;
        (_shapeLater, _shaped) = (false, 0);
        EnsureTheme();
        context.FillRectangle(_canvas, new Rect(Bounds.Size));
        if (_scene is null || ViewModel is not { } vm) return;
        var view = new Rect(ToWorld(default), new Size(Bounds.Width / _zoom, Bounds.Height / _zoom));
        using (context.PushTransform(Matrix.CreateScale(_zoom, _zoom) * Matrix.CreateTranslation(_pan)))
        {
            DrawGrid(context, view);
            Draw(context, vm, _scene, view, _zoom, interactive: true);
            if (_drag == Drag.Marquee && _dragging)
                context.DrawRectangle(_marquee, _marqueePen, new Rect(Math.Min(_pressWorld.X, _pointerWorld.X), Math.Min(_pressWorld.Y, _pointerWorld.Y),
                    Math.Abs(_pointerWorld.X - _pressWorld.X), Math.Abs(_pointerWorld.Y - _pressWorld.Y)));
            if (_drag == Drag.Connect && _dragging && _connectFrom is { } from && _connectColumn is { } col)
                context.DrawLine(_connectPen, new Point(from.X + from.Width - 9, from.PortY(col.Name)), _pointerWorld);
        }
        if (MinimapShown) DrawMinimap(context, view);
        LastRenderMs = Stopwatch(t0);
        RenderCount++;
        if (_shapeLater) Avalonia.Threading.Dispatcher.UIThread.Post(InvalidateVisual, Avalonia.Threading.DispatcherPriority.Background);
        if (LastRenderMs > 16) Perf.Log($"erd frame ({_visible.Count} tables in view, zoom {_zoom:0.00})", LastRenderMs);
    }

    const double ShapeBudgetMs = 10;
    const int ShapeBudget = 120;
    long _frameStart;
    bool _shapeLater;
    int _shaped;

    /// <summary>
    /// This frame has shaped enough new text: zooming in on hundreds of tables spreads the shaping (and the rasterizing of new
    /// glyphs, which follows the amount of new text) over a few frames instead of one long one.
    /// </summary>
    bool OverBudget() => _shaped > ShapeBudget || System.Diagnostics.Stopwatch.GetElapsedTime(_frameStart).TotalMilliseconds > ShapeBudgetMs;

    static double Stopwatch(long t0) => System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

    void DrawGrid(DrawingContext context, Rect view)
    {
        if (_zoom < 0.3) return;
        const double step = 100;
        for (var x = Math.Floor(view.X / step) * step; x < view.Right; x += step) context.DrawLine(_gridPen, new Point(x, view.Y), new Point(x, view.Bottom));
        for (var y = Math.Floor(view.Y / step) * step; y < view.Bottom; y += step) context.DrawLine(_gridPen, new Point(view.X, y), new Point(view.Right, y));
    }

    /// <summary>The scene in world coordinates, culled to <paramref name="view"/> (the canvas, and the PNG export at full detail).</summary>
    void Draw(DrawingContext context, ErdTabViewModel vm, ErdScene scene, Rect view, double zoom, bool interactive)
    {
        var world = new ErdRect(view.X, view.Y, view.Width, view.Height);
        foreach (var a in vm.Areas)
        {
            var r = new Rect(a.X, a.Y, a.Width, a.Height);
            if (!r.Intersects(view)) continue;
            var style = PaletteStyle(a.Color ?? "blue");
            context.DrawRectangle(style.Tint, interactive && vm.IsSelected(a.Id) ? _selectPen : style.Pen, r, 10, 10);
            if (zoom >= NamesZoom)
                context.DrawText(Text(a.Title, style.Solid, Math.Max(1, a.Width - 24), _strong, _fontSize + 3), new Point(a.X + 12, a.Y + 8));
        }

        // Relationships under the tables; the hovered one, and those of selected tables, on top in the accent colour.
        scene.EdgesIn(world, _visibleEdges);
        var marks = zoom >= 0.3;
        foreach (var e in _visibleEdges)
        {
            var hot = interactive && (e == _hoverEdge || e == _selectedEdge || vm.IsSelected(e.From) || vm.IsSelected(e.To));
            if (!hot) DrawEdge(context, e, _edgePen, marks);
        }
        if (interactive)
            foreach (var e in _visibleEdges)
                if (e == _hoverEdge || e == _selectedEdge || vm.IsSelected(e.From) || vm.IsSelected(e.To)) DrawEdge(context, e, _edgeHot, marks);

        scene.NodesIn(world, _visible);
        foreach (var n in _visible) DrawNode(context, vm, n, zoom, interactive);

        foreach (var note in vm.Notes)
        {
            var r = new Rect(note.X, note.Y, note.Width, note.Height);
            if (!r.Intersects(view)) continue;
            var fill = note.Color is null ? _noteFill : PaletteStyle(note.Color).Tint;
            context.DrawRectangle(_box, null, r, 4, 4);
            context.DrawRectangle(fill, interactive && vm.IsSelected(note.Id) ? _selectPen : _boxPen, r, 4, 4);
            if (zoom < NamesZoom) continue;
            var text = new FormattedText(note.Text.Length > 0 ? note.Text : "Double-click to write", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, _typeface,
                _fontSize + 1, note.Text.Length > 0 ? _text : _secondary) { MaxTextWidth = Math.Max(1, note.Width - 20), MaxTextHeight = Math.Max(1, note.Height - 16), Trimming = TextTrimming.WordEllipsis };
            context.DrawText(text, new Point(note.X + 10, note.Y + 8));
        }
    }

    void DrawEdge(DrawingContext context, ErdEdge e, IPen pen, bool marks)
    {
        if (e.Points.Length < 2) return;
        if (e.Cache is not EdgeGeometry g || !ReferenceEquals(g.Points, e.Points))
        {
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(e.Points[0].X, e.Points[0].Y), false);
                for (var i = 1; i < e.Points.Length; i++) ctx.LineTo(new Point(e.Points[i].X, e.Points[i].Y));
                ctx.EndFigure(false);
            }
            e.Cache = g = new EdgeGeometry(e.Points, geometry);
        }
        context.DrawGeometry(null, pen, g.Geometry);
        if (!marks) return;
        ErdNotation.Marks(e, _marks, _circles);
        foreach (var (a, b) in _marks) context.DrawLine(pen, new Point(a.X, a.Y), new Point(b.X, b.Y));
        foreach (var (c, r) in _circles) context.DrawEllipse(_canvas, pen, new Point(c.X, c.Y), r, r);
    }

    void DrawNode(DrawingContext context, ErdTabViewModel vm, ErdNode n, double zoom, bool interactive)
    {
        var r = new Rect(n.X, n.Y, n.Width, n.Height);
        var style = Tint(n);
        var selected = interactive && vm.IsSelected(n);
        var cache = n.Cache as NodeText ?? (NodeText)(n.Cache = new NodeText());
        if (zoom < NamesZoom)
        {
            // Overview: a tinted box per table.
            context.DrawRectangle(style.Strong, selected ? _selectPen : null, r, 6, 6);
            return;
        }
        context.DrawRectangle(_box, selected ? _selectPen : _boxPen, r, 6, 6);
        var header = new Rect(n.X, n.Y, n.Width, ErdMetrics.Header);
        using (context.PushClip(new RoundedRect(r, 6)))
        {
            context.FillRectangle(style.Tint, header);
            context.FillRectangle(style.Solid, new Rect(n.X, n.Y, n.Width, 3));
        }
        if (interactive && (zoom < ColumnsZoom ? cache.Big : cache.Name) is null && OverBudget())
        {
            _shapeLater = true; // its text comes in a later frame
            return;
        }
        if (zoom < ColumnsZoom)
        {
            // Names only, large enough to read from afar.
            var big = cache.Big ??= Text(n.Table.Name, _text, n.Width - 16, _strong, 26);
            context.DrawText(big, new Point(n.X + (n.Width - big.Width) / 2, n.Y + Math.Max(4, (n.Height - big.Height) / 2)));
            return;
        }
        var name = cache.Name ??= Text(n.Table.Name, _text, n.Width - 60, n.Table.IsView ? _italic : _strong, _fontSize + 1);
        context.DrawText(name, new Point(n.X + 10, n.Y + (ErdMetrics.Header - name.Height) / 2 + 1));
        if (n.Table.IsView || (_scene?.Schemas.Count ?? 0) > 1)
        {
            var tag = cache.Schema ??= Text(n.Table.IsView ? "view" : n.Table.Schema, _secondary, 56, _typeface, _fontSize - 1);
            context.DrawText(tag, new Point(n.X + n.Width - 10 - tag.Width, n.Y + (ErdMetrics.Header - tag.Height) / 2 + 1));
        }

        if (cache.Names.Length != n.Rows.Count) (cache.Names, cache.Types) = (new FormattedText?[n.Rows.Count], new FormattedText?[n.Rows.Count]);
        // Shaping the rows of many tables at once (zooming in on a big diagram) is spread over frames: a table whose rows aren't
        // shaped yet waits for the next frame once this one has spent its budget.
        if (interactive && _zooming) return;
        if (interactive && n.Rows.Count > 0 && cache.Names[0] is null && OverBudget())
        {
            _shapeLater = true;
            return;
        }
        var highlight = interactive && _hoverEdge is { } he ? (he.From == n ? he.ForeignKey.Columns : he.To == n ? he.ForeignKey.RefColumns : null) : null;
        var fks = n.Table.ForeignKeys;
        for (var i = 0; i < n.Rows.Count; i++)
        {
            var c = n.Rows[i];
            var y = n.Y + ErdMetrics.Header + i * ErdMetrics.Row;
            var row = new Rect(n.X + 1, y, n.Width - 2, ErdMetrics.Row);
            if (highlight?.Contains(c.Name) == true) context.FillRectangle(_accentTint, row);
            else if (interactive && n == _hoverNode && c == _hoverColumn) context.FillRectangle(_hoverRow, row);
            var isFk = fks.Exists(f => f.Columns.Contains(c.Name));
            if (c.PrimaryKey && _keyIcon is { } key) context.DrawImage(key, new Rect(n.X + 8, y + 4, 12, 12));
            else if (isFk && _linkIcon is { } link) context.DrawImage(link, new Rect(n.X + 8, y + 4, 12, 12));
            var type = cache.Types[i] ??= Text(c.Type + (c.Nullable ? "?" : "") + (c.Unique ? " U" : ""), _secondary, n.Width * 0.45, _mono, _fontSize - 1);
            var label = cache.Names[i] ??= Text(c.Name, c.Nullable && !c.PrimaryKey ? _secondary : _text, n.Width - 50 - type.Width, c.PrimaryKey ? _strong : _typeface, _fontSize);
            context.DrawText(label, new Point(n.X + 26, y + (ErdMetrics.Row - label.Height) / 2));
            context.DrawText(type, new Point(n.X + n.Width - 20 - type.Width, y + (ErdMetrics.Row - type.Height) / 2));
            if (interactive && n == _hoverNode && c == _hoverColumn && vm.CanEdit && !n.Table.IsView)
                context.DrawEllipse(_accent, null, new Point(n.X + n.Width - 9, y + ErdMetrics.Row / 2), 3.5, 3.5);
        }
    }

    void DrawMinimap(DrawingContext context, Rect view)
    {
        var r = MiniRect;
        context.DrawRectangle(_miniFill, _boxPen, r, 6, 6);
        var (scale, ox, oy) = MiniTransform();
        // One geometry for every box, rebuilt only when the scene changes.
        if (_miniScene != _scene || _miniGeometry is null)
        {
            _miniScene = _scene;
            _miniGeometry = new StreamGeometry();
            using var ctx = _miniGeometry.Open();
            foreach (var n in _scene!.Nodes)
            {
                if (n.Hidden) continue;
                ctx.BeginFigure(new Point(n.X, n.Y), true);
                ctx.LineTo(new Point(n.X + n.Width, n.Y));
                ctx.LineTo(new Point(n.X + n.Width, n.Y + n.Height));
                ctx.LineTo(new Point(n.X, n.Y + n.Height));
                ctx.EndFigure(true);
            }
        }
        using (context.PushClip(r))
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(ox, oy)))
        {
            context.DrawGeometry(_neutral.Strong, null, _miniGeometry);
            context.DrawRectangle(null, new ImmutablePen(_accent.ToImmutable(), 1.5 / scale), view);
        }
    }

    /// <summary>
    /// The whole diagram as PNG bytes (at most 8192 px on its longer side), at full detail on the theme's background.
    /// </summary>
    // NOTE: renders on the UI thread (a RenderTargetBitmap needs it); a diagram of hundreds of tables takes a few hundred ms. Upgrade
    // path: render tiles across dispatcher frames.
    public byte[] RenderPng()
    {
        EnsureTheme();
        if (_scene is not { } scene || ViewModel is not { } vm) return [];
        var e = Extent().Inflate(24);
        var extent = new Rect(e.X, e.Y, e.Width, e.Height);
        var scale = Math.Min(2, 8192 / Math.Max(1, Math.Max(extent.Width, extent.Height)));
        var pixels = new PixelSize(Math.Max(1, (int)Math.Ceiling(extent.Width * scale)), Math.Max(1, (int)Math.Ceiling(extent.Height * scale)));
        using var bitmap = new RenderTargetBitmap(pixels, new Vector(96 * scale, 96 * scale));
        using (var context = bitmap.CreateDrawingContext())
        {
            context.FillRectangle(_canvas, new Rect(extent.Size));
            using (context.PushTransform(Matrix.CreateTranslation(-extent.X, -extent.Y)))
                Draw(context, vm, scene, extent, 1, interactive: false);
        }
        using var png = new MemoryStream();
        bitmap.Save(png, new PngBitmapEncoderOptions());
        return png.ToArray();
    }

    /// <summary>#rrggbb of <paramref name="a"/> over <paramref name="b"/> at opacity <paramref name="t"/>.</summary>
    static string Blend(Color a, Color b, double t)
    {
        byte Mix(byte x, byte y) => (byte)Math.Round(x * t + y * (1 - t));
        return $"#{Mix(a.R, b.R):x2}{Mix(a.G, b.G):x2}{Mix(a.B, b.B):x2}";
    }

    /// <summary>The theme's colours for the SVG export.</summary>
    public ErdSvgColors SvgColors()
    {
        EnsureTheme();
        static string Hex(IBrush b) => ColorOf(b) is var c ? $"#{c.R:x2}{c.G:x2}{c.B:x2}" : "#888888";
        var palette = ErdPalette.Names.Select((name, i) => (name, Hex(Brush(PaletteBrushes[i], Brushes.Gray)))).ToDictionary(p => p.name, p => p.Item2);
        return new ErdSvgColors(Hex(_canvas), Hex(_box), Hex(Brush("ControlStrokeColorDefaultBrush", Brushes.Gray)), Hex(_text), Hex(_secondary),
            Hex(Brush("ControlStrongStrokeColorDefaultBrush", Brushes.Gray)), Blend(ColorOf(Brush("MethodPostBrush", Brushes.Orange)), ColorOf(_box), 0.18), palette,
            [.. PaletteBrushes.Take(PaletteBrushes.Length - 1).Select(k => Hex(Brush(k, Brushes.Gray)))]);
    }
}
