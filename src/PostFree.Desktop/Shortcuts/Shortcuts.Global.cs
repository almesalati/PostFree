namespace PostFree.Desktop.Shortcuts;

/// <summary>
/// Window-level shortcuts. The shell's command registry (MainViewModel.Commands.cs) points at these entries, so menus, the
/// command palette, tooltips and the cheat sheet all show the same keys; each app turns them into key bindings (WPF: Shortcuts.Wpf.cs).
/// </summary>
public static partial class AppShortcuts
{
    // Tabs
    public static readonly Shortcut NewRequest = new("Ctrl+N", "New HTTP request", "Tabs");
    public static readonly Shortcut NewCollection = new("Ctrl+Shift+N", "New collection", "Tabs");
    public static readonly Shortcut Save = new("Ctrl+S", "Save", "Tabs");
    public static readonly Shortcut Send = new("Ctrl+Enter", "Send request / connect / invoke", "Tabs");
    public static readonly Shortcut CloseTab = new("Ctrl+W", "Close tab", "Tabs");
    public static readonly Shortcut ReopenTab = new("Ctrl+Shift+T", "Reopen closed tab", "Tabs");
    public static readonly Shortcut NextTab = new("Ctrl+Tab", "Next tab (most recently used)", "Tabs") { Fixed = true };
    public static readonly Shortcut PreviousTab = new("Ctrl+Shift+Tab", "Previous tab (most recently used)", "Tabs") { Fixed = true };
    public static readonly Shortcut NextTabInOrder = new("Ctrl+PageDown", "Next tab (left to right)", "Tabs");
    public static readonly Shortcut PreviousTabInOrder = new("Ctrl+PageUp", "Previous tab (left to right)", "Tabs");
    public static readonly Shortcut GoToTab = new("Ctrl+1…9", "Go to tab 1…9", "Tabs") { Fixed = true };

    // Navigation
    public static readonly Shortcut QuickOpen = new("Ctrl+P", "Quick open (requests, hosts, databases)", "Navigation");
    public static readonly Shortcut CommandPalette = new("Ctrl+Shift+P", "Command palette", "Navigation");
    public static readonly Shortcut SwitchEnvironment = new("Ctrl+E", "Switch environment", "Navigation");
    public static readonly Shortcut ToggleSidebar = new("Ctrl+B", "Show / hide sidebar", "Navigation");
    public static readonly Shortcut FocusSidebarSearch = new("Ctrl+Shift+F", "Search the sidebar", "Navigation");
    public static readonly Shortcut NextCollection = new("Ctrl+Alt+Down", "Sidebar: next collection", "Navigation");
    public static readonly Shortcut PreviousCollection = new("Ctrl+Alt+Up", "Sidebar: previous collection", "Navigation");

    // Workspace
    public static readonly Shortcut Sync = new("Ctrl+Shift+S", "Sync workspace", "Workspace");
    public static readonly Shortcut CheatSheet = new("F1, Ctrl+/", "Keyboard shortcuts", "Workspace");
    public static readonly Shortcut Preferences = new("Ctrl+,", "Preferences", "Workspace");
    public static readonly Shortcut SwitchBranch = new("Ctrl+Alt+B", "Switch branch", "Workspace");
    public static readonly Shortcut NewBranch = new("Ctrl+Shift+B", "New branch", "Workspace");
    public static readonly Shortcut PullRequests = new("Ctrl+Shift+R", "Pull requests", "Workspace");
    public static readonly Shortcut WorkspaceHome = new("Alt+Home", "Workspace home (collections)", "Workspace");
    public static readonly Shortcut SourceControl = new("Ctrl+Alt+G", "Source control", "Workspace");
    public static readonly Shortcut DeveloperTools = new("Ctrl+Alt+T", "Developer tools", "Workspace");

    // View
    public static readonly Shortcut ZoomIn = new("Ctrl+=", "Zoom in", "View");
    public static readonly Shortcut ZoomOut = new("Ctrl+-", "Zoom out", "View");
    public static readonly Shortcut ZoomReset = new("Ctrl+0", "Reset zoom", "View");

    public static readonly Shortcut[] Global =
    [
        NewRequest, NewCollection, Save, Send, CloseTab, ReopenTab, NextTab, PreviousTab, NextTabInOrder, PreviousTabInOrder, GoToTab,
        QuickOpen, CommandPalette, SwitchEnvironment, ToggleSidebar, FocusSidebarSearch, NextCollection, PreviousCollection,
        Sync, CheatSheet, Preferences, SwitchBranch, NewBranch, PullRequests, WorkspaceHome, SourceControl, DeveloperTools,
        ZoomIn, ZoomOut, ZoomReset,
    ];
}
