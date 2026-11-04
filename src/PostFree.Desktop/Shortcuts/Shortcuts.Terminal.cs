namespace PostFree.Desktop.Shortcuts;

// Terminal tabs: New terminal in the shell registry. Inside a terminal, Ctrl+letter keys go to the shell, so the terminal's own keys
// use Ctrl+Shift (Cmd on macOS); TerminalView handles them. App shortcuts with Ctrl+Shift, Ctrl+1…9, Ctrl+Tab and Ctrl+PageUp/PageDown still work.
public static partial class AppShortcuts
{
    public static readonly Shortcut NewTerminal = new("Ctrl+Shift+`", "New terminal", "Workspace");
    public static readonly Shortcut TerminalCopy = new("Ctrl+Shift+C, Ctrl+Insert", "Terminal: copy the selection (Ctrl+C too, while text is selected)", "Terminal") { Fixed = true };
    public static readonly Shortcut TerminalPaste = new("Ctrl+Shift+V, Shift+Insert", "Terminal: paste (Ctrl+V too on Windows)", "Terminal") { Fixed = true };
    public static readonly Shortcut TerminalFind = new("Ctrl+Shift+F", "Terminal: find in the output and history (Enter / Shift+Enter: next / previous)", "Terminal") { Fixed = true };
    public static readonly Shortcut TerminalSelectAll = new("Ctrl+Shift+A", "Terminal: select all", "Terminal") { Fixed = true };

    public static readonly Shortcut[] TerminalKeys =
    [
        NewTerminal, TerminalCopy, TerminalPaste, TerminalFind, TerminalSelectAll,
        new("Shift+PageUp, Shift+PageDown", "Terminal: scroll the history a page (also the wheel)", "Terminal") { Fixed = true },
        new("Ctrl+=, Ctrl+-, Ctrl+0", "Terminal: text size (also Ctrl+wheel)", "Terminal") { Fixed = true },
        new("Ctrl+Click", "Terminal: open the link under the pointer", "Terminal") { Fixed = true },
        new("Shift+Drag", "Terminal: select text while a program uses the mouse", "Terminal") { Fixed = true },
    ];
}
