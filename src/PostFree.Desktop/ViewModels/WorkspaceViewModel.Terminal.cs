using PostFree.Core.Terminal;

namespace PostFree.Desktop.ViewModels;

/// <summary>Terminal tabs: any number per workspace, each with its own shell.</summary>
public sealed partial class WorkspaceViewModel
{
    /// <summary>
    /// Opens and selects a terminal tab titled <paramref name="name"/> on the connection <paramref name="connect"/> makes. It is called
    /// off the UI thread with the view's grid size once the tab is laid out, and again on Restart; exceptions show in the tab.
    /// </summary>
    public TerminalTabViewModel OpenTerminal(string name, Func<TerminalSize, ITerminalConnection> connect)
    {
        var tab = new TerminalTabViewModel(this, name, connect, AppSettings.Current?.Terminal.Scrollback ?? 10_000);
        Tabs.Add(tab);
        SelectedTab = tab;
        return tab;
    }

    /// <summary>A local shell started in the workspace folder.</summary>
    public TerminalTabViewModel OpenLocalTerminal(ShellProfile profile)
    {
        var root = Workspace.Root;
        return OpenTerminal(profile.Name, size => LocalPty.Start(profile, root, size));
    }
}
