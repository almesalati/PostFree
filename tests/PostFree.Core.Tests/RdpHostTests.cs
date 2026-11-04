using PostFree.Core.Rdp;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using RdpSettings = PostFree.Core.Rdp.RdpSettings;

namespace PostFree.Core.Tests;

/// <summary>Remote desktop to a saved host: the session settings from the host file, the tunnel spec, and the host file staying lean.</summary>
public sealed class RdpHostTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-rdphost-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void Settings_come_from_the_host_with_defaults_for_what_it_leaves_out()
    {
        Assert.Null(RdpHost.Settings(new HostModel { Address = "h" }));

        var plain = RdpHost.Settings(new HostModel { Address = " win1.corp ", User = "deploy", Protocols = new() { Ssh = false, Rdp = new() } })!;
        Assert.Equal(new RdpSettings { Host = "win1.corp", User = "deploy" }, plain); // the SSH user, port 3389, fit, clipboard on
        Assert.Null(plain.Validate());

        var vars = new Dictionary<string, string> { ["{{winHost}}"] = "10.0.0.9", ["{{gw}}"] = "gw.corp" };
        var full = RdpHost.Settings(new HostModel
        {
            Address = "{{winHost}}", User = "ssh-user",
            Protocols = new()
            {
                Rdp = new()
                {
                    Port = 3390, User = "admin", Domain = "CORP", Display = RdpDisplay.Fixed, Width = 1600, Height = 900, Gateway = "{{gw}}",
                    Clipboard = false, Drives = true, Admin = true,
                },
            },
        }, s => vars.GetValueOrDefault(s, s))!;
        Assert.Equal(("10.0.0.9", 3390, "admin", "CORP"), (full.Host, full.Port, full.User, full.Domain));
        Assert.Equal((RdpDisplay.Fixed, 1600, 900, false), (full.Display, full.Width, full.Height, full.MultiMonitor));
        Assert.Equal(("gw.corp", RdpGateway.Always), (full.GatewayHost, full.Gateway));
        Assert.Equal((false, true, true), (full.Clipboard, full.Drives, full.Admin));
        Assert.Equal("admin@10.0.0.9:3390", full.Name);

        // Behind jump hosts: a forward from any free local port to the RDP port, and the session pointed at it.
        var tunnel = RdpHost.Tunnel(full);
        Assert.Equal((TunnelKind.Local, 0, "10.0.0.9", 3390), (tunnel.Kind, tunnel.BindPort, tunnel.TargetHost, tunnel.TargetPort));
        Assert.Null(tunnel.BindAddress); // 127.0.0.1
        var through = RdpHost.ThroughTunnel(full, 51000);
        Assert.Equal(("127.0.0.1", 51000, "admin", RdpDisplay.Fixed), (through.Host, through.Port, through.User, through.Display));
    }

    /// <summary>
    /// Against a real server (<c>PF_SSH_HOST=host:port PF_SSH_USER=u PF_SSH_PASSWORD=p … --filter-class "*RdpHostTests" -- --explicit only</c>):
    /// the tunnel a host behind that jump host gets, to the jump host's own 127.0.0.1:22 standing in for an RDP port, accepts connections
    /// while it runs and stops listening once disposed (the session tab closing).
    /// </summary>
    [Fact(Explicit = true)]
    public async Task Live_jump_host_tunnel_opens_and_closes()
    {
        var ct = TestContext.Current.CancellationToken;
        var hostPort = Environment.GetEnvironmentVariable("PF_SSH_HOST") ?? "127.0.0.1:2222";
        var (address, port) = (hostPort.Split(':')[0], int.Parse(hostPort.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture));
        var jump = new SshTarget(Guid.NewGuid(), "jump", address, port, Environment.GetEnvironmentVariable("PF_SSH_USER") ?? "test",
            SshAuthKind.Password, null, Environment.GetEnvironmentVariable("PF_SSH_PASSWORD") ?? "test", null, null);
        Directory.CreateDirectory(_root);
        using var pool = new SshConnections(KnownHosts.ForWorkspace(_root)) { ConfirmHostKey = _ => Task.FromResult(true) };

        var settings = RdpHost.Settings(new HostModel { Address = "127.0.0.1", Protocols = new() { Rdp = new() { Port = 22 } } })!;
        var tunnel = await pool.StartTunnelAsync(jump, RdpHost.Tunnel(settings), ct);
        var local = RdpHost.ThroughTunnel(settings, tunnel.BoundPort);
        Assert.True(tunnel.IsRunning);
        Assert.True(await SshConnections.ProbeAsync(local.Host, local.Port, TimeSpan.FromSeconds(5), ct));
        await Task.Run(tunnel.Dispose, ct);
        Assert.False(tunnel.IsRunning);
        Assert.False(await SshConnections.ProbeAsync(local.Host, local.Port, TimeSpan.FromSeconds(2), ct));
    }

    [Fact]
    public void Display_options_are_saved_in_the_host_file_and_nothing_secret()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var host = new HostModel
        {
            Id = Guid.Parse("11111111-0000-0000-0000-000000000001"), Name = "win1", Address = "10.0.0.9",
            Protocols = new() { Ssh = false, Rdp = new() { User = "admin", Display = RdpDisplay.FullScreen, MultiMonitor = true, Drives = true } },
        };
        store.Save(host, store.HostsPath);
        var text = File.ReadAllText(host.Path);
        Assert.Contains("""
              "protocols": {
                "ssh": false,
                "rdp": {
                  "user": "admin",
                  "display": "FullScreen",
                  "multiMonitor": true,
                  "drives": true
                }
              },
            """.ReplaceLineEndings("\n"), text, StringComparison.Ordinal);
        var back = store.LoadHosts().Find(host.Id)!;
        Assert.Equal(RdpDisplay.FullScreen, RdpHost.Settings(back)!.Display);
        Assert.True(RdpHost.Settings(back)!.MultiMonitor);
    }
}
