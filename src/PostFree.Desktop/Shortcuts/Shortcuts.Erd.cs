namespace PostFree.Desktop.Shortcuts;

// Bound in Views/Databases/ErdCanvas.cs (the diagram canvas has focus).
public static partial class AppShortcuts
{
    const string ErdArea = "Diagram";

    public static readonly Shortcut ErdUndo = new("Ctrl+Z", "Undo the last diagram edit", ErdArea);
    public static readonly Shortcut ErdRedo = new("Ctrl+Y", "Redo (also Ctrl+Shift+Z)", ErdArea);
    public static readonly Shortcut ErdDelete = new("Delete", "Delete the selected tables, notes and areas, or the selected relationship", ErdArea);
    public static readonly Shortcut ErdSelectAll = new("Ctrl+A", "Select every table, note and area", ErdArea);
    public static readonly Shortcut ErdCopyDdl = new("Ctrl+C", "Copy the CREATE statements of the selected tables", ErdArea);
    public static readonly Shortcut ErdFit = new("Shift+1", "Fit the whole diagram in view", ErdArea);
    public static readonly Shortcut ErdNewTable = new("Insert", "New table in the middle of the view", ErdArea);

    public static readonly Shortcut[] Erd =
    [
        ErdUndo,
        ErdRedo,
        ErdDelete,
        ErdSelectAll,
        ErdCopyDdl,
        ErdFit,
        ErdNewTable,
        new("Arrow keys", "Move the selection one grid step (Shift: ten)", ErdArea) { Fixed = true },
        new("+ / -", "Zoom in / out (Ctrl+wheel: at the pointer)", ErdArea) { Fixed = true },
        new("Space+drag", "Pan (also the middle button or the wheel)", ErdArea) { Fixed = true },
        new("Esc", "Clear the selection", ErdArea) { Fixed = true },
    ];
}
