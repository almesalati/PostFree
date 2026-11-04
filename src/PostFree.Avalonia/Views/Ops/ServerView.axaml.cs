using Avalonia;
using Avalonia.Controls;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>The server tab (<see cref="ServerTabViewModel"/>): live while it is in the window (attached), still when hidden or closed.</summary>
public partial class ServerView : UserControl
{
    ServerTabViewModel? _live;

    public ServerView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Follow(true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Follow(false);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Follow(VisualRoot is not null);
    }

    void Follow(bool attached)
    {
        var vm = attached ? DataContext as ServerTabViewModel : null;
        if (vm == _live) return;
        _live?.Stop();
        _live = vm;
        vm?.Start();
    }
}
