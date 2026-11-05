using Avalonia.Controls;

namespace PostFree.Desktop.Views;

/// <summary>Plugins' status bar items. Showing them activates nothing.</summary>
public partial class PluginStatusItemsView : ItemsControl
{
    public PluginStatusItemsView() => InitializeComponent();

    /// <summary>Control themes are found by exact type, and this adds no look of its own.</summary>
    protected override Type StyleKeyOverride => typeof(ItemsControl);
}
