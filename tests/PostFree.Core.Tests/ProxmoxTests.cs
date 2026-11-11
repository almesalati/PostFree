using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PostFree.Core.Http;
using PostFree.Core.Proxmox;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using PostFree.Core.Terminal;

namespace PostFree.Core.Tests;

/// <summary>The Proxmox VE layer against recorded-shape API answers: workspace files, sign-in, parsing, TLS pinning and termproxy framing.</summary>
public sealed class ProxmoxTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-pve-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Workspace files ----

    [Fact]
    public void Connection_files_are_pinned_and_secrets_stay_in_local_state()
    {
        WorkspaceStore.Create(_root, "W");
        var store = new WorkspaceStore(_root);
        var lab = new PveGroup { Id = Guid.Parse("aaaaaaaa-2222-3333-4444-555555555555"), Name = "Lab" };
        store.Save(lab, store.ProxmoxPath);
        var pve = new PveConnection
        {
            Id = Guid.Parse("11111111-2222-3333-4444-555555555555"), Name = "homelab", Url = "https://{{pveHost}}:8006", User = "root@pam",
            Auth = PveAuthKind.ApiToken, TokenId = "postfree", Fingerprint = "AB:CD:EF",
            NodeHosts = { ["server"] = Guid.Parse("22222222-2222-3333-4444-555555555555") }, HostsFolderId = Guid.Parse("33333333-2222-3333-4444-555555555555"),
        };
        store.Save(pve, lab.Path);

        Assert.Equal(Path.Combine(_root, "proxmox", "Lab", "homelab.pve.json"), pve.Path);
        Assert.Equal("""
            {
              "id": "11111111-2222-3333-4444-555555555555",
              "name": "homelab",
              "url": "https://{{pveHost}}:8006",
              "user": "root@pam",
              "auth": "ApiToken",
              "tokenId": "postfree",
              "fingerprint": "AB:CD:EF",
              "nodeHosts": {
                "server": "22222222-2222-3333-4444-555555555555"
              },
              "hostsFolderId": "33333333-2222-3333-4444-555555555555",
              "seq": 0
            }

            """.ReplaceLineEndings("\n"), File.ReadAllText(pve.Path));

        const string secret = "0f1e2d3c-pve-token-secret";
        var state = LocalState.Load(_root);
        state.Set(pve.Id, PveConnection.TokenSecretKey, secret, secret: true);
        state.Save();
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) Assert.DoesNotContain(secret, File.ReadAllText(file));

        var list = store.LoadProxmox();
        Assert.Empty(list.Notices);
        var read = Assert.Single(list.Connections);
        Assert.Equal((pve.Id, "Lab", PveAuthKind.ApiToken), (read.Id, read.Group!.Name, read.Auth));
        Assert.Equal(pve.NodeHosts["server"], read.NodeHosts["server"]);
        store.Save(read, store.ProxmoxPath); // a move
        Assert.True(File.Exists(Path.Combine(store.ProxmoxPath, "homelab.pve.json")));
        Assert.True(store.IsProxmoxPath(read.Path));
        var twin = new PveConnection { Name = "homelab" }; // a new one with the same name: a file of its own
        store.Save(twin);
        Assert.Equal(Path.Combine(store.ProxmoxPath, "homelab (2).pve.json"), twin.Path);
        store.DeleteProxmox(twin.Path);
        store.DeleteProxmox(read.Path);
        Assert.Empty(store.LoadProxmox().Connections);
    }

    [Fact]
    public void Target_resolves_variables_and_defaults_the_port()
    {
        var c = new PveConnection { Url = "{{host}}", User = "{{user}}" };
        var t = PveTarget.From(c, "pw", s => s.Replace("{{host}}", "pve.lan").Replace("{{user}}", "ops@pve"));
        Assert.Equal("https://pve.lan:8006/api2/json/", t.ApiUrl.ToString());
        Assert.Equal(("ops@pve", "pw"), (t.User, t.Secret));
        Assert.Equal("https://pve.lan/api2/json/", PveTarget.From(new PveConnection { Url = "https://pve.lan:443/ui" }, null, s => s).ApiUrl.ToString());
        Assert.Throws<ArgumentException>(() => PveTarget.From(new PveConnection { Url = "ftp://x" }, null, s => s));
        Assert.Throws<ArgumentException>(() => PveTarget.From(new PveConnection { Auth = PveAuthKind.ApiToken }, null, s => s));
    }

    // ---- Sign-in ----

    [Fact]
    public async Task Password_login_sends_cookie_and_csrf_on_writes_and_answers_a_second_factor()
    {
        var api = new FakeApi(r => r.Path switch
        {
            "access/ticket" when !r.Body.Contains("tfa-challenge") => Json("""
                {"data":{"username":"root@pam","ticket":"PVE:!tfa!%7B%22totp%22%3Atrue%2C%22recovery%22%3A%22available%22%2C%22webauthn%22%3Anull%7D:65A1B2C3::half","CSRFPreventionToken":"half","NeedTFA":1}}
                """),
            "access/ticket" => r.Body.Contains("password=totp%3A123456") ? Json("""{"data":{"username":"root@pam","ticket":"PVE:root@pam:65A1B2C3::full","CSRFPreventionToken":"csrf1"}}""") : new(HttpStatusCode.Unauthorized),
            "version" => Json("""{"data":{"version":"9.1.5","release":"9.1","repoid":"abc"}}"""),
            _ => Json("""{"data":"UPID:server:0001:0002:65A1B2C3:qmstart:100:root@pam:"}"""),
        });
        PveSecondFactor? asked = null;
        using var pve = api.Client(new PveTarget(new Uri("https://pve:8006/"), "root@pam", PveAuthKind.Password, null, "s3cret", null));
        pve.SecondFactor = (f, _) => { asked = f; return Task.FromResult<string?>("123456"); };

        Assert.Equal("9.1.5", (await pve.VersionAsync(Ct)).Version);
        Assert.Equal(["totp", "recovery"], asked!.Kinds);
        var upid = await pve.PowerAsync(new PveGuest("server", PveGuestKind.Qemu, 100), PvePower.Start, Ct);
        Assert.Equal("server", PveClient.NodeOf(upid));

        var get = api.Requests.Single(r => r.Path == "version");
        Assert.Equal("PVEAuthCookie=PVE:root@pam:65A1B2C3::full", get.Header("Cookie"));
        Assert.Null(get.Header("CSRFPreventionToken"));
        var post = api.Requests.Single(r => r.Path.EndsWith("/status/start", StringComparison.Ordinal));
        Assert.Equal(("POST", "csrf1"), (post.Method, post.Header("CSRFPreventionToken")));
        Assert.Equal("nodes/server/qemu/100/status/start", post.Path);
        Assert.Equal(1, api.Requests.Count(r => r.Path == "access/ticket" && !r.Body.Contains("tfa-challenge"))); // signed in once

        // No answer to the second factor: the call fails as unauthorised.
        using var refused = api.Client(new PveTarget(new Uri("https://pve:8006/"), "root@pam", PveAuthKind.Password, null, "s3cret", null));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Assert.ThrowsAsync<PveApiException>(() => refused.VersionAsync(Ct))).Status);
    }

    [Fact]
    public async Task Token_auth_sends_the_header_and_errors_carry_proxmoxs_reason()
    {
        var api = new FakeApi(r => r.Path == "version"
            ? Json("""{"data":{"version":"9.1.5"}}""")
            : new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                ReasonPhrase = "Parameter verification failed.", Content = new StringContent("""{"data":null,"errors":{"memory":"value must have a minimum value of 16"}}"""),
            });
        using var pve = api.Client(new PveTarget(new Uri("https://pve:8006/"), "root@pam", PveAuthKind.ApiToken, "postfree", "uuid-secret", null));
        await pve.VersionAsync(Ct);
        Assert.Equal("PVEAPIToken=root@pam!postfree=uuid-secret", api.Requests[0].Header("Authorization"));
        Assert.Null(api.Requests[0].Header("Cookie"));

        var ex = await Assert.ThrowsAsync<PveApiException>(() => pve.UpdateConfigAsync(new PveGuest("server", PveGuestKind.Lxc, 101),
            new PveConfigUpdate { Name = "web", MemoryMiB = 1, OnBoot = true, Delete = ["mp0", "mp1"] }, Ct));
        Assert.Equal("400 Parameter verification failed. memory: value must have a minimum value of 16", ex.Message);
        var put = api.Requests[^1];
        Assert.Equal(("PUT", "nodes/server/lxc/101/config"), (put.Method, put.Path));
        Assert.Equal("hostname=web&memory=1&onboot=1&delete=mp0%2Cmp1", put.Body);
    }

    // ---- Inventory, tasks, snapshots ----

    [Fact]
    public async Task Resources_tasks_and_snapshots_parse()
    {
        var api = new FakeApi(r => r.Path switch
        {
            "cluster/resources" => Json("""
                {"data":[
                 {"id":"node/server","type":"node","node":"server","status":"online","cpu":0.0412,"maxcpu":16,"mem":17179869184,"maxmem":67430457344,"disk":12884901888,"maxdisk":100861726720,"uptime":864000,"level":"","cgroup-mode":2},
                 {"id":"qemu/105","type":"qemu","vmid":105,"name":"WinSVR","node":"server","status":"running","cpu":0.0123,"maxcpu":4,"mem":4294967296,"maxmem":8589934592,"disk":0,"maxdisk":107374182400,"uptime":3600,"template":0,"tags":"windows;prod","netin":123,"netout":456,"diskread":1,"diskwrite":2},
                 {"id":"lxc/101","type":"lxc","vmid":101,"name":"netbox","node":"server","status":"stopped","cpu":0,"maxcpu":2,"mem":0,"maxmem":2147483648,"uptime":0,"template":1,"pool":"infra"},
                 {"id":"storage/server/local","type":"storage","storage":"local","node":"server","status":"available","disk":1,"maxdisk":2,"plugintype":"dir","content":"iso,vztmpl,backup","shared":0}
                ]}
                """),
            var p when p.EndsWith("/status", StringComparison.Ordinal) => Json(r.Count(p) < 2
                ? """{"data":{"status":"running","type":"qmsnapshot","id":"100","user":"root@pam","upid":"UPID:server:1:2:3:qmsnapshot:100:root@pam:","node":"server","starttime":1736000000}}"""
                : """{"data":{"status":"stopped","exitstatus":"OK","type":"qmsnapshot","upid":"UPID:server:1:2:3:qmsnapshot:100:root@pam:","node":"server"}}"""),
            var p when p.EndsWith("/log", StringComparison.Ordinal) => Json("""{"data":[{"n":1,"t":"saving VM state"},{"n":2,"t":"TASK OK"}]}"""),
            "nodes/server/qemu/100/snapshot" when r.Method == "GET" => Json("""
                {"data":[{"name":"before-upgrade","description":"pre 9.1\n","snaptime":1736000000,"vmstate":1},{"name":"current","parent":"before-upgrade","running":1,"digest":"x"}]}
                """),
            _ => Json("""{"data":"UPID:server:1:2:3:qmsnapshot:100:root@pam:"}"""),
        });
        using var pve = api.Client();

        var rows = await pve.ResourcesAsync(Ct);
        Assert.Equal(4, rows.Length);
        var vm = rows[1];
        Assert.Equal((new PveGuest("server", PveGuestKind.Qemu, 105), "WinSVR", "running", 4294967296L), (vm.Guest, vm.Name, vm.Status, vm.Mem));
        Assert.Equal(["windows", "prod"], vm.TagList);
        Assert.True(rows[2].IsTemplate && rows[2].IsGuest && rows[2].Guest.Kind == PveGuestKind.Lxc);
        Assert.Equal((16d, "local"), (rows[0].MaxCpu!.Value, rows[3].Storage));

        var guest = new PveGuest("server", PveGuestKind.Qemu, 100);
        var upid = await pve.CreateSnapshotAsync(guest, "pf", "test", withRam: true, Ct);
        Assert.Equal("snapname=pf&description=test&vmstate=1", api.Requests[^1].Body);
        var done = await pve.WaitForTaskAsync(upid, Ct, TimeSpan.FromMilliseconds(1));
        Assert.True(done.Succeeded);
        Assert.Equal("nodes/server/tasks/UPID%3Aserver%3A1%3A2%3A3%3Aqmsnapshot%3A100%3Aroot%40pam%3A/status", api.Requests[^1].Path);
        var log = await pve.TaskLogAsync(upid, 0, Ct);
        Assert.Equal((2, "TASK OK"), (log[^1].Number, log[^1].Text));
        Assert.EndsWith("/log?start=0&limit=500", api.Requests[^1].PathAndQuery, StringComparison.Ordinal);

        var snaps = await pve.SnapshotsAsync(guest, Ct);
        Assert.Equal(("before-upgrade", true, true), (snaps[0].Name, snaps[0].WithRam, snaps[1].IsCurrent));
        await pve.RollbackSnapshotAsync(guest, "before upgrade", Ct);
        Assert.Equal("nodes/server/qemu/100/snapshot/before%20upgrade/rollback", api.Requests[^1].Path);
    }

    // ---- Guest addresses, OS, consoles ----

    [Fact]
    public async Task Guest_addresses_come_from_the_agent_or_the_container_and_the_best_one_is_picked()
    {
        var api = new FakeApi(r => r.Path switch
        {
            "nodes/server/qemu/105/agent/network-get-interfaces" => Json("""
                {"data":{"result":[
                  {"name":"Loopback Pseudo-Interface 1","ip-addresses":[{"ip-address":"::1","ip-address-type":"ipv6","prefix":128},{"ip-address":"127.0.0.1","ip-address-type":"ipv4","prefix":8}]},
                  {"name":"Ethernet","hardware-address":"bc:24:11:aa:bb:cc","ip-addresses":[{"ip-address":"fe80::1","ip-address-type":"ipv6","prefix":64},{"ip-address":"169.254.1.2","ip-address-type":"ipv4","prefix":16},{"ip-address":"192.168.0.50","ip-address-type":"ipv4","prefix":24}]}
                ]}}
                """),
            "nodes/server/lxc/101/interfaces" => Json("""
                {"data":[{"name":"lo","hwaddr":"00:00:00:00:00:00","inet":"127.0.0.1/8","inet6":"::1/128"},{"name":"docker0","inet":"172.17.0.1/16"},{"name":"eth0","hwaddr":"bc:24:11:00:00:01","inet":"10.0.0.5/24","inet6":"2001:db8::5/64"}]}
                """),
            _ => new HttpResponseMessage(HttpStatusCode.InternalServerError) { ReasonPhrase = "QEMU guest agent is not running" },
        });
        using var pve = api.Client();

        var nics = await pve.InterfacesAsync(new PveGuest("server", PveGuestKind.Qemu, 105), Ct);
        Assert.Equal("bc:24:11:aa:bb:cc", nics[1].Mac);
        Assert.Equal(IPAddress.Parse("192.168.0.50"), PveClient.BestAddress(nics));
        Assert.Equal(IPAddress.Parse("10.0.0.5"), await pve.GuestAddressAsync(new PveGuest("server", PveGuestKind.Lxc, 101), Ct));
        Assert.Empty(await pve.InterfacesAsync(new PveGuest("server", PveGuestKind.Qemu, 106), Ct)); // agent not running
        Assert.Equal(IPAddress.Parse("2001:db8::5"), PveClient.BestAddress([new PveNic("eth0", null, [IPAddress.Parse("fe80::2"), IPAddress.Parse("2001:db8::5")])]));

        Assert.Equal(HostOs.Windows, PveClient.OsOf("win11"));
        Assert.Equal(HostOs.Windows, PveClient.OsOf("w2k8"));
        Assert.Equal(HostOs.Linux, PveClient.OsOf("l26"));
        Assert.Equal(HostOs.Linux, PveClient.OsOf("debian"));
        Assert.Equal(HostOs.Other, PveClient.OsOf("other"));
        Assert.Null(PveClient.OsOf(null));
        Assert.Equal(("pct enter 101", "qm terminal 100"), (PveSsh.EnterContainer(101), PveSsh.VmTerminal(100)));
    }

    [Fact]
    public async Task Vnc_endpoint_carries_the_socket_password_auth_and_pinned_check()
    {
        var api = new FakeApi(r => r.Path switch
        {
            "access/ticket" => Json("""{"data":{"username":"root@pam","ticket":"PVE:root@pam:1::t+/=","CSRFPreventionToken":"c"}}"""),
            "nodes/server/qemu/100/config" => Json("""{"data":{"name":"web","cores":2,"memory":"2048","ostype":"win11","onboot":1,"net0":"virtio=BC:24:11:00:00:01,bridge=vmbr0","digest":"d1"}}"""),
            _ => Json("""{"data":{"port":"5900","ticket":"PVEVNC:1::abc+/=","cert":"-----BEGIN","user":"root@pam","upid":"UPID:server:1:2:3:vncproxy:100:root@pam:","password":"Xy12AbCd"}}"""),
        });
        using var pve = api.Client(new PveTarget(new Uri("https://pve.lan:8006/"), "root@pam", PveAuthKind.Password, null, "pw", "AA:BB"));
        var guest = new PveGuest("server", PveGuestKind.Qemu, 100);

        var vnc = await pve.VncAsync(guest, Ct);
        Assert.Equal("wss://pve.lan:8006/api2/json/nodes/server/qemu/100/vncwebsocket?port=5900&vncticket=PVEVNC%3A1%3A%3Aabc%2B%2F%3D", vnc.WebSocketUri.AbsoluteUri);
        Assert.Equal("Xy12AbCd", vnc.Password);
        Assert.Equal(new KeyValuePair<string, string>("Cookie", "PVEAuthCookie=PVE:root@pam:1::t+/="), Assert.Single(vnc.Headers));
        Assert.NotNull(vnc.ValidateCertificate);
        Assert.Equal("websocket=1&generate-password=1", api.Requests[^1].Body);

        var config = await pve.ConfigAsync(guest, Ct);
        Assert.Equal(("web", 2, 2048, true, HostOs.Windows), (config.Name, config.Cores, config.MemoryMiB, config.OnBoot, config.Os));
        Assert.StartsWith("virtio=", config.All["net0"], StringComparison.Ordinal);
    }

    // ---- TLS pinning ----

    [Fact]
    public async Task Unknown_certificate_fails_with_its_fingerprint_until_pinned()
    {
        using var rsa = RSA.Create(2048);
        using var made = new CertificateRequest("CN=pve.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        using var cert = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, o => o.UseHttps(cert)));
        await using var app = builder.Build();
        app.MapGet("/api2/json/version", () => Results.Text("""{"data":{"version":"9.1.5"}}""", "application/json"));
        await app.StartAsync(Ct);
        var url = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        PveTarget Target(string? pin) => new(url, "root@pam", PveAuthKind.ApiToken, "t", "s", pin);

        using (var unknown = new PveClient(Target(null)))
        {
            var ex = await Assert.ThrowsAsync<PveCertificateException>(() => unknown.VersionAsync(Ct));
            Assert.Equal(PveClient.FingerprintOf(cert), ex.Fingerprint);
            Assert.False(ex.Changed);
        }
        using (var pinned = new PveClient(Target(PveClient.FingerprintOf(cert).ToLowerInvariant())))
        {
            Assert.Equal("9.1.5", (await pinned.VersionAsync(Ct)).Version);
            Assert.True(pinned.CertificateCheck!(cert));
        }
        using var changed = new PveClient(Target("00:11:22"));
        Assert.True((await Assert.ThrowsAsync<PveCertificateException>(() => changed.VersionAsync(Ct))).Changed);
        Assert.False(changed.CertificateCheck!(cert));
    }

    // ---- termproxy ----

    [Fact]
    public async Task Termproxy_signs_in_frames_input_and_resizes_and_ends_on_close()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, Ct);
        using var accepted = await listener.AcceptTcpClientAsync(Ct);
        using var server = WebSocket.CreateFromStream(accepted.GetStream(), new WebSocketCreationOptions { IsServer = true });
        var ws = WebSocket.CreateFromStream(client.GetStream(), new WebSocketCreationOptions { IsServer = false });

        async Task<string> Next()
        {
            var buffer = new byte[4096];
            var r = await server.ReceiveAsync(buffer, Ct);
            return Encoding.UTF8.GetString(buffer, 0, r.Count);
        }

        var start = PveTermConnection.StartAsync(ws, "root@pam", "PVE:term::x", new TerminalSize(80, 24), Ct);
        Assert.Equal("root@pam:PVE:term::x\n", await Next());
        await server.SendAsync("OKroot@server:~# "u8.ToArray(), WebSocketMessageType.Binary, true, Ct);
        using var term = await start;
        Assert.Equal("1:80:24:", await Next());

        var buffer = new byte[8];
        Assert.Equal("root@ser", Encoding.UTF8.GetString(buffer, 0, term.Read(buffer))); // what follows OK, in pieces
        Assert.Equal("ver:~# ", Encoding.UTF8.GetString(buffer, 0, term.Read(buffer)));

        term.Write("ls é\n"u8);
        Assert.Equal("0:6:ls é\n", await Next());
        term.Resize(80, 24); // unchanged: nothing sent
        term.Resize(120, 40);
        Assert.Equal("1:120:40:", await Next());

        await server.SendAsync("out"u8.ToArray(), WebSocketMessageType.Binary, true, Ct);
        Assert.Equal("out", Encoding.UTF8.GetString(buffer, 0, term.Read(buffer)));
        await server.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", Ct);
        Assert.Equal(0, term.Read(buffer));
        Assert.Null(await term.Completion.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    // ---- Fakes ----

    static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    sealed record Seen(string Method, string Path, string PathAndQuery, string Body, Dictionary<string, string> Headers)
    {
        public string? Header(string name) => Headers.GetValueOrDefault(name);
    }

    /// <summary>Proxmox's API in a handler: answers with <c>respond</c>, keeps every request.</summary>
    sealed class FakeApi(Func<FakeApi.Request, HttpResponseMessage?> respond) : HttpMessageHandler
    {
        public sealed record Request(string Method, string Path, string Body, FakeApi Api)
        {
            public int Count(string path) => Api.Requests.Count(r => r.Path == path);
        }

        public List<Seen> Requests { get; } = [];

        public PveClient Client(PveTarget? target = null) =>
            new(target ?? new PveTarget(new Uri("https://pve:8006/"), "root@pam", PveAuthKind.ApiToken, "t", "s", null), this);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath["/api2/json/".Length..];
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Dictionary<string, string> headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
            lock (Requests) Requests.Add(new(request.Method.Method, path, path + request.RequestUri.Query, body, headers));
            return respond(new(request.Method.Method, path, body, this)) ?? new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }
    }
}
