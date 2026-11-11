namespace PostFree.Desktop.Shortcuts;

// VNC: the quick-connect command in the shell registry; inside a console every key goes to the remote machine, except the ones
// below (handled by the console view, not rebindable).
public static partial class AppShortcuts
{
    const string VncArea = "VNC console";

    public static readonly Shortcut VncViewer = new("Ctrl+Alt+V", "VNC viewer: quick connect", "Tools");

    public static readonly Shortcut[] Vnc =
    [
        VncViewer,
        new("Ctrl+Alt+End", "In a console: Ctrl+Alt+Del on the remote machine", VncArea) { Fixed = true },
    ];
}
