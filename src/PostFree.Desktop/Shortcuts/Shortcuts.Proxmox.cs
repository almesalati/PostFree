namespace PostFree.Desktop.Shortcuts;

// Proxmox VE: the pane in the shell registry; the keys of its list are handled by ProxmoxPaneView, the details tabs' by their views.
public static partial class AppShortcuts
{
    public static readonly Shortcut Proxmox = new("Ctrl+Alt+P", "Proxmox VE", "Workspace");

    public static readonly Shortcut[] ProxmoxKeys =
    [
        Proxmox,
        new("Enter", "Proxmox: a running guest's console (graphical for a VM), else its details; open or close a connection, node or group", "Proxmox VE") { Fixed = true },
        new("Ctrl+Enter", "Proxmox: the selected guest's or node's details", "Proxmox VE") { Fixed = true },
        new("F2", "Proxmox: edit the selected connection, rename the selected group", "Proxmox VE") { Fixed = true },
        new("Delete", "Proxmox: delete the selected connection or group from the workspace (asks first)", "Proxmox VE") { Fixed = true },
        new("F5", "Proxmox: connect the selected connection now; in a details tab, refresh", "Proxmox VE") { Fixed = true },
    ];
}
