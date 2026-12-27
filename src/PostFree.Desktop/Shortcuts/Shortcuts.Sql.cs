namespace PostFree.Desktop.Shortcuts;

// Bound in Views/Databases/SqlQueryView.axaml (Ctrl+Space: Views/Databases/SqlCompletion.cs); Databases and New query in the shell registry.
public static partial class AppShortcuts
{
    const string SqlArea = "SQL";

    public static readonly Shortcut Databases = new("Ctrl+Alt+D", "Databases explorer", "Workspace");
    public static readonly Shortcut NewSqlQuery = new("Ctrl+Alt+Q", "New SQL query", "Workspace");

    public static readonly Shortcut SqlRun = new("Ctrl+Enter", "Run the selection, or the statement at the caret", SqlArea);
    public static readonly Shortcut SqlRunAll = new("Ctrl+Shift+Enter", "Run every statement", SqlArea);
    public static readonly Shortcut SqlCancel = new("Esc", "Cancel the running query", SqlArea);
    public static readonly Shortcut SqlExplain = new("Ctrl+Shift+E", "Explain the statement at the caret", SqlArea);
    public static readonly Shortcut SqlExplainAnalyze = new("Ctrl+Alt+E", "Explain analyze (runs it; rolled back on PostgreSQL)", SqlArea);
    public static readonly Shortcut SqlFormat = new("Shift+Alt+F", "Format SQL", SqlArea);
    public static readonly Shortcut SqlComment = new("Ctrl+Shift+/", "Comment or uncomment the selected lines", SqlArea);

    public static readonly Shortcut[] Sql =
    [
        Databases,
        NewSqlQuery,
        SqlRun,
        SqlRunAll,
        SqlCancel,
        SqlExplain,
        SqlExplainAnalyze,
        SqlFormat,
        SqlComment,
        // Physical Ctrl on macOS too (Cmd+Space is Spotlight).
        new("Ctrl+Space", "Tables, columns, functions and keywords at the caret", SqlArea) { Fixed = true },
        new("Ctrl+C", "Results grid: copy the selected cells (tab-separated)", SqlArea) { Fixed = true },
        new("Enter, F2", "Results grid: open the value viewer (data editor: edit the cell)", SqlArea) { Fixed = true },
        new("Delete", "Data editor: mark the selected rows deleted (again: keep them)", SqlArea) { Fixed = true },
        new("Ctrl+Shift+U", "Data editor: set a new UUID in the selected cells of a UUID column", SqlArea) { Fixed = true },
        new("Ctrl+Arrow keys", "Results grid: jump to the first or last row or column (Shift extends the selection)", SqlArea) { Fixed = true },
        new("Shift+F10", "Results grid: the cell's menu (copy, view value, load full value)", SqlArea) { Fixed = true },
    ];
}
