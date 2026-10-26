namespace PostFree.Desktop.Shortcuts;

public static partial class AppShortcuts
{
    /// <summary>Bound by <see cref="ViewModels.WorkspaceViewModel.AttachDraftShortcuts"/> (Ctrl+Shift+S is Sync).</summary>
    public static readonly Shortcut[] Drafts =
    [
        new("Ctrl+Alt+S", "Save all unsaved tabs", "Drafts"),
        new("Ctrl+Alt+U", "Show unsaved changes", "Drafts"),
    ];
}
