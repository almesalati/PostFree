using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>Tools > Network: the network diagnostics tabs.</summary>
public sealed partial class MainViewModel
{
    public enum NetworkTool { Overview, Troubleshoot, Devices, Vlans, Dns, Host }

    IEnumerable<ShellCommand> NetworkCommands() =>
    [
        new("Tools/Network/Network overview", OpenNetworkCommand, null, NetworkTool.Overview, "NetworkCheck24"),
        new("Tools/Network/Connectivity & troubleshoot", OpenNetworkCommand, null, NetworkTool.Troubleshoot, "Stethoscope24"),
        new("Tools/Network/Devices & map", OpenNetworkCommand, null, NetworkTool.Devices, "Organization24"),
        new("Tools/Network/VLANs & segments", OpenNetworkCommand, null, NetworkTool.Vlans, "VirtualNetwork24"),
        new("Tools/Network/DNS & route", OpenNetworkCommand, null, NetworkTool.Dns, "GlobeSearch24"),
        new("Tools/Network/Ping & ports", OpenNetworkCommand, null, NetworkTool.Host, "PlugConnected24"),
    ];

    [RelayCommand]
    void OpenNetwork(NetworkTool tool)
    {
        if (Workspace is not { } ws) return;
        _ = tool switch
        {
            NetworkTool.Overview => ws.OpenNetwork(w => new NetworkOverviewTabViewModel(w)),
            NetworkTool.Troubleshoot => ws.OpenNetwork(w => new NetworkTroubleshootTabViewModel(w)),
            NetworkTool.Devices => ws.OpenNetwork(w => new NetworkDevicesTabViewModel(w)),
            NetworkTool.Vlans => ws.OpenNetwork(w => new NetworkVlansTabViewModel(w)),
            NetworkTool.Host => ws.OpenNetwork(w => new NetworkHostTabViewModel(w)),
            _ => (NetworkTabViewModel)ws.OpenNetwork(w => new NetworkDnsTabViewModel(w)),
        };
    }
}
