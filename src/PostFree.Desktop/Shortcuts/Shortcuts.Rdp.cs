namespace PostFree.Desktop.Shortcuts;

// Remote desktop: the quick-connect command in the shell registry; inside a session the keys go to the remote computer, except the
// Remote Desktop client's own hot keys below (handled by the client, not rebindable).
public static partial class AppShortcuts
{
    const string RdpArea = "Remote desktop";

    public static readonly Shortcut RemoteDesktop = new("Ctrl+Alt+R", "Remote desktop: quick connect", "Tools");

    public static readonly Shortcut[] Rdp =
    [
        RemoteDesktop,
        new("Ctrl+Alt+End", "In a session: Ctrl+Alt+Del on the remote computer", RdpArea) { Fixed = true },
        new("Ctrl+Alt+Break", "In a session: full screen on / off", RdpArea) { Fixed = true },
        new("Ctrl+Alt+Minus", "In a session: copy the active remote window (Alt+Print Screen there)", RdpArea) { Fixed = true },
    ];
}
