using CommunityToolkit.Mvvm.Input;

namespace PostFree.Desktop.ViewModels;

/// <summary>Shell commands of Ansible (Workspace → Ansible, the command palette).</summary>
public sealed partial class MainViewModel
{
    /// <summary>Dock content id of the Ansible sidebar pane.</summary>
    public const string AnsiblePanel = "ansiblepane";

    [RelayCommand] Task NewAnsiblePlaybook() => Workspace?.Ansible.NewPlaybookCommand.ExecuteAsync(null) ?? Task.CompletedTask;
    [RelayCommand] Task NewAnsibleInventory() => Workspace?.Ansible.NewInventoryCommand.ExecuteAsync(null) ?? Task.CompletedTask;
    [RelayCommand] Task NewAnsibleRole() => Workspace?.Ansible.NewRoleCommand.ExecuteAsync(null) ?? Task.CompletedTask;
    [RelayCommand] Task ImportAnsible() => Workspace?.Ansible.ImportCommand.ExecuteAsync(null) ?? Task.CompletedTask;
    [RelayCommand] Task AddAnsibleSamples() => Workspace?.Ansible.AddSamplesCommand.ExecuteAsync(null) ?? Task.CompletedTask;

    /// <summary>Runs the playbook of the selected tab (or the pane's selection, or the first playbook).</summary>
    [RelayCommand]
    void RunAnsiblePlaybook()
    {
        if (Workspace is not { } ws) return;
        var playbook = ws.SelectedTab switch
        {
            PlaybookTabViewModel p => p.Path,
            AnsibleRunTabViewModel r => r.Playbook,
            _ => ws.Ansible.Selected is { IsPlaybook: true } n ? n.Path : null,
        };
        if (ws.SelectedTab is AnsibleRunTabViewModel run && run.RunCommand.CanExecute(null)) run.RunCommand.Execute(null);
        else ws.OpenAnsibleRun(playbook);
    }
}
