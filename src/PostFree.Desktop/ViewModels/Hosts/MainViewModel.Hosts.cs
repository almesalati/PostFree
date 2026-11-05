using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>Shell commands of the remote hosts (Workspace → Remote hosts, the command palette).</summary>
public sealed partial class MainViewModel
{
    /// <summary>Dock content id of the Remote hosts sidebar pane.</summary>
    public const string HostsPanel = "hostspane";

    [RelayCommand] Task NewHost() => Workspace?.Hosts.EditHostAsync(null, null) ?? Task.CompletedTask;

    [RelayCommand] void OpenHostsTable() => Workspace?.Hosts.OpenTableTab();

    [RelayCommand] Task NewHostFolder() => Workspace?.Hosts.NewGroupAsync(null) ?? Task.CompletedTask;

    [RelayCommand] Task ImportSshConfig() => Workspace?.Hosts.ImportSshConfigAsync() ?? Task.CompletedTask;

    [RelayCommand] Task ImportInfraHosts() => Workspace?.Hosts.ImportInfraAsync() ?? Task.CompletedTask;
}
