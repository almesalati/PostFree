using System.Net;
using System.Text;
using PostFree.Core.Proxmox;

namespace PostFree.Core.Tests;

/// <summary>
/// Node administration and access control against a fake API: repositories (lines, the standard ones), the network with its pending
/// diff, DNS (blank servers deleted), users with their tokens, a new token's secret, permissions and pools as Proxmox takes them.
/// </summary>
public sealed class PveNodeAccessTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Node_repositories_network_and_dns()
    {
        var api = new Fake(r => (r.Method, r.Path) switch
        {
            ("GET", "nodes/pve/apt/repositories") => Data("""
                {"digest":"r1","files":[{"path":"/etc/apt/sources.list","repositories":[
                  {"Types":["deb"],"URIs":["http://deb.debian.org/debian"],"Suites":["bookworm"],"Components":["main","contrib"],"Enabled":1},
                  {"Types":["deb"],"URIs":["https://enterprise.proxmox.com/debian/pve"],"Suites":["bookworm"],"Components":["pve-enterprise"],"Enabled":0,"Comment":" off "}]}],
                 "standard-repos":[{"handle":"enterprise","name":"Enterprise","status":0},{"handle":"no-subscription","name":"No-Subscription","info":"Not for production"}]}
                """),
            ("GET", "nodes/pve/network") => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"iface":"vmbr0","type":"bridge","cidr":"10.0.0.2/24","bridge_ports":"eno1","autostart":1,"active":1}],"changes":"+auto vmbr1\n"}""", Encoding.UTF8, "application/json"),
            },
            ("PUT", "nodes/pve/network") => Data("\"UPID:pve:1:2:3:srvreload:networking:root@pam:\""),
            ("GET", "nodes/pve/journal") => Data("""["Jan 1 boot","Jan 1 pveproxy started"]"""),
            _ => Data("null"),
        });
        using var client = api.Client();

        var repos = await client.RepositoriesAsync("pve", Ct);
        Assert.Equal("r1", repos.Digest);
        Assert.Equal(["deb http://deb.debian.org/debian bookworm main contrib", "deb https://enterprise.proxmox.com/debian/pve bookworm pve-enterprise"], repos.Lines.Select(l => l.Line));
        Assert.True(repos.Lines[1] is { Enabled: false, Index: 1, Comment: "off", Path: "/etc/apt/sources.list" });
        Assert.Equal([("enterprise", (bool?)false), ("no-subscription", null)], repos.Standard.Select(s => (s.Handle, s.Configured)));
        await client.SetRepositoryAsync("pve", repos.Lines[1], true, repos.Digest, Ct);
        Assert.Contains(api.Requests, r => r is { Method: "POST", Body: "path=%2Fetc%2Fapt%2Fsources.list&index=1&enabled=1&digest=r1" });

        var (ifaces, changes) = await client.InterfacesAsync("pve", Ct);
        Assert.Equal("+auto vmbr1\n", changes);
        Assert.True(Assert.Single(ifaces) is { Iface: "vmbr0", Type: "bridge" } i && i.Get("bridge_ports") == "eno1" && i.Get("autostart") == "1");
        Assert.StartsWith("UPID:", await client.ApplyNetworkAsync("pve", Ct), StringComparison.Ordinal);

        await client.SetDnsAsync("pve", new PveDns("lan", "1.1.1.1", null, null), Ct);
        Assert.Contains(api.Requests, r => r is { Method: "PUT", Path: "nodes/pve/dns", Body: "search=lan&dns1=1.1.1.1&delete=dns2%2Cdns3" });
        Assert.Equal(["Jan 1 boot", "Jan 1 pveproxy started"], await client.JournalAsync("pve", 500, Ct));
        Assert.Contains(api.Requests, r => r.Query == "?lastentries=500");
    }

    [Fact]
    public async Task Users_tokens_permissions_and_pools()
    {
        var api = new Fake(r => (r.Method, r.Path) switch
        {
            ("GET", "access/users") => Data("""
                [{"userid":"root@pam","enable":1},
                 {"userid":"alice@pve","enable":0,"email":"a@x","groups":"admins,ops","expire":1900000000,"tokens":[{"tokenid":"ci","privsep":1,"comment":"pipeline"},{"tokenid":"all","privsep":0}]}]
                """),
            ("POST", _) when r.Path.Contains("/token/", StringComparison.Ordinal) => Data("""{"full-tokenid":"alice@pve!new","value":"0000-1111","info":{"privsep":1}}"""),
            ("GET", "access/roles") => Data("""[{"roleid":"PVEAuditor","privs":"Sys.Audit,VM.Audit","special":1},{"roleid":"Monitor","privs":"VM.Audit"}]"""),
            ("GET", "access/acl") => Data("""[{"path":"/vms/100","type":"group","ugid":"ops","roleid":"PVEVMUser","propagate":1}]"""),
            _ => Data("null"),
        });
        using var client = api.Client();

        var users = await client.UsersAsync(Ct);
        Assert.Equal(["alice@pve", "root@pam"], users.Select(u => u.UserId));
        var alice = users[0];
        Assert.True(alice is { Enabled: false, Email: "a@x", Realm: "pve" });
        Assert.Equal(["admins", "ops"], alice.Groups);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1900000000), alice.Expire);
        Assert.Equal([("all", false), ("ci", true)], alice.Tokens.Select(t => (t.TokenId, t.PrivilegeSeparated)));

        var (full, secret) = await client.CreateTokenAsync("alice@pve", "new", "ci", null, true, Ct);
        Assert.Equal(("alice@pve!new", "0000-1111"), (full, secret));
        Assert.Contains(api.Requests, r => r.Method == "POST" && r.Body == "privsep=1&comment=ci");

        var roles = await client.RolesAsync(Ct);
        Assert.True(roles[1] is { RoleId: "PVEAuditor", BuiltIn: true });
        Assert.Equal(["Sys.Audit", "VM.Audit"], roles[1].Privileges);
        Assert.Equal(new PvePermission("/vms/100", "group", "ops", "PVEVMUser", true), Assert.Single(await client.PermissionsAsync(Ct)));

        await client.SetPermissionAsync("/vms/100", "token", "alice@pve!ci", "PVEVMUser", false, true, Ct);
        Assert.Contains(api.Requests, r => r is { Method: "PUT", Path: "access/acl", Body: "path=%2Fvms%2F100&roles=PVEVMUser&tokens=alice%40pve%21ci&propagate=0&delete=1" });
        await client.UpdatePoolAsync("web", Ct, vmIds: [100, 101], storages: ["local-lvm"], remove: true);
        Assert.Contains(api.Requests, r => r is { Method: "PUT", Path: "pools", Body: "poolid=web&vms=100%2C101&storage=local-lvm&delete=1" });
        await client.SetPasswordAsync("alice@pve", "s3cret-pass", "mine", Ct);
        Assert.Contains(api.Requests, r => r is { Path: "access/password", Body: "userid=alice%40pve&password=s3cret-pass&confirmation-password=mine" });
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
