namespace PostFree.Desktop.Shortcuts;

public static partial class AppShortcuts
{
    const string SidebarArea = "Sidebar";

    public static readonly Shortcut SidebarOpen = new("Enter", "Open", SidebarArea);
    public static readonly Shortcut SidebarOpenAndSend = new("Ctrl+Enter", "Open and send", SidebarArea);
    public static readonly Shortcut SidebarRename = new("F2", "Rename", SidebarArea);
    public static readonly Shortcut SidebarDelete = new("Del", "Delete", SidebarArea);
    public static readonly Shortcut SidebarDuplicate = new("Ctrl+D", "Duplicate", SidebarArea);
    public static readonly Shortcut SidebarCopy = new("Ctrl+C", "Copy request or folder", SidebarArea);
    public static readonly Shortcut SidebarPaste = new("Ctrl+V", "Paste into the selected folder", SidebarArea);

    /// <summary>
    /// Bound in SidebarView.axaml.cs (tree and environment list keys) and on the main window (Ctrl+Shift+F: the same action as
    /// <see cref="FocusSidebarSearch"/>, so one override rebinds both).
    /// </summary>
    public static readonly Shortcut[] Sidebar =
    [
        new("Ctrl+Shift+F", "Search the sidebar", SidebarArea),
        SidebarOpen,
        SidebarOpenAndSend,
        SidebarRename,
        SidebarDelete,
        SidebarDuplicate,
        SidebarCopy,
        SidebarPaste,
        new("Alt+Up / Alt+Down", "Move up / down", SidebarArea) { Fixed = true },
        new("Right / Left", "Expand / collapse (or go to child / parent)", SidebarArea) { Fixed = true },
        new("*", "Expand everything under the item", SidebarArea) { Fixed = true },
        new("A-Z", "Jump to the next item starting with the typed text", SidebarArea) { Fixed = true },
        new("Esc", "Clear the search", SidebarArea) { Fixed = true },
    ];
}
