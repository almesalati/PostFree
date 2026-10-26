namespace PostFree.Desktop.Shortcuts;

public static partial class AppShortcuts
{
    /// <summary>Bound in ResponseView (focus inside the response pane).</summary>
    public static readonly Shortcut[] Response =
    [
        new("Ctrl+F", "Find in the response body", "Response"),
        new("Ctrl+Shift+F", "JSONPath filter", "Response"),
        new("Ctrl+Alt+1", "Body: Pretty", "Response"),
        new("Ctrl+Alt+2", "Body: Raw", "Response"),
        new("Ctrl+Alt+3", "Body: Tree", "Response"),
        new("Ctrl+Alt+4", "Body: Preview", "Response"),
        new("Ctrl+Shift+H", "Response history", "Response"),
        new("Ctrl+Shift+Y", "Copy response body", "Response"),
    ];
}
