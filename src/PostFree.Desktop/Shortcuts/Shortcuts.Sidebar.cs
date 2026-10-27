namespace PostFree.Desktop.Shortcuts;

public static partial class AppShortcuts
{
    const string SidebarArea = "Sidebar";

    /// <summary>Bound in SidebarView.xaml.cs (tree keys) and on the main window (Ctrl+Shift+F).</summary>
    public static readonly Shortcut[] Sidebar =
    [
        new("Ctrl+Shift+F", "Search the sidebar", SidebarArea),
        new("Enter", "Open", SidebarArea),
        new("Ctrl+Enter", "Open and send", SidebarArea),
        new("F2", "Rename", SidebarArea),
        new("Del", "Delete", SidebarArea),
        new("Ctrl+D", "Duplicate", SidebarArea),
        new("Ctrl+C", "Copy request or folder", SidebarArea),
        new("Ctrl+V", "Paste into the selected folder", SidebarArea),
        new("Alt+Up / Alt+Down", "Move up / down", SidebarArea),
        new("Right / Left", "Expand / collapse (or go to child / parent)", SidebarArea),
        new("*", "Expand everything under the item", SidebarArea),
        new("A-Z", "Jump to the next item starting with the typed text", SidebarArea),
        new("Esc", "Clear the search", SidebarArea),
    ];
}
