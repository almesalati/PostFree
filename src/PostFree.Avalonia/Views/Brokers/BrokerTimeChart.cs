using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using PostFree.Core.Brokers;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>A legend swatch: the ChartSeries brush of <see cref="Slot"/>, following light and dark.</summary>
public sealed class ChartSwatch : Control
{
    public static readonly StyledProperty<int> SlotProperty = AvaloniaProperty.Register<ChartSwatch, int>(nameof(Slot));

    static ChartSwatch() => AffectsRender<ChartSwatch>(SlotProperty);

    public ChartSwatch()
    {
        Width = Height = 10;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public int Slot { get => GetValue(SlotProperty); set => SetValue(SlotProperty, value); }

    public override void Render(DrawingContext context) =>
        context.DrawRectangle(BrokerTimeChart.SeriesBrush(this, Slot), null, new Rect(Bounds.Size).Deflate(new Thickness(0, 3)), 1.5, 1.5);
}

/// <summary>A node's memory as one bar: each part's share in its series colour, allocated-but-unused in the neutral fill.</summary>
public sealed class BrokerStackBar : Control
{
    public static readonly StyledProperty<IReadOnlyList<RabbitMemoryPart>?> PartsProperty = AvaloniaProperty.Register<BrokerStackBar, IReadOnlyList<RabbitMemoryPart>?>(nameof(Parts));

    static BrokerStackBar() => AffectsRender<BrokerStackBar>(PartsProperty);

    public BrokerStackBar()
    {
        Height = 14;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public IReadOnlyList<RabbitMemoryPart>? Parts { get => GetValue(PartsProperty); set => SetValue(PartsProperty, value); }

    public override void Render(DrawingContext context)
    {
        if (Parts is not { Count: > 0 } parts) return;
        var bounds = new Rect(Bounds.Size);
        using var clip = context.PushClip(new RoundedRect(bounds, 3));
        var x = 0d;
        foreach (var p in parts)
        {
            var w = bounds.Width * p.Fraction;
            context.FillRectangle(BrokerTimeChart.SeriesBrush(this, p.Slot), new Rect(x, 0, Math.Max(0, w - 1), bounds.Height)); // 1px gap between parts
            x += w;
        }
    }
}

/// <summary>
/// A broker chart card's plot: its lines on one axis over the last ten minutes (newest at the right), with a "nice" value
/// axis, recessive grid lines, time labels, and on hover a crosshair with every line's value at that moment. Drawn by one
/// control: one geometry per line, a handful of labels; the view-model hands it a new <see cref="Lines"/> list per refresh.
/// </summary>
public sealed class BrokerTimeChart : Control
{
    public static readonly StyledProperty<IReadOnlyList<BrokerChartLine>?> LinesProperty =
        AvaloniaProperty.Register<BrokerTimeChart, IReadOnlyList<BrokerChartLine>?>(nameof(Lines));
    public static readonly StyledProperty<RabbitUnit> UnitProperty = AvaloniaProperty.Register<BrokerTimeChart, RabbitUnit>(nameof(Unit));
    public static readonly StyledProperty<int> StepSecondsProperty = AvaloniaProperty.Register<BrokerTimeChart, int>(nameof(StepSeconds), 10);
    public static readonly StyledProperty<int> CapacityProperty = AvaloniaProperty.Register<BrokerTimeChart, int>(nameof(Capacity), BrokerChart.Samples);

    const int Ticks = 4;
    const double Bottom = 16, Top = 6;
    int _hover = -1;
    Rect _plot; // where Render last drew the lines: hover maps the pointer with it
    ThemeBrushes? _theme;

    static BrokerTimeChart() => AffectsRender<BrokerTimeChart>(LinesProperty, UnitProperty, StepSecondsProperty, CapacityProperty);

    public BrokerTimeChart() => ActualThemeVariantChanged += (_, _) =>
    {
        _theme = null;
        InvalidateVisual();
    };

    public IReadOnlyList<BrokerChartLine>? Lines { get => GetValue(LinesProperty); set => SetValue(LinesProperty, value); }
    public RabbitUnit Unit { get => GetValue(UnitProperty); set => SetValue(UnitProperty, value); }
    public int StepSeconds { get => GetValue(StepSecondsProperty); set => SetValue(StepSecondsProperty, value); }
    public int Capacity { get => GetValue(CapacityProperty); set => SetValue(CapacityProperty, value); }

    static readonly string[] SeriesKeys = [.. Enumerable.Range(1, 8).Select(i => $"ChartSeries{i}Brush")];

    /// <summary>A series colour by slot; a negative slot: the neutral fill (a part that isn't a series, such as unused memory).</summary>
    public static IBrush SeriesBrush(Control owner, int slot) =>
        owner.TryFindResource(slot < 0 ? "ControlStrongFillColorDisabledBrush" : SeriesKeys[Math.Min(slot, SeriesKeys.Length - 1)], owner.ActualThemeVariant, out var v) && v is IBrush b ? b : Brushes.Gray;

    sealed record ThemeBrushes(IBrush Text, IBrush Secondary, IPen Grid, IPen Axis, IPen Cross, IBrush TipFill, IPen TipPen, IBrush Surface, Typeface Face, Typeface Strong, double Size);

    ThemeBrushes Palette()
    {
        if (_theme is not null) return _theme;
        IBrush B(string key, IBrush fallback) => this.TryFindResource(key, ActualThemeVariant, out var v) && v is IBrush b ? b : fallback;
        var divider = B("DividerStrokeColorDefaultBrush", Brushes.LightGray).ToImmutable();
        var family = TextElement.GetFontFamily(this);
        return _theme = new(B("TextFillColorPrimaryBrush", Brushes.Black), B("TextFillColorSecondaryBrush", Brushes.Gray),
            new ImmutablePen(divider, 1, new ImmutableDashStyle([3, 3], 0)), new ImmutablePen(divider, 1),
            new ImmutablePen(B("ControlStrongStrokeColorDefaultBrush", Brushes.Gray).ToImmutable(), 1),
            B("SolidBackgroundFillColorTertiaryBrush", Brushes.White), new ImmutablePen(B("ControlStrokeColorDefaultBrush", Brushes.Gray).ToImmutable(), 1),
            B("SolidBackgroundFillColorBaseBrush", Brushes.White),
            new Typeface(family), new Typeface(family, FontStyle.Normal, FontWeight.SemiBold),
            this.TryFindResource("CaptionTextBlockFontSize", ActualThemeVariant, out var size) && size is double d ? d - 1 : 11);
    }

    FormattedText Text(string text, IBrush brush, Typeface face, double size) => new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, size, brush);

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width < 40 || Bounds.Height < 30) return;
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size)); // hit-testable everywhere: hover between the lines
        var t = Palette();
        var lines = Lines ?? [];
        var max = 0d;
        foreach (var l in lines)
            foreach (var v in l.Values)
                if (v > max) max = v;
        var bytes = Unit is RabbitUnit.Bytes or RabbitUnit.ByteRate;
        var (top, step) = RabbitCharts.NiceScale(max, Ticks, bytes);
        if (max <= 0) (top, step) = (Ticks, 1); // nothing yet: a 0-4 axis, not 0-1 in quarters

        // Value axis labels and grid
        var labels = new List<(FormattedText Text, double Value)>();
        for (var v = 0d; v <= top + step / 2; v += step) labels.Add((Text(RabbitCharts.Axis(Unit, v), t.Secondary, t.Face, t.Size), v));
        var labelWidth = labels.Max(l => l.Text.Width);
        var plot = _plot = new Rect(labelWidth + 6, Top, Math.Max(1, Bounds.Width - labelWidth - 8), Math.Max(1, Bounds.Height - Top - Bottom));
        foreach (var (text, v) in labels)
        {
            var y = Math.Round(plot.Bottom - v / top * plot.Height) + 0.5;
            context.DrawLine(v == 0 ? t.Axis : t.Grid, new Point(plot.Left, y), new Point(plot.Right, y));
            context.DrawText(text, new Point(plot.Left - 6 - text.Width, y - text.Height / 2));
        }

        // Time labels: the oldest slot, the middle, now
        var slots = Math.Max(2, Capacity);
        var dx = plot.Width / (slots - 1);
        var span = (slots - 1) * Math.Max(1, StepSeconds);
        foreach (var (x, label, align) in new[] { (plot.Left, Ago(span), 0d), (plot.Left + plot.Width / 2, Ago(span / 2), 0.5), (plot.Right, "now", 1d) })
        {
            var text = Text(label, t.Secondary, t.Face, t.Size);
            context.DrawText(text, new Point(Math.Clamp(x - text.Width * align, 0, Bounds.Width - text.Width), plot.Bottom + 2));
        }

        // Lines (a single one filled underneath), clipped to the plot
        using (context.PushClip(plot.Inflate(new Thickness(0, 2, 0, 0))))
            for (var li = lines.Count - 1; li >= 0; li--) // the first line (ready, publish) on top where lines meet
            {
                var line = lines[li];
                var values = line.Values;
                if (values.Count == 0) continue;
                var brush = SeriesBrush(this, line.Slot);
                var x0 = plot.Right - (values.Count - 1) * dx;
                Point At(int i) => new(x0 + i * dx, plot.Bottom - Math.Clamp(values[i] / top, 0, 1) * plot.Height);
                if (values.Count == 1)
                {
                    context.DrawEllipse(brush, null, At(0), 2.5, 2.5);
                    continue;
                }
                if (lines.Count == 1)
                {
                    var area = new StreamGeometry();
                    using (var g = area.Open())
                    {
                        g.BeginFigure(new Point(x0, plot.Bottom), true);
                        for (var i = 0; i < values.Count; i++) g.LineTo(At(i));
                        g.LineTo(new Point(plot.Right, plot.Bottom));
                        g.EndFigure(true);
                    }
                    context.DrawGeometry(new ImmutableSolidColorBrush((brush as ISolidColorBrush)?.Color ?? Colors.Gray, 0.14), null, area);
                }
                var stroke = new StreamGeometry();
                using (var g = stroke.Open())
                {
                    g.BeginFigure(At(0), false);
                    for (var i = 1; i < values.Count; i++) g.LineTo(At(i));
                    g.EndFigure(false);
                }
                context.DrawGeometry(null, new Pen(brush, 2, lineJoin: PenLineJoin.Round), stroke);
            }

        if (_hover >= 0 && _hover < slots && lines.Count > 0) DrawHover(context, t, lines, plot, dx, top, slots);
    }

    void DrawHover(DrawingContext context, ThemeBrushes t, IReadOnlyList<BrokerChartLine> lines, Rect plot, double dx, double top, int slots)
    {
        var x = plot.Left + _hover * dx;
        context.DrawLine(t.Cross, new Point(x, plot.Top), new Point(x, plot.Bottom));
        var back = slots - 1 - _hover; // slots from now
        List<(FormattedText Name, FormattedText Value, int Slot)> rows = [];
        foreach (var line in lines)
        {
            var i = line.Values.Count - 1 - back;
            if (i < 0) continue;
            var v = line.Values[i];
            var y = plot.Bottom - Math.Clamp(v / top, 0, 1) * plot.Height;
            context.DrawEllipse(t.Surface, new Pen(SeriesBrush(this, line.Slot), 2), new Point(x, y), 4, 4);
            rows.Add((Text(line.Title, t.Secondary, t.Face, t.Size), Text(RabbitCharts.Format(Unit, v), t.Text, t.Strong, t.Size), line.Slot));
        }
        if (rows.Count == 0) return;
        var head = Text(back == 0 ? "now" : Ago(back * Math.Max(1, StepSeconds)), t.Secondary, t.Face, t.Size);
        var lineHeight = head.Height + 2;
        var nameWidth = rows.Max(r => r.Name.Width);
        var width = Math.Max(head.Width, 14 + nameWidth + 12 + rows.Max(r => r.Value.Width)) + 16;
        var height = lineHeight * (rows.Count + 1) + 10;
        var left = x + 10 + width > Bounds.Width ? x - 10 - width : x + 10;
        var box = new Rect(Math.Max(0, left), Math.Max(0, plot.Top), width, height);
        context.DrawRectangle(t.TipFill, t.TipPen, box, 4, 4);
        context.DrawText(head, new Point(box.X + 8, box.Y + 5));
        for (var r = 0; r < rows.Count; r++)
        {
            var y = box.Y + 5 + lineHeight * (r + 1);
            context.DrawRectangle(SeriesBrush(this, rows[r].Slot), null, new Rect(box.X + 8, y + lineHeight / 2 - 4, 8, 8), 1.5, 1.5);
            context.DrawText(rows[r].Name, new Point(box.X + 22, y));
            context.DrawText(rows[r].Value, new Point(box.Right - 8 - rows[r].Value.Width, y));
        }
    }

    /// <summary>"10 min ago", "1 min 50 s ago", "30 s ago"; "5 h ago", "7 d ago" for the long ranges (Proxmox metrics).</summary>
    static string Ago(int seconds) => seconds switch
    {
        < 60 => $"{seconds} s ago",
        >= 2 * 86400 => $"{seconds / 86400} d ago",
        >= 2 * 3600 => $"{seconds / 3600} h ago",
        _ when seconds % 60 == 0 => $"{seconds / 60} min ago",
        _ => $"{seconds / 60} min {seconds % 60} s ago",
    };

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var x = e.GetPosition(this).X;
        var slots = Math.Max(2, Capacity);
        var hover = _plot.Width > 0 && x >= _plot.Left - 4 && x <= _plot.Right + 4 ? (int)Math.Round(Math.Clamp((x - _plot.Left) / _plot.Width, 0, 1) * (slots - 1)) : -1;
        if (hover == _hover) return;
        _hover = hover;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hover = -1;
        InvalidateVisual();
    }
}
