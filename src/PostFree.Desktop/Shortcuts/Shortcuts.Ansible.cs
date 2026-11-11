namespace PostFree.Desktop.Shortcuts;

// Ansible: the pane and the run in the shell registry; the editors' keys are handled by their lists.
public static partial class AppShortcuts
{
    public static readonly Shortcut Ansible = new("Ctrl+Alt+A", "Ansible", "Workspace");
    public static readonly Shortcut RunAnsible = new("Ctrl+Shift+F5", "Run the playbook (from a playbook or run tab)", "Ansible");

    public static readonly Shortcut[] AnsibleKeys =
    [
        Ansible,
        RunAnsible,
        new("Enter", "Ansible pane: open the selected playbook, inventory or role (a folder opens or closes)", "Ansible") { Fixed = true },
        new("F2", "Ansible pane: rename", "Ansible") { Fixed = true },
        new("Delete", "Ansible pane: delete; task list: delete the selected task", "Ansible") { Fixed = true },
        new("Insert", "Task list: add a task (the module picker)", "Ansible") { Fixed = true },
        new("Alt+Up / Alt+Down", "Task list: move the selected task up or down", "Ansible") { Fixed = true },
        new("Ctrl+D", "Task list: duplicate the selected task", "Ansible") { Fixed = true },
    ];
}
