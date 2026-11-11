namespace PostFree.Desktop.Shortcuts;

// Remote hosts: the pane in the shell registry; the keys of its list and the hosts table are handled by HostsPaneView and HostsTableView.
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
        // The SFTP file explorer's keys (SftpView) and the broadcast tab's (BroadcastView).
        new("Enter", "Files: open the selected folder, or edit the selected file", "Remote hosts") { Fixed = true },
        new("Backspace, Alt+Up", "Files: up a folder", "Remote hosts") { Fixed = true },
        new("Alt+Left / Alt+Right", "Files: back / forward (the mouse's back and forward buttons too)", "Remote hosts") { Fixed = true },
        new("Ctrl+L", "Files: type a path to go to", "Remote hosts") { Fixed = true },
        new("Ctrl+F", "Files: filter the list (or just start typing in it; Esc clears)", "Remote hosts") { Fixed = true },
        new("Ctrl+H", "Files: show / hide dot files", "Remote hosts") { Fixed = true },
        new("Ctrl+D", "Files: bookmark the folder, or remove its bookmark", "Remote hosts") { Fixed = true },
        new("F5", "Files: refresh the folder (and forget the cached listings)", "Remote hosts") { Fixed = true },
        new("F2", "Files: rename the selected file or folder", "Remote hosts") { Fixed = true },
        new("F6", "Files: move the selection to another folder", "Remote hosts") { Fixed = true },
        new("F7", "Files: new folder", "Remote hosts") { Fixed = true },
        new("Alt+Enter", "Files: permissions of the selection", "Remote hosts") { Fixed = true },
        new("Ctrl+Shift+C", "Files: copy the selection's paths", "Remote hosts") { Fixed = true },
        new("Delete", "Files: delete the selection (asks first)", "Remote hosts") { Fixed = true },
        new("Ctrl+Enter", "Run on hosts: run the command on every host", "Remote hosts") { Fixed = true },
    ];
}
