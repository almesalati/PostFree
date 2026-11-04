namespace PostFree.Desktop.Shortcuts;

// Server tabs and log views (host menu > Manage server / Logs): ServerView and RemoteLogsView handle these.
public static partial class AppShortcuts
{
    public static readonly Shortcut[] ServerOpsKeys =
    [
        new("F5", "Server tab: read the host and the section on screen again", "Server management") { Fixed = true },
        new("Ctrl+F", "Log view: search the lines (text, or a regular expression with .*)", "Server management") { Fixed = true },
        new("End", "Log view: follow new lines again (in the list)", "Server management") { Fixed = true },
        new("Enter", "Log view: jump to the time typed in Jump to", "Server management") { Fixed = true },
    ];
}
