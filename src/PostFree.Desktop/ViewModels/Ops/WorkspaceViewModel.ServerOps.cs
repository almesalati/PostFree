using PostFree.Core.ServerOps;
using PostFree.Core.Ssh;

namespace PostFree.Desktop.ViewModels;

/// <summary>Server management and remote logs over SSH: a server tab per host, log views, and their host menu entries.</summary>
public sealed partial class WorkspaceViewModel
{
    /// <summary>Host action ids: the server tab and the log view.</summary>
    public const string ManageServerAction = "server", RemoteLogsAction = "logs";

    /// <summary>Adds Manage server and Logs to the host menu (app start; registering again replaces them).</summary>
    public static void RegisterServerActions()
    {
        HostActions.Register(new HostAction(ManageServerAction, "Manage server", "Server", h => h.Protocols.Ssh,
            (ws, h) => { ws.OpenServer(h); return Task.CompletedTask; }, Order: 30));
        HostActions.Register(new HostAction(RemoteLogsAction, "Logs", "TextBulletListSquare", h => h.Protocols.Ssh && h.Os is not HostOs.Windows,
            (ws, h) => { ws.OpenRemoteLogs(h); return Task.CompletedTask; }, Order: 31));
    }

    /// <summary>Tests: commands go to this instead of SSH.</summary>
    internal Func<HostModel, IRemoteExec>? RemoteExecOverride { get; set; }

    /// <summary>Commands on <paramref name="host"/> over its pooled SSH connection (the host as it is when each command starts).</summary>
    public IRemoteExec RemoteExec(HostModel host) =>
        RemoteExecOverride?.Invoke(host) ?? new SshRemoteExec(Hosts.Connections, () => Hosts.Target(Hosts.Tree.Find(host.Id) ?? host));

    /// <summary>The host's server tab: one per host; opening it again focuses it.</summary>
    public ServerTabViewModel OpenServer(HostModel host)
    {
        var tab = Tabs.OfType<ServerTabViewModel>().FirstOrDefault(t => t.Host.Id == host.Id);
        if (tab is null) Tabs.Add(tab = new ServerTabViewModel(this, host, RemoteExec(host)));
        SelectedTab = tab;
        return tab;
    }

    /// <summary>
    /// A log view of <paramref name="host"/>: its journal (focusing the host's open log view, if any), or <paramref name="query"/>
    /// (a file, a container) in a new one.
    /// </summary>
    public RemoteLogsTabViewModel OpenRemoteLogs(HostModel host, LogQuery? query = null, bool sudo = false)
    {
        var tab = query is null ? Tabs.OfType<RemoteLogsTabViewModel>().FirstOrDefault(t => t.Sources.Count > 0 && t.Sources[0].Host.Id == host.Id) : null;
        if (tab is null)
        {
            Tabs.Add(tab = new RemoteLogsTabViewModel(this));
            tab.AddAndStart(host, query ?? new LogQuery(), sudo);
        }
        SelectedTab = tab;
        return tab;
    }
}
