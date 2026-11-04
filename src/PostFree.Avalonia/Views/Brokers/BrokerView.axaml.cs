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

/// <summary>A legend line: a ChartSeries colour and what it stands for.</summary>
public sealed record LegendEntry(int Slot, string Label);

/// <summary>The broker tab (<see cref="BrokerTabViewModel"/>).</summary>
public partial class BrokerView : UserControl
{
    BrokerTabBase? _live;

    /// <summary>The topology map's colours (<see cref="BrokerTopologyMap.Slot"/>).</summary>
    public static IReadOnlyList<LegendEntry> TopologyLegend { get; } =
    [
        new(0, "direct"), new(1, "fanout"), new(2, "topic"), new(3, "headers"), new(6, "other exchange"),
        new(4, "classic queue"), new(5, "quorum queue"), new(7, "stream"),
    ];

    public BrokerView()
    {
        InitializeComponent();
        TopologyMap.NodeOpened += node => (DataContext as BrokerTabViewModel)?.OpenTopologyNode(node);
        TopologyMap.LayoutChanged += positions => (DataContext as BrokerTabViewModel)?.SaveTopologyLayout(positions);
        TopologyMap.NodeMenu += node =>
        {
            if (DataContext is not BrokerTabViewModel vm) return;
            var menu = new ContextMenu();
            foreach (var a in vm.TopologyMenu(node))
                menu.Items.Add(new MenuItem
                {
                    Header = a.Title, Command = a.Command,
                    Icon = new FluentIcons.Avalonia.SymbolIcon { Symbol = Enum.TryParse<FluentIcons.Common.Symbol>(a.Icon, out var icon) ? icon : default, Theme = AppThemes.Get("InlineIconTheme") },
                });
            menu.Open(TopologyMap);
        };
    }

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
