using PostFree.Core.Ssh;

namespace PostFree.Core.Rdp;

/// <summary>Remote desktop to a saved host (Remote hosts pane): its session settings, and the SSH tunnel through its jump hosts.</summary>
public static class RdpHost
{
    /// <summary>
    /// The session settings of <paramref name="host"/> (null when it has no remote desktop): its address, the RDP port, user (else the
    /// SSH user) and domain, and the display options saved with the host. <c>{{variables}}</c> go through <paramref name="resolve"/>.
    /// </summary>
    public static RdpSettings? Settings(HostModel host, Func<string, string>? resolve = null)
    {
        if (host.Protocols.Rdp is not { } r) return null;
        resolve ??= s => s;
        static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        var gateway = Blank(r.Gateway is null ? null : resolve(r.Gateway));
        return new RdpSettings
        {
            Host = resolve(host.Address).Trim(),
            Port = r.Port ?? RdpSettings.DefaultPort,
            User = Blank(resolve(r.User ?? host.User ?? "")),
            Domain = Blank(r.Domain is null ? null : resolve(r.Domain)),
            Display = r.Display ?? RdpDisplay.FitToTab,
            Width = r.Width ?? 1920,
            Height = r.Height ?? 1080,
            MultiMonitor = r.MultiMonitor ?? false,
            GatewayHost = gateway,
            Gateway = gateway is null ? RdpGateway.None : RdpGateway.Always,
            Clipboard = r.Clipboard ?? true,
            Drives = r.Drives ?? false,
            Admin = r.Admin ?? false,
        };
    }

    /// <summary>A local forward from a free port here (127.0.0.1) to the session's host and port, for a host behind jump hosts.</summary>
    public static HostTunnel Tunnel(RdpSettings settings) =>
        new() { Name = "Remote desktop", Kind = TunnelKind.Local, BindPort = 0, TargetHost = settings.Host, TargetPort = settings.Port };

    /// <summary>The settings pointed at the tunnel's local end.</summary>
    public static RdpSettings ThroughTunnel(RdpSettings settings, int localPort) => settings with { Host = "127.0.0.1", Port = localPort };
}
