using PostFree.Core.Infra;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;

namespace PostFree.Core.Tests;

/// <summary>Remote hosts: the pinned hosts/ format, ssh_config and inventory import, trust-on-first-use host keys, and how a host resolves to a target.</summary>
public sealed class HostsTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-hosts-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void Files_are_pinned_lf_and_round_trip()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var group = new HostGroup { Id = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"), Name = "Production" };
        store.Save(group, store.HostsPath);
        var bastion = new HostModel { Id = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002"), Name = "bastion", Address = "bastion.example.com", Auth = SshAuthKind.DefaultKeys };
        store.Save(bastion, store.HostsPath);
        var web = new HostModel
        {
            Id = Guid.Parse("11111111-2222-3333-4444-555555555555"), Name = "web1", Address = "10.0.0.5", Port = 2222, User = "deploy",
            Auth = SshAuthKind.PrivateKey, KeyPath = "~/.ssh/id_ed25519", JumpHosts = [bastion.Id], Labels = ["web", "nginx"],
            Environment = "prod", Description = "Front end", Os = HostOs.Linux, InfraItemId = Guid.Parse("99999999-0000-0000-0000-000000000000"),
            Tunnels = [new HostTunnel { Id = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001"), Name = "db", BindPort = 5433, TargetHost = "db", TargetPort = 5432 }],
            Protocols = new HostProtocols { Rdp = new RdpSettings { User = "admin", Domain = "CORP" } },
            Source = "pve:11111111222233334444555555555555:101",
        };
        store.Save(web, group.Path);
        store.Save(new HostLabels { Colors = { ["web"] = 3, ["db"] = 5 } });

        Assert.Equal(Path.Combine(_root, "hosts", "Production", "web1.host.json"), web.Path);
        Assert.Equal("""
            {
              "id": "11111111-2222-3333-4444-555555555555",
              "name": "web1",
              "address": "10.0.0.5",
              "port": 2222,
              "user": "deploy",
              "auth": "PrivateKey",
              "keyPath": "~/.ssh/id_ed25519",
              "jumpHosts": [
                "aaaaaaaa-0000-0000-0000-000000000002"
              ],
              "labels": [
                "web",
                "nginx"
              ],
              "environment": "prod",
              "description": "Front end",
              "os": "Linux",
              "infraItemId": "99999999-0000-0000-0000-000000000000",
              "tunnels": [
                {
                  "id": "bbbbbbbb-0000-0000-0000-000000000001",
                  "name": "db",
                  "kind": "Local",
                  "bindPort": 5433,
                  "targetHost": "db",
                  "targetPort": 5432
                }
              ],
              "protocols": {
                "ssh": true,
                "rdp": {
                  "user": "admin",
                  "domain": "CORP"
                }
              },
              "seq": 0,
              "source": "pve:11111111222233334444555555555555:101"
            }

            """.ReplaceLineEndings("\n"), File.ReadAllText(web.Path));
        Assert.Equal("""
            {
              "colors": {
                "db": 5,
                "web": 3
              }
            }

            """.ReplaceLineEndings("\n"), File.ReadAllText(Path.Combine(store.HostsPath, "labels.json")));
        Assert.Equal("""
            {
              "id": "aaaaaaaa-0000-0000-0000-000000000001",
              "name": "Production",
              "seq": 0
            }

            """.ReplaceLineEndings("\n"), File.ReadAllText(Path.Combine(group.Path, "group.json")));

        var tree = store.LoadHosts();
        Assert.Empty(tree.Notices);
        var read = Assert.Single(Assert.Single(tree.Root.Groups).Hosts);

        // Folder defaults come after the existing properties, in this order; a folder without any keeps the three lines above.
        var staging = new HostGroup
        {
            Id = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003"), Name = "Staging", Seq = 1,
            Defaults = new HostDefaults
            {
                User = "deploy", Port = 2222, Auth = SshAuthKind.PrivateKey, KeyPath = "~/.ssh/staging", JumpHosts = [bastion.Id],
                Environment = "staging", Labels = ["web", "nginx"],
            },
        };
        store.Save(staging, store.HostsPath);
        Assert.Equal("""
            {
              "id": "aaaaaaaa-0000-0000-0000-000000000003",
              "name": "Staging",
              "seq": 1,
              "defaults": {
                "user": "deploy",
                "port": 2222,
                "auth": "PrivateKey",
                "keyPath": "~/.ssh/staging",
                "jumpHosts": [
                  "aaaaaaaa-0000-0000-0000-000000000002"
                ],
                "environment": "staging",
                "labels": [
                  "web",
                  "nginx"
                ]
              }
            }

            """.ReplaceLineEndings("\n"), File.ReadAllText(Path.Combine(staging.Path, "group.json")));
        Assert.Equal(("deploy", SshAuthKind.PrivateKey), store.LoadHosts().AllGroups().Select(g => g.Defaults).OfType<HostDefaults>().Select(d => (d.User, d.Auth!.Value)).Single());
        store.DeleteHostItem(staging.Path);

        Assert.Equal((web.Id, "deploy@10.0.0.5:2222", "CORP", 5433), (read.Id, read.Summary, read.Protocols.Rdp?.Domain, read.Tunnels[0].BindPort));
        Assert.Equal(3, tree.ColorOf("web"));
        Assert.Equal(HostTree.DefaultColor("other"), tree.ColorOf("other"));
        Assert.InRange(HostTree.DefaultColor("other"), 1, 8);
        Assert.Same(read, tree.Find("WEB1"));

        read.Name = "web-1";
        store.Save(read, store.HostsPath); // rename and move to the top level
        Assert.Equal(["bastion.host.json", "web-1.host.json"], Directory.GetFiles(store.HostsPath, "*.host.json").Select(Path.GetFileName).Order());
        Assert.True(store.IsHostsPath(read.Path));
        Assert.False(store.IsHostsPath(store.HostsPath));
        store.DeleteHostItem(group.Path);
        Assert.Empty(store.LoadHosts().AllGroups());
    }

    [Fact]
    public void Damaged_and_duplicate_files_become_notices()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var host = new HostModel { Name = "one", Address = "h" };
        store.Save(host, store.HostsPath);
        File.Copy(host.Path, Path.Combine(store.HostsPath, "copy.host.json"));
        File.WriteAllText(Path.Combine(store.HostsPath, "bad.host.json"), "{ nope");

        var tree = store.LoadHosts();
        Assert.Single(tree.AllHosts());
        Assert.Equal(2, tree.Notices.Count);
    }

    [Fact]
    public void Ssh_config_applies_first_values_wildcards_and_proxy_jump()
    {
        var entries = HostImport.ParseSshConfig("""
            # global defaults come first
            User fallback

            Host bastion
                HostName bastion.example.com
                Port 2200

            Host web1 web2
                HostName %h.internal
                ProxyJump bastion
                IdentityFile ~/.ssh/web_key

            Host db
                HostName=10.0.0.9
                IdentityFile "~/.ssh/db key"
                ProxyJump ops@jump.example.com:2022,bastion

            Match host *.internal
                User ignored

            Host *.example.com !bastion
                Port 9

            Host *
                User everyone
                Port 22
            """);

        Assert.Equal(["bastion", "web1", "web2", "db"], entries.Select(e => e.Alias));
        var bastion = entries[0];
        Assert.Equal(("bastion.example.com", 2200, "fallback"), (bastion.HostName, bastion.Port, bastion.User));
        var web1 = entries[1];
        Assert.Equal(("web1.internal", 22, "fallback", "~/.ssh/web_key"), (web1.HostName, web1.Port, web1.User, web1.IdentityFile));
        Assert.Equal(["bastion"], web1.ProxyJump);
        Assert.Equal(["ops@jump.example.com:2022", "bastion"], entries[3].ProxyJump);
        Assert.Equal(("10.0.0.9", "fallback", "~/.ssh/db key"), (entries[3].HostName, entries[3].User, entries[3].IdentityFile)); // a global line wins over later blocks

        var existing = new HostModel { Name = "web2", Address = "already" };
        var hosts = HostImport.FromSshConfig(entries, [existing]);
        Assert.Equal(["bastion", "web1", "db", "ops@jump.example.com:2022"], hosts.Select(h => h.Name));
        var b = hosts[0];
        Assert.Equal((2200, SshAuthKind.DefaultKeys), (b.Port, b.Auth));
        var w = hosts[1];
        Assert.Equal((null, SshAuthKind.PrivateKey, "~/.ssh/web_key"), (w.Port, w.Auth, w.KeyPath));
        Assert.Equal([b.Id], w.JumpHosts);
        var jump = hosts[3];
        Assert.Equal(("ops", "jump.example.com", 2022), (jump.User, jump.Address, jump.Port));
        Assert.Equal([jump.Id, b.Id], hosts[2].JumpHosts);
    }

    [Fact]
    public void Infra_systems_and_servers_with_an_address_become_hosts_once()
    {
        var inventory = new InfraInventory();
        var vm = new SystemItem { Name = "app-vm", Kind = SystemKind.Vm, Os = "Ubuntu 24.04", Ips = ["10.1.0.4/24"], Tags = ["app"], Notes = "API" };
        var win = new SystemItem { Name = "ad", Os = "Windows Server 2022", Ips = ["10.1.0.2"] };
        var sw = new HardwareItem { Name = "core-sw", Kind = HardwareKind.Switch, Nics = [new Nic { Name = "mgmt", Ip = "10.1.0.254" }] };
        var ups = new HardwareItem { Name = "ups", Kind = HardwareKind.Ups, Nics = [new Nic { Name = "eth0", Ip = "10.1.0.250" }] };
        var noIp = new SystemItem { Name = "bare" };
        inventory.Items.AddRange([vm, win, sw, ups, noIp]);

        var hosts = HostImport.FromInfra(inventory, [new HostModel { Name = "linked", InfraItemId = win.Id }]);
        Assert.Equal(["app-vm", "core-sw"], hosts.Select(h => h.Name));
        Assert.Equal(("10.1.0.4", HostOs.Linux, vm.Id, "API"), (hosts[0].Address, hosts[0].Os, hosts[0].InfraItemId, hosts[0].Description));
        Assert.Equal(["app"], hosts[0].Labels);
        Assert.Equal(HostOs.Network, hosts[1].Os);

        var windows = HostImport.FromInfra(inventory, []).Single(h => h.Name == "ad");
        Assert.False(windows.Protocols.Ssh);
        Assert.NotNull(windows.Protocols.Rdp);
    }

    [Fact]
    public void Known_hosts_trust_on_first_use_and_flag_a_changed_key()
    {
        var known = KnownHosts.ForWorkspace(_root);
        var key = HostKeyInfo.FromBlob("Web1.example.com", 2222, Blob("ssh-ed25519", 1));
        Assert.Equal("ssh-ed25519", key.KeyType);
        Assert.StartsWith("SHA256:", key.Fingerprint);
        Assert.DoesNotContain("=", key.Fingerprint);
        Assert.Equal(HostKeyStatus.Unknown, known.Check(key));

        known.Trust(key);
        Assert.Equal(HostKeyStatus.Trusted, known.Check(key));
        Assert.Equal($"[web1.example.com]:2222 ssh-ed25519 {Convert.ToBase64String(key.Key)}\n", File.ReadAllText(Path.Combine(_root, ".postfree", "known_hosts")));

        // A fresh reader of the file agrees; another key of the same type is a change; another type is only unknown.
        var again = KnownHosts.ForWorkspace(_root);
        Assert.Equal(HostKeyStatus.Trusted, again.Check(key));
        var changed = HostKeyInfo.FromBlob("web1.example.com", 2222, Blob("ssh-ed25519", 2));
        Assert.Equal(HostKeyStatus.Changed, again.Check(changed));
        Assert.Equal(HostKeyStatus.Unknown, again.Check(HostKeyInfo.FromBlob("web1.example.com", 2222, Blob("ecdsa-sha2-nistp256", 3))));
        Assert.Equal(HostKeyStatus.Unknown, again.Check(HostKeyInfo.FromBlob("web1.example.com", 22, Blob("ssh-ed25519", 1))));

        again.Trust(changed); // replaces the old key
        Assert.Equal(HostKeyStatus.Trusted, again.Check(changed));
        Assert.Equal(HostKeyStatus.Changed, again.Check(key));
        Assert.Single(File.ReadAllLines(again.Path));

        again.Forget("web1.example.com", 2222);
        Assert.Equal(HostKeyStatus.Unknown, KnownHosts.ForWorkspace(_root).Check(changed));
    }

    static byte[] Blob(string type, byte fill)
    {
        var name = System.Text.Encoding.ASCII.GetBytes(type);
        return [0, 0, 0, (byte)name.Length, .. name, 0, 0, 0, 32, .. Enumerable.Repeat(fill, 32)];
    }

    [Fact]
    public void Target_resolves_variables_secrets_key_paths_and_the_jump_chain()
    {
        var first = new HostModel { Name = "edge", Address = "edge.example.com" };
        var bastion = new HostModel { Name = "bastion", Address = "{{bastion}}", User = "ops", JumpHosts = [first.Id] };
        var inner = new HostModel { Name = "inner", Address = "10.0.0.2" };
        var web = new HostModel { Name = "web", Address = "10.0.0.5", Auth = SshAuthKind.PrivateKey, KeyPath = "keys/web", JumpHosts = [bastion.Id, inner.Id] };
        var all = new[] { first, bastion, inner, web }.ToDictionary(h => h.Id);
        var target = SshTarget.From(web, id => all.GetValueOrDefault(id), h => (h == web ? "pw" : null, null), s => s.Replace("{{bastion}}", "b.example.com"), _root);

        Assert.Equal(("10.0.0.5", 22, Environment.UserName, "pw"), (target.Address, target.Port, target.User, target.Password));
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, "keys/web")), target.KeyPath);
        Assert.Equal("web via inner via bastion via edge", target.Route);
        Assert.Equal(("inner", "bastion", "edge"), (target.Jump!.Name, target.Jump.Jump!.Name, target.Jump.Jump.Jump!.Name));
        Assert.Equal(("b.example.com", "ops"), (target.Jump.Jump.Address, target.Jump.Jump.User));
        Assert.DoesNotContain("pw", target.ToString());
        Assert.Equal(target, SshTarget.From(web, id => all.GetValueOrDefault(id), h => (h == web ? "pw" : null, null), s => s.Replace("{{bastion}}", "b.example.com"), _root));
        Assert.EndsWith(Path.Combine(".ssh", "id_rsa"), SshTarget.ExpandPath("~/.ssh/id_rsa", _root));

        first.JumpHosts = [web.Id]; // a loop
        Assert.Throws<InvalidOperationException>(() => SshTarget.From(web, id => all.GetValueOrDefault(id), _ => (null, null)));
        Assert.Throws<InvalidOperationException>(() => SshTarget.From(new HostModel { Name = "x", JumpHosts = [Guid.NewGuid()] }, _ => null, _ => (null, null)));
    }

    [Fact]
    public async Task Probe_and_connect_fail_cleanly_without_a_server()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        Assert.True(await SshConnections.ProbeAsync("127.0.0.1", port, TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
        listener.Stop();
        Assert.False(await SshConnections.ProbeAsync("127.0.0.1", port, TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));

        using var pool = new SshConnections(KnownHosts.ForWorkspace(_root)) { Timeout = TimeSpan.FromSeconds(3) };
        var target = new SshTarget(Guid.NewGuid(), "nothing", "127.0.0.1", port, "u", SshAuthKind.Password, null, "p", null, null);
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => pool.ConnectAsync(target, TestContext.Current.CancellationToken));
        Assert.True(SshConnections.IsConnectError(ex), ex.ToString());
        Assert.NotEmpty(SshConnections.Describe(ex));
        Assert.Empty(pool.Connected);
    }

    /// <summary>
    /// Against a real server: <c>PF_SSH_HOST=host:port PF_SSH_USER=u PF_SSH_PASSWORD=p dotnet test --project tests/PostFree.Core.Tests
    /// --filter-class "*HostsTests" -- --explicit only</c>. Trusts the key on first use, runs a command (also streamed), pools the
    /// connection, and forwards a local port to the server's own SSH port.
    /// </summary>
    [Fact(Explicit = true)]
    public async Task Live_server_trust_exec_pool_and_tunnel()
    {
        var hostPort = Environment.GetEnvironmentVariable("PF_SSH_HOST") ?? "127.0.0.1:2222";
        var (host, port) = (hostPort.Split(':')[0], int.Parse(hostPort.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture));
        var target = new SshTarget(Guid.NewGuid(), "live", host, port, Environment.GetEnvironmentVariable("PF_SSH_USER") ?? "test",
            SshAuthKind.Password, null, Environment.GetEnvironmentVariable("PF_SSH_PASSWORD") ?? "test", null, null);
        using var pool = new SshConnections(KnownHosts.ForWorkspace(_root));
        HostKeyQuestion? asked = null;
        pool.ConfirmHostKey = q => { asked = q; return Task.FromResult(true); };
        var ct = TestContext.Current.CancellationToken;

        var result = await pool.RunAsync(target, "echo hello; echo oops 1>&2; exit 3", ct);
        Assert.Equal((3, "hello\n", "oops\n"), (result.ExitCode, result.Output, result.Error));
        Assert.Equal(HostKeyStatus.Unknown, asked?.Status);
        asked = null;
        using (var lease = await pool.ConnectAsync(target, ct))
        {
            List<string> lines = [];
            Assert.Equal(0, await lease.Client.StreamAsync("printf 'a\\nb\\n'", lines.Add, _ => { }, ct));
            Assert.Equal(["a", "b"], lines);
        }
        Assert.Null(asked); // trusted now, and pooled
        Assert.Single(pool.Connected);

        using var tunnel = await pool.StartTunnelAsync(target, new HostTunnel { BindPort = 0, TargetHost = "127.0.0.1", TargetPort = 22 }, ct);
        Assert.True(tunnel.IsRunning);
        Assert.True(await SshConnections.ProbeAsync("127.0.0.1", tunnel.BoundPort, TimeSpan.FromSeconds(5), ct));
    }
}
