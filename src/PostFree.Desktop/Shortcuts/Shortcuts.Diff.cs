namespace PostFree.Desktop.Shortcuts;

public static partial class AppShortcuts
{
    const string DiffArea = "Diff";

    public static readonly Shortcut DiffNextChange = new("F7", "Next change", DiffArea);
    public static readonly Shortcut DiffPreviousChange = new("Shift+F7", "Previous change", DiffArea);
    public static readonly Shortcut CommitChanges = new("Ctrl+Enter", "Commit (Uncommitted changes window)", DiffArea);

    /// <summary>Bound in DiffView (changes browser, history, compare, merge); <see cref="CommitChanges"/> in the changes window.</summary>
    public static readonly Shortcut[] Diff = [DiffNextChange, DiffPreviousChange, CommitChanges];
}
