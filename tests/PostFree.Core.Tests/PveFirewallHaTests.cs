using System.Net;
using System.Text;
using PostFree.Core.Proxmox;

namespace PostFree.Core.Tests;

/// <summary>
/// Firewall (scopes, rules in order, moves as Proxmox counts them, the log's last lines, refs, aliases and IP sets), HA (resources,
/// live status, moves) and replication (jobs with the source node's last run) against a fake API.
/// </summary>
public sealed class PveFirewallHaTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Scopes_and_moves()
    {
        var guest = PveFirewallScope.Guest(new PveGuest("pve", PveGuestKind.Lxc, 101));
        Assert.Equal(("nodes/pve/lxc/101/firewall/rules", true, true), (guest.RulesPath, guest.HasSets, guest.HasLog));
        Assert.Equal("cluster/firewall/groups/web", PveFirewallScope.Group("web").RulesPath); // a group's rules are at its own path
        Assert.False(PveFirewallScope.Cluster.HasLog);
        Assert.False(PveFirewallScope.Node("pve").HasSets);
        Assert.Equal(PveFirewallScope.Guest(new PveGuest("pve", PveGuestKind.Lxc, 101)), guest);

        // Proxmox puts the rule before what is at moveto, counted with the rule still in place.
        Assert.Equal(2, PveFirewallOptions.MoveTo(0, 3, down: true));
        Assert.Null(PveFirewallOptions.MoveTo(2, 3, down: true));
        Assert.Equal(1, PveFirewallOptions.MoveTo(2, 3, down: false));
        Assert.Null(PveFirewallOptions.MoveTo(0, 3, down: false));
        Assert.Equal("enable", PveFirewallOptions.For(PveFirewallLevel.Guest)[0].Key);
    }

    [Fact]
    public async Task Firewall_rules_log_refs_and_sets()
    {
        var api = new Fake(r => (r.Method, r.Path) switch
        {
            ("GET", "cluster/firewall/rules") => Data("""[{"pos":1,"type":"in","action":"DROP","source":"+blocked","enable":0,"digest":"f1"},{"pos":0,"type":"in","action":"ACCEPT","macro":"SSH","enable":1,"digest":"f1"}]"""),
            ("GET", "nodes/pve/firewall/log") when r.Query == "?limit=1&start=0" => Raw("""{"total":1200,"data":[{"n":0,"t":"first"}]}"""),
            ("GET", "nodes/pve/firewall/log") => Data("""[{"n":700,"t":"line 700"},{"n":701,"t":"line 701"}]"""),
            ("GET", "nodes/pve/qemu/100/firewall/refs") => Data("""[{"type":"alias","name":"office","ref":"dc/office"},{"type":"ipset","name":"blocked","ref":"dc/blocked"}]"""),
            ("GET", "cluster/firewall/ipset/admins") => Data("""[{"cidr":"10.0.0.0/24","comment":"lan"},{"cidr":"10.0.0.9","nomatch":1}]"""),
            _ => Data("null"),
        });
        using var client = api.Client();
        var rules = await client.FirewallRulesAsync(PveFirewallScope.Cluster, Ct);
        Assert.Equal([0, 1], rules.Select(r => r.Pos));
        Assert.True(rules[0] is { Type: "in", Action: "ACCEPT", Enabled: true } && rules[0].Get("macro") == "SSH");
        Assert.False(rules[1].Enabled);

        await client.MoveFirewallRuleAsync(PveFirewallScope.Cluster, 0, 2, "f1", Ct);
        Assert.Contains(api.Requests, r => r is { Method: "PUT", Path: "cluster/firewall/rules/0", Body: "moveto=2&digest=f1" });
        await client.DeleteFirewallRuleAsync(PveFirewallScope.Cluster, 1, "f1", Ct);
        Assert.Contains(api.Requests, r => r is { Method: "DELETE", Path: "cluster/firewall/rules/1", Query: "?digest=f1" });

        Assert.Equal(["line 700", "line 701"], await client.FirewallLogAsync(PveFirewallScope.Node("pve"), 500, Ct));
        Assert.Contains(api.Requests, r => r.Query == "?limit=500&start=700"); // the last 500 of 1200

        Assert.Equal(["+dc/blocked", "dc/office"], await client.FirewallRefsAsync(PveFirewallScope.Guest(new PveGuest("pve", PveGuestKind.Qemu, 100)), Ct));

        Assert.Equal([new PveIpSetEntry("10.0.0.0/24", false, "lan"), new PveIpSetEntry("10.0.0.9", true, null)], await client.IpSetEntriesAsync(PveFirewallScope.Cluster, "admins", Ct));
        await client.SaveFirewallAliasAsync(PveFirewallScope.Cluster, "office", "hq", "192.168.1.0/24", null, Ct);
        Assert.Contains(api.Requests, r => r is { Method: "PUT", Path: "cluster/firewall/aliases/office", Body: "rename=hq&cidr=192.168.1.0%2F24&comment=" });
    }

    [Fact]
    public async Task Ha_and_replication()
    {
        var api = new Fake(r => (r.Method, r.Path) switch
        {
            ("GET", "cluster/ha/resources") => Data("""[{"sid":"ct:101","state":"stopped"},{"sid":"vm:100","state":"started","group":"prefer","max_restart":2}]"""),
            ("GET", "cluster/ha/status/current") => Data("""[{"id":"quorum","type":"quorum","status":"OK"},{"id":"service:vm:100","type":"service","sid":"vm:100","node":"pve1","crm_state":"started"}]"""),
            ("GET", "cluster/replication") => Data("""[{"id":"100-0","guest":100,"target":"pve2","schedule":"*/15","type":"local","source":"pve1"},{"id":"101-0","guest":101,"target":"pve1","disable":1}]"""),
            ("GET", "nodes/pve1/replication") => Data("""[{"id":"100-0","last_sync":1700000000,"next_sync":1700000900,"duration":3.5,"fail_count":2,"error":"no space"}]"""),
            ("GET", "nodes/pve2/replication") => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            _ => Data("null"),
        });
        using var client = api.Client();
        var resources = await client.HaResourcesAsync(Ct);
        Assert.Equal([100, 101], resources.Select(r => r.VmId));
        Assert.True(resources[0] is { State: "started", Sid: "vm:100" } && resources[0].Get("max_restart") == "2");
        Assert.Contains(await client.HaStatusAsync(Ct), s => s is { Type: "service", Sid: "vm:100", Node: "pve1", CrmState: "started" });
        Assert.Equal("ct:101", PveHa.Sid(new PveGuest("pve", PveGuestKind.Lxc, 101)));
        await client.HaMoveAsync("vm:100", "pve2", relocate: false, Ct);
        Assert.Contains(api.Requests, r => r is { Method: "POST", Body: "node=pve2" } && r.Path.StartsWith("cluster/ha/resources/vm", StringComparison.Ordinal) && r.Path.EndsWith("100/migrate", StringComparison.Ordinal));

        var jobs = await client.ReplicationsAsync(["pve1", "pve2"], Ct);
        Assert.Equal(["100-0", "101-0"], jobs.Select(j => j.Id));
        Assert.True(jobs[0] is { Guest: 100, Target: "pve2", Source: "pve1", FailCount: 2, Error: "no space", Duration: 3.5 });
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000), jobs[0].LastSync);
        Assert.True(jobs[1] is { Disabled: true, Schedule: "*/15", LastSync: null }); // a node that didn't answer leaves it without a run

        await client.CreateReplicationAsync("102-0", new Dictionary<string, string> { ["target"] = "pve2", ["schedule"] = "*/5" }, Ct);
        Assert.Contains(api.Requests, r => r is { Method: "POST", Path: "cluster/replication", Body: "id=102-0&type=local&target=pve2&schedule=%2A%2F5" });
    }

    static HttpResponseMessage Data(string json) => Raw($"{{\"data\":{json}}}");
    static HttpResponseMessage Raw(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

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
