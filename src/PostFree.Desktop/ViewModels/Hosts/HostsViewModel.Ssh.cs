using System.IO;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Ssh;
using PostFree.Core.Terminal;

namespace PostFree.Desktop.ViewModels;

/// <summary>The SSH features of a host: a terminal (any number per host, on its pooled connection) and the SFTP file explorer.</summary>
public sealed partial class HostsViewModel
{
    /// <summary>Registers Open terminal and Files in the hosts' menu (idempotent: by id).</summary>
    public static void RegisterSshActions()
    {
        HostActions.Register(new HostAction(HostActions.Terminal, "Open terminal", "WindowConsole", h => h.Protocols.Ssh,
            (ws, h) => { ws.Hosts.OpenTerminal(h); return Task.CompletedTask; }, Order: 0));
        HostActions.Register(new HostAction(HostActions.Files, "Files (SFTP)", "FolderOpen", h => h.Protocols.Ssh,
            (ws, h) => { ws.Hosts.OpenFiles(h); return Task.CompletedTask; }, Order: 1));
    }

    /// <summary>
    /// A terminal tab on <paramref name="host"/>: a shell on its pooled connection (several tabs share it), titled with the host's name.
    /// The target is read again (UI thread) at each start, so Restart picks up an edited host or another environment.
    /// <paramref name="command"/> runs in place of the shell once it starts (<c>exec</c>: the tab ends with it), such as a Proxmox
    /// node's <c>pct enter 101</c>.
    /// </summary>
    public TerminalTabViewModel OpenTerminal(HostModel host, string? command = null, string? title = null)
    {
        var id = host.Id;
        return Owner.OpenTerminal(title ?? host.Name, size =>
        {
            SshTarget? target = null;
            Ui.InvokeAsync(() => target = Target(Tree.Find(id) ?? host)).GetAwaiter().GetResult(); // a pool thread: waiting is fine
            try
            {
                var shell = SshShellConnection.OpenAsync(Connections, target!, size).GetAwaiter().GetResult();
                if (command is { Length: > 0 }) shell.Write(System.Text.Encoding.UTF8.GetBytes($"exec {command}\n"));
                return shell;
            }
            catch (Exception ex) when (SshConnections.IsConnectError(ex)) { throw new IOException(SshConnections.Describe(ex), ex); }
        });
    }

    /// <summary>One terminal tab per host (the multi-selection's Open terminals).</summary>
    public void OpenTerminals(IReadOnlyList<HostModel> hosts)
    {
        foreach (var h in hosts.Where(h => h.Protocols.Ssh))
        {
            OpenTerminal(h);
            MarkUsed(h);
        }
    }

    /// <summary>The host's file explorer tab (one per host: selected again when it is open).</summary>
    public SftpTabViewModel OpenFiles(HostModel host)
    {
        if (Owner.Tabs.OfType<SftpTabViewModel>().FirstOrDefault(t => t.HostId == host.Id) is { } open)
        {
            Owner.SelectedTab = open;
            return open;
        }
        var id = host.Id;
        var tab = new SftpTabViewModel(Owner, host.Name, id, async ct =>
        {
            var target = Target(Tree.Find(id) ?? host); // called on the UI thread
            return await SftpRemoteFiles.OpenAsync(Connections, target, ct);
        });
        Owner.Tabs.Add(tab);
        Owner.SelectedTab = tab;
        return tab;
    }

    /// <summary>A broadcast tab for <paramref name="hosts"/>, its command box filled with <paramref name="command"/>.</summary>
    public BroadcastTabViewModel OpenBroadcast(IReadOnlyList<HostModel> hosts, string? command = null)
    {
        var tab = new BroadcastTabViewModel(Owner, this, [.. hosts.Where(h => h.Protocols.Ssh)], command);
        Owner.Tabs.Add(tab);
        Owner.SelectedTab = tab;
        return tab;
    }

    [RelayCommand] void OpenTerminalsForSelection() => OpenTerminals(SelectedHosts());

    /// <summary>A broadcast on the selection's SSH hosts; with none (remote desktop only), no empty tab.</summary>
    [RelayCommand]
    void BroadcastToSelection(HostSnippet? snippet)
    {
        var hosts = SelectedHosts();
        if (hosts.Any(h => h.Protocols.Ssh)) OpenBroadcast(hosts, snippet?.Command);
    }

    /// <summary>Every host with a label or in an environment (a chip's menu).</summary>
    [RelayCommand]
    void BroadcastToChip(FilterChip? chip)
    {
        if (chip is null) return;
        OpenBroadcast([.. Hosts.Where(h => chip.IsEnvironment
            ? string.Equals(h.Environment, chip.Name, StringComparison.OrdinalIgnoreCase)
            : h.Labels.Contains(chip.Name, StringComparer.OrdinalIgnoreCase))]);
    }
}
