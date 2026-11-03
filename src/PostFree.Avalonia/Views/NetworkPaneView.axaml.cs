using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The sidebar's Network pane. Click a kind: collapse / expand it; click a device (or Enter on it): Devices &amp; map with it
/// selected. Follows the shared last scan while it is in the window.
/// </summary>
public partial class NetworkPaneView : UserControl
{
    NetworkPaneViewModel? _pane;

    public NetworkPaneView()
    {
        InitializeComponent();
        List.AddHandler(KeyDownEvent, List_KeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Follow(TopLevel.GetTopLevel(this) is not null ? DataContext as NetworkPaneViewModel : null);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Follow(DataContext as NetworkPaneViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Follow(null);
    }

    void Follow(NetworkPaneViewModel? pane)
    {
        if (pane == _pane) return;
        _pane?.Detach();
        _pane = pane;
        pane?.Attach();
    }

    void Group_Tapped(object? sender, TappedEventArgs e) => _pane?.ToggleCommand.Execute((sender as Control)?.DataContext as PaneGroup);

    void Device_Tapped(object? sender, TappedEventArgs e) => _pane?.OpenDeviceCommand.Execute((sender as Control)?.DataContext as DeviceRow);

    /// <summary>Enter in the host box pings it (Ping &amp; ports).</summary>
    void HostBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None || _pane is null) return;
        _pane.PingHostCommand.Execute(null);
        e.Handled = true;
    }

    void List_KeyDown(object? sender, KeyEventArgs e)
    {
        if (_pane is not { } pane || !ShortcutKeys.Matches(AppShortcuts.SidebarOpen, e)) return;
        switch (List.SelectedItem)
        {
            case DeviceRow row: pane.OpenDeviceCommand.Execute(row); break;
            case PaneGroup group: pane.ToggleCommand.Execute(group); break;
            default: return;
        }
        e.Handled = true;
    }
}
