using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ansible;

namespace PostFree.Desktop.ViewModels;

/// <summary>The saved hosts for Ansible: an inventory source, and "Run playbook on these hosts" for the pane's selection.</summary>
public sealed partial class HostsViewModel
{
    /// <summary>The saved hosts as an inventory source (UI thread: the active environment's variables are read now).</summary>
    public SavedHostsInventorySource InventorySource() => new(Tree, Variables().Resolve, Root);

    /// <summary>A run tab on the saved hosts, limited to the selected ones (a folder's hosts included).</summary>
    [RelayCommand]
    void RunPlaybook()
    {
        var hosts = SelectedHosts().Where(h => h.Protocols.Ssh).ToList();
        if (hosts.Count == 0) return;
        var tab = Owner.OpenAnsibleRun(null);
        tab.Inventory = AnsibleRunTabViewModel.SavedHosts;
        tab.Limit = string.Join(',', hosts.Select(h => InfraInventorySource.HostName(h.Name)));
    }
}
