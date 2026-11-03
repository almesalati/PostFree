using Avalonia;
using Avalonia.Controls;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>A broker tab or a broker object tab: polls while it is in the window (attached), stops when hidden or closed.</summary>
public static class BrokerLive
{
    public static void Follow(Control view, ref BrokerTabBase? current, bool attached)
    {
        var vm = attached ? view.DataContext as BrokerTabBase : null;
        if (vm == current) return;
        current?.Stop();
        current = vm;
        vm?.Start();
    }
}

/// <summary>The broker tab (<see cref="BrokerTabViewModel"/>).</summary>
public partial class BrokerView : UserControl
{
    BrokerTabBase? _live;

    public BrokerView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        BrokerLive.Follow(this, ref _live, true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        BrokerLive.Follow(this, ref _live, false);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        BrokerLive.Follow(this, ref _live, VisualRoot is not null);
    }
}
