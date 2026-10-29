using System.Net;
using System.Net.Sockets;
using PostFree.Core.Http;
using PostFree.Core.Infra;
using PostFree.Core.Model;
using PostFree.Core.Network;

namespace PostFree.Core.Tests;

public sealed class InfraIntegrationTests : IDisposable
{
    readonly HttpEngine _engine = new(new CookieContainer());
    readonly VariableContext _vars = new();
    readonly HttpListener _listener;
    readonly CancellationTokenSource _stop = new();
    readonly string _base;

    /// <summary>Local server: /ok 200, /teapot 418, /slow answers after 10 s.</summary>
    public InfraIntegrationTests()
    {
        var port = FreePort();
        _base = $"http://localhost:{port}";
        _listener = new HttpListener { Prefixes = { _base + "/" } };
        _listener.Start();
        _ = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch (Exception) { return; }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (ctx.Request.Url!.AbsolutePath == "/slow") await Task.Delay(10_000, _stop.Token);
                        ctx.Response.StatusCode = ctx.Request.Url!.AbsolutePath == "/teapot" ? 418 : 200;
                        ctx.Response.Close();
                    }
                    catch (Exception) { /* stopped */ }
                });
            }
        });
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Close();
        _stop.Dispose();
    }

    static int FreePort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    [Fact]
    public void UrlOf_prefers_url_then_builds_from_host()
    {
        Assert.Equal("https://x.test/a", InfraServices.UrlOf(new ServiceItem { Url = "  https://x.test/a ", Host = "ignored" }));
        Assert.Equal("https://nas.lan:8443", InfraServices.UrlOf(new ServiceItem { Protocol = "https", Host = "nas.lan", Port = 8443 }));
        Assert.Equal("http://nas.lan", InfraServices.UrlOf(new ServiceItem { Protocol = "http", Host = "nas.lan" }));
        Assert.Equal("ssh://nas.lan:22", InfraServices.UrlOf(new ServiceItem { Protocol = "ssh", Host = "nas.lan", Port = 22 }));
        Assert.Null(InfraServices.UrlOf(new ServiceItem { Port = 22 }));
    }

    [Fact]
    public async Task Http_check_up_down_expected_status_and_timeout()
    {
        var ct = TestContext.Current.CancellationToken;
        var vars = new VariableContext { Environment = { ["base"] = _base } };

        var up = await InfraServices.CheckAsync(new ServiceItem { Url = "{{base}}", Health = new() { Path = "/ok" } }, _engine, vars, ct);
        Assert.True(up.Up, up.Error);
        Assert.Equal(200, up.Status);

        var down = await InfraServices.CheckAsync(new ServiceItem { Url = _base + "/teapot" }, _engine, vars, ct);
        Assert.False(down.Up);
        Assert.Equal(418, down.Status);

        var expected = await InfraServices.CheckAsync(new ServiceItem { Url = _base + "/", Health = new() { Path = "teapot", ExpectStatus = 418 } }, _engine, vars, ct);
        Assert.True(expected.Up, expected.Error);

        var slow = await InfraServices.CheckAsync(new ServiceItem { Url = _base, Health = new() { Path = "/slow", TimeoutSeconds = 1 } }, _engine, vars, ct);
        Assert.False(slow.Up);
        Assert.Contains("Timed out", slow.Error);
        Assert.True(slow.Elapsed < TimeSpan.FromSeconds(8));

        var none = await InfraServices.CheckAsync(new ServiceItem(), _engine, vars, ct);
        Assert.Equal("No URL or host", none.Error);
    }

    [Fact]
    public async Task Tcp_check_open_and_closed_port()
    {
        var ct = TestContext.Current.CancellationToken;
        using var open = new TcpListener(IPAddress.Loopback, 0);
        open.Start();
        var port = ((IPEndPoint)open.LocalEndpoint).Port;

        var up = await InfraServices.CheckAsync(new ServiceItem { Protocol = "tcp", Host = "127.0.0.1", Port = port }, _engine, _vars, ct);
        Assert.True(up.Up, up.Error);
        Assert.Null(up.Status);

        var down = await InfraServices.CheckAsync(new ServiceItem { Protocol = "tcp", Host = "127.0.0.1", Port = FreePort(), Health = new() { TimeoutSeconds = 5 } }, _engine, _vars, ct);
        Assert.False(down.Up);
        Assert.NotNull(down.Error);
    }

    [Fact]
    public async Task CheckAll_keeps_input_order()
    {
        ServiceItem[] services =
        [
            new() { Url = _base + "/teapot" },
            new(),
            new() { Url = _base + "/ok" },
            .. Enumerable.Range(0, 10).Select(_ => new ServiceItem { Url = _base + "/ok" }),
        ];
        var results = await InfraServices.CheckAllAsync(services, _engine, _vars, TestContext.Current.CancellationToken);
        Assert.Equal(services.Select(s => s.Id), results.Select(r => r.ServiceId));
        Assert.Equal([false, false, true], results.Take(3).Select(r => r.Up));
        Assert.All(results.Skip(3), r => Assert.True(r.Up, r.Error));
    }

    [Fact]
    public void Variables_build_and_resolve_under_globals()
    {
        var inv = new InfraInventory();
        inv.Items.Add(new HardwareItem { Name = "NAS", Nics = [new() { Name = "eth0", Mac = "AA:BB" }, new() { Name = "eth1", Ip = "10.0.0.5" }, new() { Name = "eth2", Ip = "10.0.0.6" }] });
        inv.Items.Add(new SystemItem { Name = "nas", Ips = ["10.9.9.9"] }); // same slug: the first item wins
        inv.Items.Add(new SystemItem { Name = "Docker host", Ips = ["", "10.0.0.7"] });
        inv.Items.Add(new ServiceItem { Name = "Grafana", Protocol = "http", Host = "10.0.0.7", Port = 3000 });
        inv.Items.Add(new NetworkItem { Name = "LAN", Subnet = "10.0.0.0/24", Vlan = 10 });

        var vars = InfraVariables.Build(inv);
        Assert.Equal(new Dictionary<string, string>
        {
            ["infra.nas.ip"] = "10.0.0.5", ["infra.nas.mac"] = "AA:BB", ["infra.nas.ips"] = "10.0.0.5,10.0.0.6",
            ["infra.docker-host.ip"] = "10.0.0.7", ["infra.docker-host.ips"] = "10.0.0.7",
            ["infra.grafana.url"] = "http://10.0.0.7:3000", ["infra.grafana.host"] = "10.0.0.7", ["infra.grafana.port"] = "3000",
            ["infra.lan.subnet"] = "10.0.0.0/24", ["infra.lan.vlan"] = "10",
        }, vars);

        var col = new Folder { Name = "c" };
        var req = new RequestItem { Parent = col };
        col.Requests.Add(req);
        var ws = new Workspace { Root = "", Info = new(), Infra = vars };
        ws.Collections.Add(col);
        var env = new EnvironmentModel { Variables = [new() { Key = "nasUrl", Value = "http://{{infra.nas.ip}}:5000" }] };
        Assert.Equal("http://10.0.0.5:5000", VariableContext.For(ws, req, env).Resolve("{{nasUrl}}"));

        ws.Info.Globals.Add(new KeyValue { Key = "infra.nas.ip", Value = "override" });
        Assert.Equal("http://override:5000", VariableContext.For(ws, req, env).Resolve("{{nasUrl}}"));
    }

    [Fact]
    public void Import_merges_by_mac_then_ip_and_adds_new_devices()
    {
        var byMac = new HardwareItem { Name = "Switch", Kind = HardwareKind.Switch, Nics = [new() { Name = "mgmt", Mac = "aa-bb-cc-dd-ee-01" }] };
        var byIp = new HardwareItem { Name = "Printer", Kind = HardwareKind.Other, Manufacturer = "Acme", Nics = [new() { Name = "eth0", Ip = "10.0.0.20" }] };
        var inv = new InfraInventory();
        inv.Items.AddRange([byMac, byIp]);

        DiscoveredDevice[] scan =
        [
            new("10.0.0.2", Mac: "AA:BB:CC:DD:EE:01", Vendor: "Netgear"),
            new("10.0.0.20", Mac: "aabb.ccdd.ee20", Vendor: "Other vendor", OpenPorts: [53, 67]),
            new("10.0.0.30", Mac: "AA:BB:CC:DD:EE:30", Vendor: "Synology", OpenPorts: [445, 80, 22]),
            new("10.0.0.30", Hostname: "dup"), // same device again in one batch: merges into the new item
            new("10.0.0.40"),
        ];
        var result = InfraImport.ImportDiscoveredDevices(inv, scan);

        Assert.Equal([byMac, byIp], result.Updated);
        Assert.Equal("10.0.0.2", byMac.Nics.Single().Ip);
        Assert.Equal("Netgear", byMac.Manufacturer);
        Assert.Equal(HardwareKind.Switch, byMac.Kind);
        Assert.Equal(["discovered"], byMac.Tags);
        Assert.Equal("aabb.ccdd.ee20", byIp.Nics.Single().Mac);
        Assert.Equal("Acme", byIp.Manufacturer); // filled only when empty
        Assert.Equal(HardwareKind.Router, byIp.Kind); // Other is upgraded

        Assert.Equal(2, result.Added.Count);
        var nas = result.Added[0];
        Assert.Equal("Synology 10.0.0.30", nas.Name);
        Assert.Equal(HardwareKind.Nas, nas.Kind);
        Assert.Equal("Synology", nas.Manufacturer);
        Assert.Equal("eth0", nas.Nics.Single().Name);
        Assert.Equal("AA:BB:CC:DD:EE:30", nas.Nics.Single().Mac);
        Assert.Equal("Open ports: 22, 80, 445", nas.Notes);
        Assert.Equal("10.0.0.40", result.Added[1].Name);
        Assert.Equal(HardwareKind.Other, result.Added[1].Kind);
        Assert.Equal(4, inv.Items.Count);

        var again = InfraImport.ImportDiscoveredDevices(inv, scan);
        Assert.Empty(again.Added);
        Assert.Empty(again.Updated);
        Assert.Equal(4, inv.Items.Count);
    }

    [Fact]
    public void Lan_scan_results_map_to_discovered_hardware()
    {
        static LanDevice Lan(string ip, DeviceKind kind, string? vendor = null, string? host = null, int[]? ports = null) =>
            new(ip, "AA:BB:CC:00:00:" + ip[^2..], vendor, host, kind, ports ?? [], 1, false, false, "Ethernet", null, ["ping"], DateTimeOffset.UnixEpoch);

        var router = InfraImport.FromLan(Lan("10.0.0.1", DeviceKind.Router, "TP-Link", "gw.lan", [53, 80]));
        Assert.Equal(("10.0.0.1", "AA:BB:CC:00:00:.1", "TP-Link", "gw.lan", HardwareKind.Router), (router.Ip, router.Mac, router.Vendor, router.Hostname, router.Kind));
        Assert.Equal([53, 80], router.OpenPorts);
        Assert.Equal(HardwareKind.Switch, InfraImport.FromLan(Lan("10.0.0.2", DeviceKind.NetworkGear)).Kind);
        Assert.Equal(HardwareKind.Desktop, InfraImport.FromLan(Lan("10.0.0.3", DeviceKind.ThisComputer)).Kind);
        Assert.Null(InfraImport.FromLan(Lan("10.0.0.4", DeviceKind.Unknown)).Kind); // guessed from its ports on import
        Assert.Null(InfraImport.FromLan(Lan("10.0.0.5", DeviceKind.Phone, OuiVendors.Randomized)).Vendor);

        Assert.True(InfraImport.IsPersonal(DeviceKind.Phone));
        Assert.False(InfraImport.IsPersonal(DeviceKind.Camera));
        var inv = new InfraInventory();
        var result = InfraImport.ImportDiscoveredDevices(inv, [router]);
        Assert.Equal("gw.lan", Assert.Single(result.Added).Name);
    }
}
