using PostFree.Core.Rdp;
using PostFree.Core.Ssh;
using RdpSettings = PostFree.Core.Rdp.RdpSettings;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Remote desktop from a saved host: the "Remote desktop" host action (hosts with an rdp entry) and "Enable remote desktop…" (Windows
/// hosts without one). Settings come from the host file (<see cref="RdpHost.Settings"/>), the password from local state (asked once
/// when missing, remembered on request). Behind jump hosts the session goes through a local SSH tunnel to the RDP port, listed in the
/// pane's Tunnels while it runs and stopped when the session tab closes.
/// </summary>
public sealed partial class HostsViewModel
{
    /// <summary>The host's remote desktop password in local state (next to the SSH <c>password</c>).</summary>
    internal const string RdpPasswordKey = "rdpPassword";

    readonly Dictionary<Guid, RdpTabViewModel> _rdpTabs = [];

    /// <summary>Starts the tunnel to the RDP port (tests replace it): the forward and its local port.</summary>
    internal Func<SshTarget, HostTunnel, CancellationToken, Task<(IDisposable Tunnel, int Port)>> StartRdpTunnel
    {
        get => field ??= StartRdpTunnelAsync;
        set;
    }

    /// <summary>The two remote desktop actions of the Hosts pane (app start; idempotent).</summary>
    public static void RegisterRemoteDesktop()
    {
        HostActions.Register(new HostAction(HostActions.RemoteDesktop, "Remote desktop", "Desktop", h => h.Protocols.Rdp is not null,
            (ws, h) => ws.Hosts.OpenRemoteDesktopAsync(h), Order: 20));
        HostActions.Register(new HostAction("rdp-enable", "Enable remote desktop…", "Desktop", h => h.Protocols.Rdp is null && h.Os == HostOs.Windows,
            (ws, h) => ws.Hosts.EditHostAsync(h, Real(h.Group), enableRdp: true), Order: 90));
    }

    async Task<(IDisposable, int)> StartRdpTunnelAsync(SshTarget via, HostTunnel spec, CancellationToken ct)
    {
        var tunnel = await Connections.StartTunnelAsync(via, spec, ct);
        return (tunnel, tunnel.BoundPort);
    }

    /// <summary>Opens the host's remote desktop (a tab on Windows; the installed client elsewhere). UI thread.</summary>
    /// <exception cref="InvalidOperationException">A jump host is missing or the chain loops.</exception>
    public async Task OpenRemoteDesktopAsync(HostModel host)
    {
        if (RdpHost.Settings(host, Variables().Resolve) is not { } settings) return;
        if (_rdpTabs.TryGetValue(host.Id, out var open) && Owner.Tabs.Contains(open) && !open.CanConnect)
        {
            Owner.SelectedTab = open; // its session still runs
            return;
        }
        if (await RdpPasswordAsync(host, settings) is not { } password) return;

        ActiveTunnel? active = null;
        if (host.JumpHosts.Count > 0)
        {
            var via = Target(host).Jump!;
            active = new ActiveTunnel(host, RdpHost.Tunnel(settings));
            Tunnels.Add(active);
            HasTunnels = true;
            try
            {
                var (tunnel, port) = await StartRdpTunnel(via, active.Spec, active.Cancel.Token);
                active.Started(tunnel, port);
                if (tunnel is SshTunnel ssh)
                {
                    ssh.Failed += ex => Ui.Post(() => active.Fail(SshConnections.Describe(ex)));
                    ssh.ForwardFailed += ex => Ui.Post(() => active.Note(SshConnections.Describe(ex)));
                }
                settings = RdpHost.ThroughTunnel(settings, port);
            }
            catch (Exception ex) when (SshConnections.IsConnectError(ex))
            {
                active.Fail(SshConnections.Describe(ex));
                throw;
            }
        }
        var tab = await Owner.OpenRemoteDesktopAsync(settings, password.Length == 0 ? null : password, remember: active is null);
        if (tab is not null)
        {
            tab.Title = host.Name;
            _rdpTabs[host.Id] = tab;
            if (active is not null) tab.Closed += () => StopTunnel(active);
        }
        // NOTE: off Windows the external client isn't tracked, so its tunnel runs until it is stopped in the Tunnels list or the
        // workspace closes. Watching the client process (FreeRDP) would stop it with the session.
        else if (active is not null && OperatingSystem.IsWindows()) StopTunnel(active); // refused before a tab opened
    }

    /// <summary>The saved password, or the one asked for now ("" for none: the client asks); null when cancelled.</summary>
    async Task<string?> RdpPasswordAsync(HostModel host, RdpSettings settings)
    {
        if (Secret(host, RdpPasswordKey) is { } saved) return saved;
        var form = new BrokerFormViewModel($"Remote desktop · {host.Name}", "Connect",
            $"Sign in to {settings.Name} as {(settings.User is null ? "(asked by the server)" : (settings.Domain is null ? "" : settings.Domain + "\\") + settings.User)}.");
        form.Add(BrokerField.Password("Password", "", "Empty: the remote computer asks"));
        form.Add(BrokerField.Check("Remember the password", false, "On this computer only (protected by the OS keyring), never in the host file"));
        if (await Ui.ShowDialogAsync(form) != true) return null;
        var password = form.Value("Password");
        if (form.Checked("Remember the password") && password.Length > 0) SetSecret(host.Id, RdpPasswordKey, password);
        return password;
    }

    /// <summary>Test connection of a host with remote desktop only: does the RDP port answer.</summary>
    async Task TestRdpPortAsync(HostModel host)
    {
        if (RdpHost.Settings(host, Variables().Resolve) is not { } s) return;
        if (host.JumpHosts.Count > 0)
        {
            _ = Ui.AlertAsync(host.Name, "Behind a jump host: open the remote desktop to test it.");
            return;
        }
        var up = await SshConnections.ProbeAsync(s.Host, s.Port, TimeSpan.FromSeconds(5));
        if (up) MarkUsed(host);
        _ = Ui.AlertAsync(host.Name, up ? $"The remote desktop port {s.Address} answers." : $"No answer on {s.Host}:{s.Port}.");
    }
}
