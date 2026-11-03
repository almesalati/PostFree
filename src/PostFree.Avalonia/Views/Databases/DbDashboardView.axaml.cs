using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>The PostgreSQL dashboard: polls while it is in the window (attached), stops when the tab is hidden or closed.</summary>
public partial class DbDashboardView : UserControl
{
    DbDashboardTabViewModel? _vm;

    public DbDashboardView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Follow(DataContext as DbDashboardTabViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Follow(null);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Follow(VisualRoot is null ? null : DataContext as DbDashboardTabViewModel);
    }

    void Follow(DbDashboardTabViewModel? vm)
    {
        if (vm == _vm) return;
        _vm?.Stop();
        _vm = vm;
        vm?.Start();
    }
}

/// <summary>A line of recent values scaled to the control (dashboard sparklines); accent stroke, nothing else.</summary>
public sealed class Sparkline : Control
{
    public static readonly StyledProperty<IReadOnlyList<double>?> ValuesProperty =
        AvaloniaProperty.Register<Sparkline, IReadOnlyList<double>?>(nameof(Values));

    static Sparkline() => AffectsRender<Sparkline>(ValuesProperty);

    public IReadOnlyList<double>? Values
    {
        get => GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        if (Values is not { Count: > 1 } values || Bounds.Width <= 0) return;
        var brush = this.TryFindResource("AccentFillColorDefaultBrush", ActualThemeVariant, out var b) ? b as IBrush : Brushes.Gray;
        var max = Math.Max(values.Max(), 1e-9);
        var step = Bounds.Width / (DbDashboardTabViewModel.Samples - 1);
        var x0 = Bounds.Width - (values.Count - 1) * step;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            for (var i = 0; i < values.Count; i++)
            {
                var p = new Point(x0 + i * step, Bounds.Height - 1 - values[i] / max * (Bounds.Height - 2));
                if (i == 0) g.BeginFigure(p, false);
                else g.LineTo(p);
            }
            g.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(brush, 1.5), geometry);
    }
}
