using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>Tools > Network: the network diagnostics tabs.</summary>
public sealed partial class MainViewModel
{
    public enum NetworkTool { Overview, Troubleshoot, Devices, Vlans, Dns, Host, Home, Monitor, Traffic }

    IEnumerable<ShellCommand> NetworkCommands() =>
    [
        new("Tools/Network/Network home", OpenNetworkCommand, null, NetworkTool.Home, "Home24"),
        new("Tools/Network/Network overview", OpenNetworkCommand, null, NetworkTool.Overview, "NetworkCheck24"),
        new("Tools/Network/Connectivity & troubleshoot", OpenNetworkCommand, null, NetworkTool.Troubleshoot, "Stethoscope24"),
        new("Tools/Network/Devices & map", OpenNetworkCommand, null, NetworkTool.Devices, "Organization24"),
        new("Tools/Network/VLANs & segments", OpenNetworkCommand, null, NetworkTool.Vlans, "VirtualNetwork24"),
        new("Tools/Network/DNS & route", OpenNetworkCommand, null, NetworkTool.Dns, "GlobeSearch24"),
        new("Tools/Network/Ping & ports", OpenNetworkCommand, null, NetworkTool.Host, "PlugConnected24"),
        new("Tools/Network/Host monitor", OpenNetworkCommand, null, NetworkTool.Monitor, "HeartPulse24"),
        new("Tools/Network/Traffic & connections", OpenNetworkCommand, null, NetworkTool.Traffic, "DataUsage24"),
    ];

    [RelayCommand]
    void OpenNetwork(NetworkTool tool)
    {
        if (Workspace is not { } ws) return;
        _ = tool switch
        {
            NetworkTool.Home => ws.OpenNetwork(w => new NetworkHomeTabViewModel(w, [.. Commands.Where(c => c.Path.StartsWith("Tools/Network/", StringComparison.Ordinal))])),
            NetworkTool.Overview => ws.OpenNetwork(w => new NetworkOverviewTabViewModel(w)),
            NetworkTool.Troubleshoot => ws.OpenNetwork(w => new NetworkTroubleshootTabViewModel(w)),
            NetworkTool.Devices => ws.OpenNetwork(w => new NetworkDevicesTabViewModel(w)),
            NetworkTool.Vlans => ws.OpenNetwork(w => new NetworkVlansTabViewModel(w)),
            NetworkTool.Host => ws.OpenNetwork(w => new NetworkHostTabViewModel(w)),
            NetworkTool.Monitor => ws.OpenNetwork(w => new NetworkMonitorTabViewModel(w)),
            NetworkTool.Traffic => ws.OpenNetwork(w => new NetworkTrafficTabViewModel(w)),
            _ => (NetworkTabViewModel)ws.OpenNetwork(w => new NetworkDnsTabViewModel(w)),
        };
    }
}
