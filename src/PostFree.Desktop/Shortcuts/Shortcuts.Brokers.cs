namespace PostFree.Desktop.Shortcuts;

// Message brokers: the pane in the shell registry; the lists use the results grid's keys (Shortcuts.Sql.cs).
public static partial class AppShortcuts
{
    public static readonly Shortcut Brokers = new("Ctrl+Alt+M", "Message brokers", "Workspace");

    public static readonly Shortcut[] BrokerKeys =
    [
        Brokers,
        new("Enter", "Broker lists: open the selected queue, exchange, connection, channel or node", "Message brokers") { Fixed = true },
        new("F5", "Broker tab: refresh now", "Message brokers") { Fixed = true },
    ];
}
