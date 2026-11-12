using System.Net;
using System.Text;
using PostFree.Core.Proxmox;

namespace PostFree.Core.Tests;

/// <summary>
/// What changes with the server's Proxmox VE version (HA rules, forward rules and nftables, pools, mappings), and the setup calls:
/// HA rules, realms and their sync, second factors, ACME (the older terms-of-service call, plugin settings), mappings, Ceph keyrings.
/// </summary>
public sealed class PveCompatTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Features_follow_the_version()
    {
        Assert.Equal(new Version(8, 2, 4), new PveVersion { Version = "8.2.4" }.Number);
        Assert.Equal(new Version(7, 4), new PveVersion { Version = "7.4-3" }.Number);
        Assert.Null(new PveVersion { Version = "" }.Number);

        Version v74 = new(7, 4), v80 = new(8, 0), v82 = new(8, 2, 4), v83 = new(8, 3, 1), v90 = new(9, 0, 3);
        Assert.Equal([false, false, true], new[] { v74, v83, v90 }.Select(PveFeatures.HaRules));
        Assert.Equal([false, true, true], new[] { v80, v82, v83 }.Select(PveFeatures.Nftables));
        Assert.Equal([false, true], new[] { v82, v83 }.Select(PveFeatures.ForwardRules));
        Assert.Equal([false, true], new[] { v80, v82 }.Select(PveFeatures.PoolsByQuery));
        Assert.Equal([false, true], new[] { v74, v80 }.Select(PveFeatures.Mappings));
        Assert.True(PveFeatures.HaRules(null)); // unknown: the newest

        Assert.DoesNotContain(PveFirewallOptions.For(PveFirewallLevel.Cluster, v82), o => o.Key == "policy_forward");
        Assert.Contains(PveFirewallOptions.For(PveFirewallLevel.Cluster, v83), o => o.Key == "policy_forward");
        Assert.Contains(PveFirewallOptions.For(PveFirewallLevel.Node, v82), o => o.Key == "nftables");
        Assert.DoesNotContain(PveFirewallOptions.For(PveFirewallLevel.Node, v80), o => o.Key == "nftables");
        Assert.Equal(["in", "out", "forward", "group"], PveFirewallOptions.Directions(PveFirewallLevel.Node, v83));
        Assert.Equal(["in", "out", "group"], PveFirewallOptions.Directions(PveFirewallLevel.Guest, v83)); // forward is for datacenter and nodes
        Assert.Equal(["in", "out"], PveFirewallOptions.Directions(PveFirewallLevel.Group, v82));

        Assert.Equal("[client.pve]\n\tkey = AQB==\n", PveStorageTypes.Keyring("pve", " AQB== "));
        Assert.Equal("[client.x]\n key = Q\n", PveStorageTypes.Keyring("ignored", "[client.x]\n key = Q"));
        Assert.Contains(PveStorageTypes.All, t => t.Type == "rbd" && t.Fields.Any(f => f is { Key: "keyring", Secret: true }));

        var gpu = new PveMapping("pci", "gpu", null, ["node=pve1,path=0000:01:00.0,id=10de:1b80,iommugroup=12", "node=pve2,path=0000:02:00.0"]);
        Assert.Equal(["pve1", "pve2"], gpu.Nodes);
        Assert.Equal("0000:02:00.0", gpu.DeviceOn("pve2"));
        Assert.Equal("node=pve1,path=0000:01:00.0,id=10de:1b80,iommugroup=12", PveClient.MappingEntry("pve1", new PvePciDevice("0000:01:00.0", null, null, 12, "10de:1b80")));
        Assert.Equal("node=pve1,id=0781:5583", PveClient.MappingEntry("pve1", new PveUsbDevice("0781", "5583", null, null, "2", "1")));
    }

    [Fact]
    public async Task Pools_take_the_older_paths_before_8_1()
    {
        var api = new Fake(_ => Data("null"));
        using var client = api.Client();
        await client.UpdatePoolAsync("web", Ct, vmIds: [100], version: new Version(8, 0, 4));
        await client.DeletePoolAsync("web", Ct, new Version(7, 4));
        await client.UpdatePoolAsync("web", Ct, vmIds: [100], version: new Version(8, 2));
        Assert.Equal(["PUT pools/web|vms=100", "DELETE pools/web|", "PUT pools|poolid=web&vms=100"], api.Requests.Select(r => $"{r.Method} {r.Path}{r.Query}|{r.Body}"));
    }

    [Fact]
    public async Task Ha_rules_realms_factors_acme_and_mappings()
    {
        var api = new Fake(r => (r.Method, r.Path) switch
        {
            ("GET", "cluster/ha/rules") => Data("""[{"rule":"pin","type":"node-affinity","resources":"vm:100,ct:101","nodes":"pve1:2,pve2","strict":1},{"rule":"apart","type":"resource-affinity","resources":"vm:100,vm:102","affinity":"negative","disable":1}]"""),
            ("GET", "access/tfa") => Data("""[{"userid":"alice@pve","entries":[{"id":"t1","type":"totp","description":"phone","created":1700000000,"enable":1}],"totp-locked":1},{"userid":"bob@pve","entries":[]}]"""),
            ("POST", "access/domains/corp/sync") => Data("\"UPID:pve:1:2:3:auth-realm-sync:corp:root@pam:\""),
            ("GET", "cluster/acme/meta") => new HttpResponseMessage(HttpStatusCode.NotImplemented) { Content = new StringContent("{}") },
            ("GET", "cluster/acme/tos") => Data("\"https://ca.example/tos.pdf\""),
            ("GET", "cluster/acme/plugins") => Data($$"""[{"plugin":"cf","type":"dns","api":"cf","data":"{{Convert.ToBase64String(Encoding.UTF8.GetBytes("CF_Token=abc\nCF_Account_ID=1\n"))}}"},{"plugin":"standalone","type":"standalone"}]"""),
            ("GET", "cluster/mapping/usb") => Data("""[{"id":"token","description":"YubiKey","map":["node=pve1,id=1050:0407"]}]"""),
            _ => Data("null"),
        });
        using var client = api.Client();

        var rules = await client.HaRulesAsync(Ct);
        Assert.Equal(["apart", "pin"], rules.Select(r => r.Rule));
        Assert.True(rules[0] is { Type: "resource-affinity", Disabled: true } && rules[0].Get("affinity") == "negative");
        Assert.Equal("vm:100,ct:101", rules[1].Resources);
        await client.UpdateHaRuleAsync("pin", new Dictionary<string, string> { ["type"] = "node-affinity", ["nodes"] = "pve2" }, ["strict"], Ct);
        Assert.Contains(api.Requests, r => r is { Method: "PUT", Path: "cluster/ha/rules/pin", Body: "type=node-affinity&nodes=pve2&delete=strict" });

        var (factors, locked) = await client.TfaAsync(Ct);
        Assert.Equal(new PveTfaEntry("alice@pve", "t1", "totp", "phone", DateTimeOffset.FromUnixTimeSeconds(1700000000), true), Assert.Single(factors));
        Assert.Equal(["alice@pve"], locked);
        await client.DeleteTfaAsync("alice@pve", "t1", "mine", Ct);
        Assert.Contains(api.Requests, r => r is { Method: "DELETE", Query: "?password=mine" } && r.Path.EndsWith("/t1", StringComparison.Ordinal));

        await client.SyncRealmAsync("corp", "both", removeVanished: true, enableNew: true, dryRun: false, Ct);
        Assert.Contains(api.Requests, r => r is { Path: "access/domains/corp/sync", Body: "scope=both&enable-new=1&dry-run=0&remove-vanished=acl%3Bentry%3Bproperties" });

        Assert.Equal(("https://ca.example/tos.pdf", false), await client.AcmeMetaAsync("https://ca.example/dir", Ct)); // the older call
        var plugin = Assert.Single(await client.AcmePluginsAsync(Ct)); // DNS plugins only
        Assert.Equal(("cf", "CF_Token=abc\nCF_Account_ID=1"), (plugin.Id, plugin.Data));
        await client.SaveAcmePluginAsync("cf", "cf", "CF_Token=xyz", "30", false, create: false, Ct);
        var put = api.Requests.Single(r => r is { Method: "PUT", Path: "cluster/acme/plugins/cf" });
        Assert.Contains($"data={Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes("CF_Token=xyz\n")))}", put.Body);

        var token = Assert.Single(await client.MappingsAsync("usb", Ct));
        Assert.Equal(("token", "YubiKey", "1050:0407"), (token.Id, token.Description, token.DeviceOn("pve1")));
        await client.SaveMappingAsync("usb", "token", "YubiKey", ["node=pve1,id=1050:0407", "node=pve2,id=1050:0407"], create: true, Ct);
        Assert.Contains(api.Requests, r => r is { Method: "POST", Path: "cluster/mapping/usb", Body: "id=token&map=node%3Dpve1%2Cid%3D1050%3A0407&map=node%3Dpve2%2Cid%3D1050%3A0407&description=YubiKey" });
    }

    static HttpResponseMessage Data(string json) => new(HttpStatusCode.OK) { Content = new StringContent($"{{\"data\":{json}}}", Encoding.UTF8, "application/json") };

    sealed record Seen(string Method, string Path, string Query, string Body);

    sealed class Fake(Func<Seen, HttpResponseMessage?> respond) : HttpMessageHandler
    {
        public List<Seen> Requests { get; } = [];

        public PveClient Client() => new(new PveTarget(new Uri("https://pve:8006/"), "root@pam", PveAuthKind.ApiToken, "t", "s", null), this);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var seen = new Seen(request.Method.Method, request.RequestUri!.AbsolutePath["/api2/json/".Length..], request.RequestUri.Query,
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            lock (Requests) Requests.Add(seen);
            return respond(seen) ?? new HttpResponseMessage(HttpStatusCode.NotImplemented);
        }
    }
}
