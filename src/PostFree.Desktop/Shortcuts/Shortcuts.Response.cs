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
    public static readonly Shortcut ResponseVisualize = new("Ctrl+Alt+5", "Body: Visualize", ResponseArea);
    /// <summary>While an HTML preview (Preview or Visualize) has focus; they shadow the window's zoom there.</summary>
    public static readonly Shortcut PreviewZoomIn = new("Ctrl+=", "Preview: zoom in", ResponseArea);
    public static readonly Shortcut PreviewZoomOut = new("Ctrl+-", "Preview: zoom out", ResponseArea);
    public static readonly Shortcut PreviewZoomReset = new("Ctrl+0", "Preview: actual size", ResponseArea);
    public static readonly Shortcut ResponseHistory = new("Ctrl+Shift+H", "Response history", ResponseArea);
    public static readonly Shortcut ResponseCopyBody = new("Ctrl+Shift+Y", "Copy response body", ResponseArea);

    /// <summary>Bound in ResponseView (focus inside the response pane); the Preview zoom keys in HtmlPreview.</summary>
    public static readonly Shortcut[] Response =
        [ResponseFind, ResponseFilter, ResponsePretty, ResponseRaw, ResponseTree, ResponsePreview, ResponseVisualize, ResponseHistory, ResponseCopyBody,
            PreviewZoomIn, PreviewZoomOut, PreviewZoomReset];
}
