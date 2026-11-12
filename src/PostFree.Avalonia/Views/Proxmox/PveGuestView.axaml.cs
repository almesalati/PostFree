using Avalonia;
using Avalonia.Controls;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>A Proxmox details tab (<see cref="PveTabBase"/>): live while it is in the window (attached), still when hidden or closed.</summary>
public class PveTabView : UserControl
{
    PveTabBase? _live;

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
        var vm = attached ? DataContext as PveTabBase : null;
        if (vm == _live) return;
        _live?.Stop();
        _live = vm;
        vm?.Start();
    }
}

/// <summary>A guest's details (<see cref="PveGuestTabViewModel"/>).</summary>
public partial class PveGuestView : PveTabView
{
    public PveGuestView() => InitializeComponent();
}

/// <summary>A node's details (<see cref="PveNodeTabViewModel"/>).</summary>
public partial class PveNodeView : PveTabView
{
    public PveNodeView() => InitializeComponent();
}

/// <summary>A connection's Datacenter tab (<see cref="PveClusterTabViewModel"/>).</summary>
public partial class PveClusterView : PveTabView
{
    public PveClusterView() => InitializeComponent();
}

/// <summary>The cloud-init builder (<see cref="PveCloudProfileTabViewModel"/>).</summary>
public partial class PveCloudProfileView : UserControl
{
    public PveCloudProfileView() => InitializeComponent();
}

/// <summary>A details tab's Tasks section.</summary>
public partial class PveTasksView : UserControl
{
    public PveTasksView() => InitializeComponent();
}

/// <summary>A Proxmox Backup Server connection's tab (<see cref="PbsTabViewModel"/>).</summary>
public partial class PbsView : PveTabView
{
    public PbsView() => InitializeComponent();
}

/// <summary>A node's Ceph section (<see cref="PveCephViewModel"/>).</summary>
public partial class PveCephView : UserControl
{
    public PveCephView() => InitializeComponent();
}

/// <summary>The Datacenter tab's SDN (<see cref="PveSdnViewModel"/>).</summary>
public partial class PveSdnView : UserControl
{
    public PveSdnView() => InitializeComponent();
}

/// <summary>An SDN zone, VNet, subnet or controller row (<see cref="PveSdnRow"/>).</summary>
public partial class PveSdnRowView : UserControl
{
    public PveSdnRowView() => InitializeComponent();
}

/// <summary>A firewall panel: the datacenter's, a node's or a guest's (<see cref="PveFirewallViewModel"/>).</summary>
public partial class PveFirewallView : UserControl
{
    public PveFirewallView() => InitializeComponent();
}

/// <summary>A firewall's rules (<see cref="PveFirewallRulesViewModel"/>).</summary>
public partial class PveFirewallRulesView : UserControl
{
    public PveFirewallRulesView() => InitializeComponent();
}
