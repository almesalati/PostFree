using System.Net;
using System.Text;
using PostFree.Core.Proxmox;

namespace PostFree.Core.Tests;

/// <summary>
/// Proxmox Backup Server through the same client (its token header, cookie, port, tasks on localhost, datastores, snapshots, prune),
/// Ceph (status in both osdmap shapes, the OSD tree) and SDN (pending values over the running ones) against a fake API.
/// </summary>
public sealed class PveBackupCephSdnTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void A_backup_server_connection_has_its_port_and_its_files_stay_as_they_were()
    {
        var pbs = new PveConnection { Url = "pbs.lan", Product = PveProduct.BackupServer, Auth = PveAuthKind.ApiToken, User = "backup@pbs", TokenId = "pf" };
        var target = PveTarget.From(pbs, "s", x => x);
        Assert.Equal((8007, true), (target.Url.Port, target.IsBackupServer));
        Assert.Equal(8006, PveTarget.From(new PveConnection { Url = "pve.lan" }, null, x => x).Url.Port);
        // A VE connection's file has no product key: existing workspaces read and write as before.
        Assert.DoesNotContain("product", System.Text.Json.JsonSerializer.Serialize(new PveConnection(), PostFree.Core.Storage.ModelJsonContext.Default.PveConnection), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"product\": \"BackupServer\"", System.Text.Json.JsonSerializer.Serialize(pbs, PostFree.Core.Storage.ModelJsonContext.Default.PveConnection), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Backup_server_datastores_snapshots_and_tasks()
    {
        var api = new Fake(r => (r.Method, r.Path) switch
        {
            ("GET", "status/datastore-usage") => Data("""[{"store":"main","total":1000,"used":250,"avail":750,"estimated-full-date":1900000000},{"store":"offsite","error":"not mounted"}]"""),
            ("GET", "admin/datastore") => Data("""[{"store":"main","comment":"daily backups"},{"store":"offsite","maintenance":"offline"}]"""),
            ("GET", "admin/datastore/main/snapshots") => Data("""[{"backup-type":"vm","backup-id":"100","backup-time":1700000000,"size":2048,"verification":{"state":"ok"},"protected":true},{"backup-type":"ct","backup-id":"101","backup-time":1700100000}]"""),
            ("GET", "nodes/localhost/tasks") => Data("""[{"upid":"UPID:pbs:1:2:3:garbage_collection:main:root@pam:","worker_type":"garbage_collection","worker_id":"main","user":"root@pam","starttime":1700000000,"status":"OK"}]"""),
            ("GET", "nodes/localhost/tasks/UPID:pbs:1:2:3:garbage_collection:main:root@pam:/status") or ("GET", "nodes/localhost/tasks/UPID%3Apbs%3A1%3A2%3A3%3Agarbage_collection%3Amain%3Aroot%40pam%3A/status") => Data("""{"status":"stopped","exitstatus":"OK"}"""),
            ("POST", "admin/datastore/main/prune-datastore") => Data("\"UPID:pbs:1:2:4:prune:main:root@pam:\""),
            _ => Data("null"),
        });
        using var client = api.Client(new PveTarget(new Uri("https://pbs:8007/"), "backup@pbs", PveAuthKind.ApiToken, "pf", "secret", null, PveProduct.BackupServer));

        var stores = await client.DatastoresAsync(Ct);
        Assert.True(stores[0] is { Store: "main", Total: 1000, Used: 250, Comment: "daily backups" } && stores[0].EstimatedFull == DateTimeOffset.FromUnixTimeSeconds(1900000000));
        Assert.True(stores[1] is { Store: "offsite", Total: null, Error: "not mounted", Maintenance: "offline" });
        Assert.Equal("PBSAPIToken=backup@pbs!pf:secret", api.Requests[0].Authorization); // not PVEAPIToken, and a colon before the secret

        var snaps = await client.SnapshotsAsync("main", "team-a", Ct);
        Assert.Equal(["ct/101", "vm/100"], snaps.Select(s => s.Group)); // newest first
        Assert.True(snaps[1] is { Verified: "ok", Protected: true, Size: 2048, Path: "vm/100/2023-11-14T22:13:20Z" });
        Assert.Contains(api.Requests, r => r.Query == "?ns=team-a");

        await client.SetSnapshotProtectedAsync("main", snaps[1], null, false, Ct);
        Assert.Contains(api.Requests, r => r is { Method: "PUT", Path: "admin/datastore/main/protected", Body: "backup-type=vm&backup-id=100&backup-time=1700000000&protected=0" });
        await client.DeleteSnapshotAsync("main", snaps[0], "team-a", Ct);
        Assert.Contains(api.Requests, r => r is { Method: "DELETE", Query: "?backup-type=ct&backup-id=101&backup-time=1700100000&ns=team-a" });
        await client.PruneDatastoreAsync("main", null, "keep-last=3, keep-daily=7", dryRun: true, Ct);
        Assert.Contains(api.Requests, r => r is { Path: "admin/datastore/main/prune-datastore", Body: "keep-last=3&keep-daily=7&dry-run=1" });

        var task = Assert.Single(await client.ClusterTasksAsync(Ct)); // a Backup Server's own tasks
        Assert.True(task is { Type: "garbage_collection", Id: "main", Status: "OK" });
        Assert.True((await client.TaskStatusAsync(task.Upid, Ct)).Succeeded);
        Assert.Contains(api.Requests, r => r.Path.StartsWith("nodes/localhost/tasks/", StringComparison.Ordinal)); // not nodes/pbs
    }

    [Fact]
    public async Task Ceph_status_osd_tree_and_sdn_pending()
    {
        var api = new Fake(r => (r.Method, r.Path) switch
        {
            ("GET", "nodes/pve1/ceph/status") => Data("""
                {"health":{"status":"HEALTH_WARN","checks":{"OSD_DOWN":{"severity":"HEALTH_WARN","summary":{"message":"1 osds down"}}}},
                 "pgmap":{"bytes_used":300,"bytes_total":1200,"num_pgs":128,"pgs_by_state":[{"state_name":"active+clean","count":120},{"state_name":"degraded","count":8}]},
                 "osdmap":{"osdmap":{"num_osds":3,"num_up_osds":2,"num_in_osds":3}}}
                """),
            ("GET", "nodes/pve2/ceph/status") => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("""{"message":"binary not installed"}""") },
            ("GET", "nodes/pve1/ceph/osd") => Data("""
                {"root":{"type":"root","name":"default","children":[
                  {"type":"host","name":"pve1","children":[{"id":0,"name":"osd.0","type":"osd","status":"up","in":1,"device_class":"ssd","percent_used":12.5,"total_space":1000}]},
                  {"type":"host","name":"pve2","children":[{"id":1,"name":"osd.1","type":"osd","status":"down","in":0}]}]}}
                """),
            ("GET", "cluster/sdn/zones") => Data("""[{"zone":"lab","type":"vlan","bridge":"vmbr0","state":"changed","pending":{"bridge":"vmbr1"}},{"zone":"web","type":"simple"}]"""),
            _ => Data("null"),
        });
        using var client = api.Client(new PveTarget(new Uri("https://pve:8006/"), "root@pam", PveAuthKind.ApiToken, "t", "s", null));

        var status = await client.CephStatusAsync("pve1", Ct);
        Assert.True(status is { Health: "HEALTH_WARN", Used: 300, Total: 1200, Osds: 3, OsdsUp: 2, OsdsIn: 3, Pgs: 128, PgStates: "120 active+clean, 8 degraded" }); // older Ceph's nested osdmap
        Assert.Equal(["HEALTH_WARN OSD_DOWN: 1 osds down"], status.Checks);
        Assert.Null(await client.CephStatusAsync("pve2", Ct)); // no Ceph there

        var osds = await client.CephOsdsAsync("pve1", Ct);
        Assert.Equal([("osd.0", "pve1", true, true), ("osd.1", "pve2", false, false)], osds.Select(o => (o.Name, o.Host, o.Up, o.In)));
        Assert.Equal((12.5, 1000L), (osds[0].UsedPercent!.Value, osds[0].Size!.Value));

        var zones = await client.SdnZonesAsync(Ct);
        Assert.Equal(("lab", "vlan", "vmbr1", "changed"), (zones[0].Id, zones[0].Type, zones[0].Get("bridge"), zones[0].State)); // the pending value, as it will be
        Assert.Null(zones[1].State);
        Assert.Contains(api.Requests, r => r.Query == "?pending=1");
        await client.CreateSdnAsync("vnets/lab1/subnets", new Dictionary<string, string> { ["subnet"] = "10.0.0.0/24", ["type"] = "subnet" }, Ct);
        Assert.Contains(api.Requests, r => r is { Method: "POST", Path: "cluster/sdn/vnets/lab1/subnets", Body: "subnet=10.0.0.0%2F24&type=subnet" });
    }

    static HttpResponseMessage Data(string json) => new(HttpStatusCode.OK) { Content = new StringContent($"{{\"data\":{json}}}", Encoding.UTF8, "application/json") };

    sealed record Seen(string Method, string Path, string Query, string Body, string? Authorization);

    sealed class Fake(Func<Seen, HttpResponseMessage?> respond) : HttpMessageHandler
    {
        public List<Seen> Requests { get; } = [];

        public PveClient Client(PveTarget target) => new(target, this);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var auth = request.Headers.TryGetValues("Authorization", out var values) ? values.FirstOrDefault() : null;
            var seen = new Seen(request.Method.Method, request.RequestUri!.AbsolutePath["/api2/json/".Length..], request.RequestUri.Query,
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken), auth);
            lock (Requests) Requests.Add(seen);
            return respond(seen) ?? new HttpResponseMessage(HttpStatusCode.NotImplemented);
        }
    }
}
