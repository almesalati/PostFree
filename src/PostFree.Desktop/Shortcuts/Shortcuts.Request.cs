namespace PostFree.Desktop.Shortcuts;

// Bound in Views/RequestView.axaml (Http, GraphQL, Sse; + RequestView.axaml.cs for Ctrl+L), WebSocketView.axaml, GrpcView.axaml, SocketIoView.axaml, MqttView.axaml, CodeEditor.Editing.cs
// (script steps) ScriptStagesView.axaml.cs and (key-value rows: the row check box) KeyValueGrid.axaml.
public static partial class AppShortcuts
{
    const string RequestArea = "Request";

    public static readonly Shortcut SendRequest = new("Ctrl+Enter", "Send request (WebSocket: connect / send message; gRPC: invoke / send; SSE: connect; Socket.IO: connect / emit; MQTT: connect / publish)", RequestArea);
    public static readonly Shortcut CancelRequest = new("Esc", "Cancel the running request (SSE, Socket.IO, MQTT: the connect)", RequestArea);
    public static readonly Shortcut SaveRequest = new("Ctrl+S", "Save request", RequestArea);
    public static readonly Shortcut FocusUrl = new("Ctrl+L", "Focus the URL", RequestArea);
    public static readonly Shortcut Beautify = new("Ctrl+Alt+F", "Beautify JSON body", RequestArea);
    public static readonly Shortcut ToggleCode = new("Ctrl+Alt+C", "Show / hide the code snippet panel", RequestArea);
    public static readonly Shortcut CopyAsCurl = new("Ctrl+Shift+C", "Copy request as cURL", RequestArea);
    public static readonly Shortcut ToggleResponseLayout = new("Ctrl+Alt+L", "Response below / beside the request", RequestArea);
    public static readonly Shortcut AddStep = new("Insert", "Add a script step after the selected one", RequestArea);
    public static readonly Shortcut DeleteStep = new("Del", "Delete the selected script step", RequestArea);
    public static readonly Shortcut RenameStep = new("F2", "Rename the selected script step", RequestArea);
    public static readonly Shortcut ToggleStep = new("Space", "Enable / disable the selected script step", RequestArea);

    public static readonly Shortcut[] Request =
    [
        SendRequest,
        CancelRequest,
        SaveRequest,
        FocusUrl,
        new("Ctrl+Alt+1…7", "Params, Headers, Body, Auth, Scripts, Settings, Examples", RequestArea) { Fixed = true },
        Beautify,
        ToggleCode,
        CopyAsCurl,
        ToggleResponseLayout,
        new("Ctrl+F / Ctrl+H", "Find / replace in an editor", RequestArea) { Fixed = true },
        // Physical Ctrl on macOS too (Cmd+Space is Spotlight), so it is not a "Ctrl means Cmd" table entry.
        new("Ctrl+Space", "Suggestions: header names and values; in scripts pf.*, variables and response fields", RequestArea) { Fixed = true },
        new("Alt+Up / Alt+Down", "Move the selected script step up / down", RequestArea) { Fixed = true },
        AddStep,
        DeleteStep,
        RenameStep,
        ToggleStep,
        new("Space", "Enable / disable a params, headers, form or variables row (on its check box; Shift+Tab from the key)", RequestArea) { Fixed = true },
        new("Up / Down", "Same cell of the row above / below in a params, headers, form or variables grid", RequestArea) { Fixed = true },
        new("Ctrl+F / Ctrl+H", "Search / replace in environment, globals and collection variables (Esc clears the search)", RequestArea) { Fixed = true },
    ];
}
