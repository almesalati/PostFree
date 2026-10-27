namespace PostFree.Desktop.Shortcuts;

// Bound in Views/RequestView.xaml (+ RequestView.xaml.cs for Ctrl+L), WebSocketView.xaml, GrpcView.xaml, CodeEditor.Editing.cs
// (script steps) ScriptStagesView.axaml.cs and (key-value rows: the row check box) KeyValueGrid.axaml.
public static partial class AppShortcuts
{
    const string RequestArea = "Request";

    public static readonly Shortcut[] Request =
    [
        new("Ctrl+Enter", "Send request (WebSocket: connect / send message; gRPC: invoke / send)", RequestArea),
        new("Esc", "Cancel the running request", RequestArea),
        new("Ctrl+S", "Save request", RequestArea),
        new("Ctrl+L", "Focus the URL", RequestArea),
        new("Ctrl+Alt+1…7", "Params, Headers, Body, Auth, Scripts, Settings, Examples", RequestArea),
        new("Ctrl+Alt+F", "Beautify JSON body", RequestArea),
        new("Ctrl+Alt+C", "Show / hide the code snippet panel", RequestArea),
        new("Ctrl+Shift+C", "Copy request as cURL", RequestArea),
        new("Ctrl+Alt+L", "Response below / beside the request", RequestArea),
        new("Ctrl+F / Ctrl+H", "Find / replace in an editor", RequestArea),
        new("Ctrl+Space", "Suggestions: header names and values; in scripts pm.*, variables and response fields", RequestArea),
        new("Alt+Up / Alt+Down", "Move the selected script step up / down", RequestArea),
        new("Insert", "Add a script step after the selected one", RequestArea),
        new("Del", "Delete the selected script step", RequestArea),
        new("F2", "Rename the selected script step", RequestArea),
        new("Space", "Enable / disable the selected script step", RequestArea),
        new("Space", "Enable / disable a params, headers, form or variables row (on its check box; Shift+Tab from the key)", RequestArea),
    ];
}
