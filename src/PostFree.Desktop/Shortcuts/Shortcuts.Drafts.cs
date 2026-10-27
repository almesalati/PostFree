namespace PostFree.Desktop.Shortcuts;

public static partial class AppShortcuts
{
    public static readonly Shortcut SaveAll = new("Ctrl+Alt+S", "Save all unsaved tabs", "Drafts");
    public static readonly Shortcut ShowUnsaved = new("Ctrl+Alt+U", "Show unsaved changes", "Drafts");

    /// <summary>Bound through the shell commands File/Save all and File/Unsaved changes (Ctrl+Shift+S is Sync).</summary>
    public static readonly Shortcut[] Drafts = [SaveAll, ShowUnsaved];
}
