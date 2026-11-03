using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using PostFree.Core.Infra;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Views of the infrastructure tabs (ViewMap maps <see cref="InfraTabViewModel"/> here).</summary>
public static class InfraViews
{
    public static Control? Create(object vm) => vm switch
    {
        InfraItemViewModel => new InfraItemView(),
        InfraRackViewModel => new InfraRackView(),
        InfraMapViewModel => new InfraMapView(),
        InfraIssuesViewModel => new InfraIssuesView(),
        InfraHomeViewModel => new InfraHomeView(),
        _ => null,
    };

    /// <summary>Opens the item's editor through the hosting tab.</summary>
    internal static void Open(Visual from, InfraItem item) =>
        (from.FindAncestorOfType<UserControl>()?.DataContext as InfraTabViewModel)?.OpenItem(item);

    internal static IBrush? Brush(this Control c, string key) => c.TryFindResource(key, c.ActualThemeVariant, out var v) ? v as IBrush : null;

    internal static FormattedText Text(this Control c, string text, double size, IBrush? brush, FontWeight weight = FontWeight.Normal) =>
        new(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(TextElement.GetFontFamily(c), FontStyle.Normal, weight), size, brush);
}

/// <summary>
/// One rack drawn by one control: unit numbers in a gutter (unit 1 at the bottom), a block per device spanning its height with its
/// name and kind; overlapping devices get the critical colours. Click a device to edit it, drag it to move it (to another rack too),
/// drop unracked hardware on a unit, double-click an empty unit to add a device there, right-click for the menu. Geometry comes from <see cref="RackGroup"/>.
/// </summary>
public sealed class InfraRackControl : Control
{
    public static readonly StyledProperty<RackGroup?> RackProperty = AvaloniaProperty.Register<InfraRackControl, RackGroup?>(nameof(Rack));

    static InfraRackControl()
    {
        AffectsMeasure<InfraRackControl>(RackProperty);
        AffectsRender<InfraRackControl>(RackProperty);
    }

    readonly Dictionary<RackDevice, (FormattedText Name, FormattedText Kind)> _texts = [];
    FormattedText?[] _units = [];
    double _unitsSize;

    public InfraRackControl()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
        ActualThemeVariantChanged += (_, _) => Clear();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => ShowGhost(null));
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    public RackGroup? Rack
    {
        get => GetValue(RackProperty);
        set => SetValue(RackProperty, value);
    }

    double FontSize => TextElement.GetFontSize(this);
    double UnitHeight => Math.Ceiling(FontSize * 1.5);
    double Gutter => Math.Ceiling(FontSize * 2.5);
    double BodyWidth => Math.Ceiling(FontSize * 18);

    void Clear()
    {
        _texts.Clear();
        _units = [];
        InvalidateVisual();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RackProperty) _texts.Clear();
    }

    protected override Size MeasureOverride(Size availableSize) =>
        Rack is { } rack ? new Size(Gutter + BodyWidth, rack.Units * UnitHeight + 1) : default;

    LayoutRect RectOf(RackGroup rack, RackDevice d) => rack.RectOf(d, Gutter + 2, BodyWidth - 4, UnitHeight);

    public override void Render(DrawingContext context)
    {
        if (Rack is not { } rack) return;
        var (unit, gutter, body) = (UnitHeight, Gutter, BodyWidth);
        var caption = this.TryFindResource("CaptionTextBlockFontSize", out var c) && c is double d ? d : FontSize - 2;
        var frame = new Rect(gutter, 0, body, rack.Units * unit);
        context.DrawRectangle(this.Brush("CardBackgroundFillColorDefaultBrush"), new Pen(this.Brush("CardStrokeColorDefaultBrush")), frame);

        var divider = new Pen(this.Brush("DividerStrokeColorDefaultBrush"));
        if (_units.Length != rack.Units || _unitsSize != caption) (_units, _unitsSize) = (new FormattedText?[rack.Units], caption);
        var tertiary = this.Brush("TextFillColorTertiaryBrush");
        for (var row = 0; row < rack.Units; row++)
        {
            var y = row * unit;
            if (row > 0) context.DrawLine(divider, new Point(gutter, y), new Point(gutter + body, y));
            var number = _units[row] ??= this.Text((rack.Units - row).ToString(System.Globalization.CultureInfo.InvariantCulture), caption, tertiary);
            context.DrawText(number, new Point(gutter - number.Width - 4, y + (unit - number.Height) / 2));
        }

        var (fill, stroke) = (this.Brush("ControlFillColorDefaultBrush"), new Pen(this.Brush("AccentFillColorDefaultBrush")));
        var (badFill, badStroke) = (this.Brush("SystemFillColorCriticalBackgroundBrush"), new Pen(this.Brush("SystemFillColorCriticalBrush"), 2));
        var (primary, secondary) = (this.Brush("TextFillColorPrimaryBrush"), this.Brush("TextFillColorSecondaryBrush"));
        foreach (var device in rack.Devices)
        {
            var r = RectOf(rack, device);
            var box = new Rect(r.X, r.Y + 1, r.Width, r.Height - 2);
            context.DrawRectangle(device.Overlaps ? badFill : fill, device.Overlaps ? badStroke : stroke, box, 3, 3);
            if (!_texts.TryGetValue(device, out var t))
                _texts[device] = t = (this.Text(device.Item.Name, FontSize, primary, FontWeight.SemiBold),
                    this.Text(device.Overlaps ? $"{device.Item.KindName} · overlaps" : device.Item.KindName, caption, secondary));
            using (context.PushClip(box.Deflate(4)))
            {
                var y = box.Y + (Math.Min(box.Height, unit) - t.Name.Height) / 2;
                context.DrawText(t.Name, new Point(box.X + 6, y));
                if (device.Height > 1) context.DrawText(t.Kind, new Point(box.X + 6, y + t.Name.Height));
                else context.DrawText(t.Kind, new Point(box.X + 12 + t.Name.Width, y + (t.Name.Height - t.Kind.Height) / 2));
            }
        }

        // Where a dragged device would land: accent when it fits, critical over another device or past the top.
        if (_ghost is { } g)
        {
            var top = rack.RowOf(g.Bottom + g.Height - 1) * unit;
            var at = new Rect(gutter + 2, top + 1, body - 4, g.Height * unit - 2);
            var pen = new Pen(this.Brush(g.Fits ? "AccentFillColorDefaultBrush" : "SystemFillColorCriticalBrush"), 2, new DashStyle([3, 2], 0));
            context.DrawRectangle(this.Brush(g.Fits ? "SubtleFillColorSecondaryBrush" : "SystemFillColorCriticalBackgroundBrush"), pen, at, 3, 3);
        }
    }

    // ---- Rack builder: drag a device to another unit or rack, drop unracked hardware, double-click an empty unit to add ----

    internal static readonly DataFormat<HardwareItem> HardwareFormat = DataFormat.CreateInProcessFormat<HardwareItem>("PostFree.RackHardware");

    /// <summary>Starts dragging <paramref name="item"/> into a rack (from a rack or the unracked list).</summary>
    internal static async Task DragAsync(PointerPressedEventArgs press, HardwareItem item)
    {
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(HardwareFormat, item));
        await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move);
    }

    InfraRackViewModel? ViewModel => this.FindAncestorOfType<UserControl>()?.DataContext as InfraRackViewModel;

    RackDevice? _pressed;
    PointerPressedEventArgs? _press;
    Point _pressAt;
    (int Bottom, int Height, bool Fits)? _ghost;

    RackDevice? DeviceAt(RackGroup rack, Point p)
    {
        for (var i = rack.Devices.Count - 1; i >= 0; i--)
            if (RectOf(rack, rack.Devices[i]).Contains(p.X, p.Y)) return rack.Devices[i];
        return null;
    }

    int UnitAt(RackGroup rack, Point p) => rack.UnitAt((int)Math.Floor(p.Y / UnitHeight));

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (Rack is not { } rack) return;
        var point = e.GetCurrentPoint(this);
        var device = DeviceAt(rack, point.Position);
        if (point.Properties.IsRightButtonPressed)
        {
            ShowMenu(rack, device, UnitAt(rack, point.Position));
            e.Handled = true;
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;
        if (device is null)
        {
            if (e.ClickCount == 2 && point.Position.X >= Gutter && ViewModel is { } vm) _ = vm.AddAt(rack, UnitAt(rack, point.Position));
            return;
        }
        (_pressed, _press, _pressAt) = (device, e, point.Position);
        e.Handled = true;
    }

    protected override async void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_pressed is not { } device || _press is not { } press) return;
        var delta = e.GetPosition(this) - _pressAt;
        if (Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
        (_pressed, _press) = (null, null);
        await DragAsync(press, device.Item);
        ShowGhost(null);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_pressed is { } device) InfraViews.Open(this, device.Item); // a click, not a drag
        (_pressed, _press) = (null, null);
    }

    void ShowMenu(RackGroup rack, RackDevice? device, int unit)
    {
        var menu = new ContextMenu();
        MenuItem Item(string header, Action run)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => run();
            return item;
        }
        if (device is not null)
        {
            menu.Items.Add(Item("Edit…", () => InfraViews.Open(this, device.Item)));
            menu.Items.Add(Item("Remove from rack", () => _ = ViewModel?.Unrack(device.Item)));
        }
        else menu.Items.Add(Item($"Add hardware at U{unit}", () => _ = ViewModel?.AddAt(rack, unit)));
        ContextMenu = menu;
        menu.Open(this);
    }

    /// <summary>Where a dragged item would land: its top at the unit under the pointer, pushed down to fit the rack.</summary>
    (HardwareItem Item, int Bottom)? DropAt(DragEventArgs e)
    {
        if (Rack is not { } rack || e.DataTransfer.TryGetValue(HardwareFormat) is not { } item) return null;
        var height = Math.Max(1, item.RackHeight ?? 1);
        return (item, Math.Clamp(UnitAt(rack, e.GetPosition(this)) - height + 1, 1, Math.Max(1, rack.Units - height + 1)));
    }

    void ShowGhost((int, int, bool)? ghost)
    {
        if (_ghost == ghost) return;
        _ghost = ghost;
        InvalidateVisual();
    }

    void OnDragOver(object? sender, DragEventArgs e)
    {
        var drop = DropAt(e);
        var fits = drop is { } d && Rack!.Fits(d.Item, d.Bottom);
        ShowGhost(drop is { } g ? (g.Bottom, Math.Max(1, g.Item.RackHeight ?? 1), fits) : null);
        e.DragEffects = fits ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    void OnDrop(object? sender, DragEventArgs e)
    {
        ShowGhost(null);
        if (DropAt(e) is { } d && Rack is { } rack && ViewModel is { } vm) vm.Place(d.Item, rack, d.Bottom);
        e.Handled = true;
    }
}

/// <summary>
/// The relationship map, drawn by one control: nodes (name and kind) in the columns of <see cref="MapLayout"/>, edges RunsOn
/// (solid), ConnectedTo (dashed) and DependsOn (dotted, arrowed). Drag pans, the wheel zooms around the pointer, a click opens the
/// node's item, hover highlights its edges. Only what is in view is drawn; node texts and pens are cached until the layout or theme changes.
/// </summary>
public sealed class InfraMapControl : Control
{
    public static readonly StyledProperty<MapLayout?> LayoutProperty = AvaloniaProperty.Register<InfraMapControl, MapLayout?>(nameof(Layout));

    const double MinZoom = 0.1, MaxZoom = 4, FitMargin = 24, Detour = 16, DragThreshold = 4, Arrow = 8;
    static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    Vector _pan;
    double _zoom = 1;
    Point? _press;
    Vector _panAtPress;
    bool _dragging, _fitPending = true;
    int _hover = -1;
    FormattedText?[] _names = [], _kinds = [];
    Style? _style;

    sealed record Style(IBrush? Fill, Pen Stroke, Pen Hover, IBrush? Primary, IBrush? Secondary, Pen[] Edges, Pen[] Highlighted);

    static InfraMapControl() => ClipToBoundsProperty.OverrideDefaultValue<InfraMapControl>(true);

    public InfraMapControl()
    {
        ActualThemeVariantChanged += (_, _) =>
        {
            _style = null;
            ClearTexts();
            InvalidateVisual();
        };
    }

    void ClearTexts()
    {
        var count = Layout?.Nodes.Count ?? 0;
        (_names, _kinds) = (new FormattedText?[count], new FormattedText?[count]);
    }

    public MapLayout? Layout
    {
        get => GetValue(LayoutProperty);
        set => SetValue(LayoutProperty, value);
    }

    /// <summary>Screen = <see cref="Pan"/> + layout point × <see cref="Zoom"/>.</summary>
    public double Zoom => _zoom;
    public Vector Pan => _pan;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != LayoutProperty) return;
        ClearTexts();
        _hover = -1;
        if (change.OldValue is not MapLayout { Nodes.Count: > 0 }) _fitPending = true; // first content: show all of it
        InvalidateVisual();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        if (_fitPending && size.Width > 0 && Layout is { Nodes.Count: > 0 }) Fit(size);
        return size;
    }

    /// <summary>Zooms and centres so the whole map is in view (never above 150 %).</summary>
    public void Fit() => Fit(Bounds.Size);

    void Fit(Size size)
    {
        if (Layout is not { Nodes.Count: > 0 } layout || size.Width <= 0 || size.Height <= 0) return;
        _fitPending = false;
        _zoom = Math.Clamp(Math.Min((size.Width - 2 * FitMargin) / Math.Max(1, layout.Width), (size.Height - 2 * FitMargin) / Math.Max(1, layout.Height)), MinZoom, 1.5);
        _pan = new Vector((size.Width - layout.Width * _zoom) / 2, (size.Height - layout.Height * _zoom) / 2);
        InvalidateVisual();
    }

    Style GetStyle()
    {
        if (_style is not null) return _style;
        var (line, accent) = (this.Brush("TextFillColorTertiaryBrush"), this.Brush("AccentFillColorDefaultBrush"));
        DashStyle? Dash(RelationKind k) => k switch
        {
            RelationKind.ConnectedTo => new DashStyle([4, 3], 0),
            RelationKind.DependsOn => new DashStyle([1, 2], 0),
            _ => null,
        };
        Pen[] Pens(IBrush? brush) => [.. Enum.GetValues<RelationKind>().Select(k => new Pen(brush, 1.5, Dash(k)))];
        return _style = new(this.Brush("CardBackgroundFillColorDefaultBrush"), new Pen(this.Brush("CardStrokeColorDefaultBrush")), new Pen(accent, 2),
            this.Brush("TextFillColorPrimaryBrush"), this.Brush("TextFillColorSecondaryBrush"), Pens(line), Pens(accent));
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.FillRectangle(Brushes.Transparent, bounds); // hit-testable everywhere (pan from empty space)
        if (Layout is not { Nodes.Count: > 0 } layout) return;
        var style = GetStyle();
        var view = new LayoutRect(-_pan.X / _zoom, -_pan.Y / _zoom, bounds.Width / _zoom, bounds.Height / _zoom);
        using var transform = context.PushTransform(Matrix.CreateScale(_zoom, _zoom) * Matrix.CreateTranslation(_pan));

        var nodes = layout.Nodes;
        foreach (var edge in layout.Edges)
        {
            var (a, b) = (nodes[edge.From].Rect, nodes[edge.To].Rect);
            var lit = _hover >= 0 && (edge.From == _hover || edge.To == _hover);
            var pen = (lit ? style.Highlighted : style.Edges)[(int)edge.Kind];
            Point from, to;
            if (a.X == b.X) // same column: out to the left and back
            {
                (from, to) = (new Point(a.X, a.Y + a.Height / 2), new Point(b.X, b.Y + b.Height / 2));
                if (!new LayoutRect(a.X - Detour, Math.Min(from.Y, to.Y), Detour, Math.Abs(from.Y - to.Y) + 1).Intersects(view)) continue;
                var (fromOut, toOut) = (from - new Vector(Detour, 0), to - new Vector(Detour, 0));
                context.DrawLine(pen, from, fromOut);
                context.DrawLine(pen, fromOut, toOut);
                context.DrawLine(pen, toOut, to);
                if (edge.Kind == RelationKind.DependsOn) DrawArrow(context, pen, toOut, to);
                continue;
            }
            (from, to) = a.X < b.X
                ? (new Point(a.Right, a.Y + a.Height / 2), new Point(b.X, b.Y + b.Height / 2))
                : (new Point(a.X, a.Y + a.Height / 2), new Point(b.Right, b.Y + b.Height / 2));
            if (!new LayoutRect(Math.Min(from.X, to.X), Math.Min(from.Y, to.Y), Math.Abs(to.X - from.X) + 1, Math.Abs(to.Y - from.Y) + 1).Intersects(view)) continue;
            context.DrawLine(pen, from, to);
            if (edge.Kind == RelationKind.DependsOn) DrawArrow(context, pen, from, to);
        }

        var fontSize = TextElement.GetFontSize(this);
        var caption = this.TryFindResource("CaptionTextBlockFontSize", out var c) && c is double d ? d : fontSize - 2;
        for (var i = 0; i < nodes.Count; i++)
        {
            var r = nodes[i].Rect;
            if (!r.Intersects(view)) continue;
            var box = new Rect(r.X, r.Y, r.Width, r.Height);
            context.DrawRectangle(style.Fill, i == _hover ? style.Hover : style.Stroke, box, 6, 6);
            var item = nodes[i].Item;
            var name = _names[i] ??= Trimmed(this.Text(item.Name, fontSize, style.Primary, FontWeight.SemiBold), r.Width - 16);
            var kind = _kinds[i] ??= Trimmed(this.Text($"{InfraNames.Of(item.Category)} · {item.KindName}", caption, style.Secondary), r.Width - 16);
            var top = r.Y + (r.Height - name.Height - kind.Height) / 2;
            context.DrawText(name, new Point(r.X + 8, top));
            context.DrawText(kind, new Point(r.X + 8, top + name.Height));
        }
    }

    static FormattedText Trimmed(FormattedText text, double width)
    {
        text.MaxTextWidth = Math.Max(1, width);
        text.MaxLineCount = 1;
        text.Trimming = TextTrimming.CharacterEllipsis;
        return text;
    }

    static void DrawArrow(DrawingContext context, Pen pen, Point from, Point to)
    {
        var v = to - from;
        var length = Math.Sqrt(v.X * v.X + v.Y * v.Y);
        if (length < 1) return;
        var u = v / length;
        var n = new Vector(-u.Y, u.X);
        context.DrawLine(pen, to, to - u * Arrow + n * Arrow / 2);
        context.DrawLine(pen, to, to - u * Arrow - n * Arrow / 2);
    }

    int NodeAt(Point screen) => Layout?.NodeAt((screen.X - _pan.X) / _zoom, (screen.Y - _pan.Y) / _zoom) ?? -1;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        (_press, _panAtPress, _dragging) = (e.GetPosition(this), _pan, false);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        if (_press is { } start)
        {
            var delta = p - start;
            if (!_dragging && Math.Abs(delta.X) + Math.Abs(delta.Y) < DragThreshold) return;
            _dragging = true;
            _pan = _panAtPress + delta;
            InvalidateVisual();
            return;
        }
        var hover = NodeAt(p);
        if (hover == _hover) return;
        _hover = hover;
        Cursor = hover >= 0 ? HandCursor : Cursor.Default;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_press is null) return;
        var click = !_dragging;
        (_press, _dragging) = (null, false);
        e.Pointer.Capture(null);
        if (click && NodeAt(e.GetPosition(this)) is >= 0 and var i) InfraViews.Open(this, Layout!.Nodes[i].Item);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hover < 0) return;
        _hover = -1;
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var zoom = Math.Clamp(_zoom * Math.Pow(1.2, e.Delta.Y), MinZoom, MaxZoom);
        if (zoom == _zoom) return;
        var p = (Vector)e.GetPosition(this);
        _pan = p - (p - _pan) * (zoom / _zoom); // the point under the pointer stays put
        _zoom = zoom;
        InvalidateVisual();
        e.Handled = true;
    }
}
