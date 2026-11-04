namespace PostFree.Desktop.Shortcuts;

// The script library: the Scripts pane and its keys.
public static partial class AppShortcuts
{
    public static readonly Shortcut Scripts = new("Ctrl+Alt+J", "Script library", "Workspace");

    public static readonly Shortcut[] ScriptKeys =
    [
        Scripts,
        new("Enter", "Scripts pane: open the selected script, or open or close a folder", "Scripts") { Fixed = true },
        new("F2", "Scripts pane: rename", "Scripts") { Fixed = true },
        new("Delete", "Scripts pane: delete", "Scripts") { Fixed = true },
    ];
}
