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

