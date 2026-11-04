namespace PostFree.Desktop.Shortcuts;

// Remote hosts: the pane in the shell registry; the list's keys are handled by HostsPaneView.
public static partial class AppShortcuts
{
    public static readonly Shortcut Hosts = new("Ctrl+Alt+H", "Remote hosts", "Workspace");

    public static readonly Shortcut[] HostKeys =
    [
        Hosts,
        new("Enter", "Hosts: open the selected host (its first action, else the editor) or folder", "Remote hosts") { Fixed = true },
        new("F2", "Hosts: rename the selected host or folder", "Remote hosts") { Fixed = true },
        new("Delete", "Hosts: delete the selected hosts and folders (asks first)", "Remote hosts") { Fixed = true },
        new("Ctrl+D", "Hosts: duplicate the selected host", "Remote hosts") { Fixed = true },
    ];
}
