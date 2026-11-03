using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace PostFree.Desktop.Views;

/// <summary>
/// A small line chart drawn by one control: <see cref="Values"/> (filled under the line) and an optional <see cref="Values2"/>
/// (a second line, e.g. upload over download), scaled to <see cref="Maximum"/> (0: to the largest value), newest at the right. NaN values leave a gap (a
/// host that didn't answer). Colours are theme brush keys, so it follows light and dark. The view-models hand it a new array per
/// sample, which redraws it; nothing is drawn per value beyond one geometry per series.
/// </summary>
public sealed class Sparkline : Control
{
    public static readonly StyledProperty<IReadOnlyList<double>?> ValuesProperty = AvaloniaProperty.Register<Sparkline, IReadOnlyList<double>?>(nameof(Values));
    public static readonly StyledProperty<IReadOnlyList<double>?> Values2Property = AvaloniaProperty.Register<Sparkline, IReadOnlyList<double>?>(nameof(Values2));
    public static readonly StyledProperty<double> MaximumProperty = AvaloniaProperty.Register<Sparkline, double>(nameof(Maximum));
    /// <summary>Slots across the width (the history length): fewer values start at the right.</summary>
    public static readonly StyledProperty<int> CapacityProperty = AvaloniaProperty.Register<Sparkline, int>(nameof(Capacity), 120);
    public static readonly StyledProperty<string> StrokeKeyProperty = AvaloniaProperty.Register<Sparkline, string>(nameof(StrokeKey), "AccentFillColorDefaultBrush");
    public static readonly StyledProperty<string> Stroke2KeyProperty = AvaloniaProperty.Register<Sparkline, string>(nameof(Stroke2Key), "SystemFillColorCautionBrush");

    static Sparkline() => AffectsRender<Sparkline>(ValuesProperty, Values2Property, MaximumProperty, CapacityProperty, StrokeKeyProperty, Stroke2KeyProperty);

    public Sparkline() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    public IReadOnlyList<double>? Values { get => GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
    public IReadOnlyList<double>? Values2 { get => GetValue(Values2Property); set => SetValue(Values2Property, value); }
    public double Maximum { get => GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public int Capacity { get => GetValue(CapacityProperty); set => SetValue(CapacityProperty, value); }
    public string StrokeKey { get => GetValue(StrokeKeyProperty); set => SetValue(StrokeKeyProperty, value); }
    public string Stroke2Key { get => GetValue(Stroke2KeyProperty); set => SetValue(Stroke2KeyProperty, value); }

    IBrush? Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var v) ? v as IBrush : null;

    public override void Render(DrawingContext context)
    {
        var (w, h) = (Bounds.Width, Bounds.Height);
        if (w <= 2 || h <= 2) return;
        context.DrawLine(new Pen(Brush("DividerStrokeColorDefaultBrush")), new Point(0, h - 0.5), new Point(w, h - 0.5));
        var max = Maximum > 0 ? Maximum : Math.Max(1e-9, Math.Max(Peak(Values), Peak(Values2))); // 0: scale to the values
        var slots = Math.Max(2, Capacity);
        Draw(context, Values, Brush(StrokeKey), fill: true, w, h, max, slots);
        Draw(context, Values2, Brush(Stroke2Key), fill: false, w, h, max, slots);
    }

    static double Peak(IReadOnlyList<double>? values) => values is null ? 0 : values.Where(v => !double.IsNaN(v)).DefaultIfEmpty().Max();

    static void Draw(DrawingContext context, IReadOnlyList<double>? values, IBrush? stroke, bool fill, double w, double h, double max, int slots)
    {
        if (values is not { Count: > 0 } || stroke is null) return;
        var step = w / (slots - 1);
        var x0 = w - (values.Count - 1) * step;
        var line = new StreamGeometry();
        var area = fill ? new StreamGeometry() : null;
        using (var g = line.Open())
        using (var a = area?.Open())
        {
            var open = false;
            double last = 0;
            for (var i = 0; i < values.Count; i++)
            {
                var v = values[i];
                var x = x0 + i * step;
                if (double.IsNaN(v))
                {
                    if (open) End(g, a, last, h);
                    open = false;
                    continue;
                }
                var y = h - 1 - Math.Clamp(v / max, 0, 1) * (h - 2);
                if (!open)
                {
                    g.BeginFigure(new Point(x, y), false);
                    a?.BeginFigure(new Point(x, h), true);
                    a?.LineTo(new Point(x, y));
                    open = true;
                }
                else
                {
                    g.LineTo(new Point(x, y));
                    a?.LineTo(new Point(x, y));
                }
                last = x;
            }
            if (open) End(g, a, last, h);
        }
        if (area is not null) context.DrawGeometry(new SolidColorBrush((stroke as ISolidColorBrush)?.Color ?? Colors.Gray, 0.18), null, area);
        context.DrawGeometry(null, new Pen(stroke, 1.5), line);
    }

    static void End(StreamGeometryContext line, StreamGeometryContext? area, double x, double h)
    {
        line.EndFigure(false);
        if (area is null) return;
        area.LineTo(new Point(x, h));
        area.EndFigure(true);
    }
}
