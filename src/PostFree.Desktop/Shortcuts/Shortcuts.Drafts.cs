namespace PostFree.Desktop.Shortcuts;

public static partial class AppShortcuts
{
    /// <summary>Bound through the shell commands File/Save all and File/Unsaved changes (Ctrl+Shift+S is Sync).</summary>
    public static readonly Shortcut[] Drafts =
    [
        new("Ctrl+Alt+S", "Save all unsaved tabs", "Drafts"),
        new("Ctrl+Alt+U", "Show unsaved changes", "Drafts"),
    ];
}
