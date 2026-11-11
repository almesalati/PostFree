using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>Shell commands of Proxmox VE (Workspace → Proxmox VE, the command palette).</summary>
public sealed partial class MainViewModel
{
    /// <summary>Dock content id of the Proxmox VE sidebar pane.</summary>
    public const string ProxmoxPanel = "proxmoxpane";

    [RelayCommand] Task NewProxmoxConnection() => Workspace?.Proxmox.New() ?? Task.CompletedTask;
}
