using Avalonia;
using Avalonia.Controls;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>A queue / exchange / connection / channel / node tab (<see cref="BrokerObjectTabViewModel"/>); polls while shown.</summary>
public partial class BrokerObjectView : UserControl
{
    BrokerTabBase? _live;

    public BrokerObjectView() => InitializeComponent();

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
