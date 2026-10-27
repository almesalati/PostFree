namespace PostFree.Desktop.Shortcuts;

public static partial class AppShortcuts
{
    const string ResponseArea = "Response";

    public static readonly Shortcut ResponseFind = new("Ctrl+F", "Find in the response body", ResponseArea);
    public static readonly Shortcut ResponseFilter = new("Ctrl+Shift+F", "JSONPath filter", ResponseArea);
    public static readonly Shortcut ResponsePretty = new("Ctrl+Alt+1", "Body: Pretty", ResponseArea);
    public static readonly Shortcut ResponseRaw = new("Ctrl+Alt+2", "Body: Raw", ResponseArea);
    public static readonly Shortcut ResponseTree = new("Ctrl+Alt+3", "Body: Tree", ResponseArea);
    public static readonly Shortcut ResponsePreview = new("Ctrl+Alt+4", "Body: Preview", ResponseArea);
    public static readonly Shortcut ResponseHistory = new("Ctrl+Shift+H", "Response history", ResponseArea);
    public static readonly Shortcut ResponseCopyBody = new("Ctrl+Shift+Y", "Copy response body", ResponseArea);

    /// <summary>Bound in ResponseView (focus inside the response pane).</summary>
    public static readonly Shortcut[] Response =
        [ResponseFind, ResponseFilter, ResponsePretty, ResponseRaw, ResponseTree, ResponsePreview, ResponseHistory, ResponseCopyBody];
}
