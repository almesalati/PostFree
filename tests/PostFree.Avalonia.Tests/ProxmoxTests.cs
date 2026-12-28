using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Proxmox;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The Proxmox VE pane against a fake API: rows from a poll (nodes, VMs, containers, templates), a poll that changes values only
/// (no rebuild), one that adds a guest, the filter; power actions with their task (a failure is a notification with the log), the
/// graphical console's placeholder, Add to Hosts (folder made once, hosts found again by their marker, hand-made hosts untouched),
/// the connection form (secret to local state only), and the guest's details tab (summary, snapshots tree, tasks). Plus the poll's
/// UI-thread cost on a 500-guest cluster.
/// </summary>
[Collection(nameof(DatabasesTests))]
public sealed class ProxmoxTests
{
    static readonly Guid ConnectionId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    /// <summary>A Proxmox cluster in a handler: guests to list and change, every request kept.</summary>
    internal sealed class FakePve : HttpMessageHandler
    {
        public List<string> Guests { get; } = [];
        public ConcurrentQueue<string> Requests { get; } = new();
        /// <summary>Power actions on this vmid fail as a task.</summary>
        public int FailingVmId { get; set; } = -1;
        /// <summary>The node's storages answer, when a test needs others (an ISO storage).</summary>
        public string? StoragesJson { get; set; }
        /// <summary>The Proxmox VE version the fake answers with (what the app offers follows it).</summary>
        public string Version { get; set; } = "8.3.1";
        public int ResourceCalls;

        public static string Guest(int vmid, string name, string type = "qemu", string status = "running", int template = 0, string node = "server", double cpu = 0.05, string tags = "") =>
            $$"""{"id":"{{type}}/{{vmid}}","type":"{{type}}","node":"{{node}}","vmid":{{vmid}},"name":"{{name}}","status":"{{status}}","cpu":{{cpu.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"maxcpu":2,"mem":1073741824,"maxmem":4294967296,"disk":0,"maxdisk":34359738368,"uptime":3600,"template":{{template}},"tags":"{{tags}}"}""";

        static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath["/api2/json/".Length..];
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue($"{request.Method} {path} {body}".Trim());
            if (path == "cluster/resources")
            {
                Interlocked.Increment(ref ResourceCalls);
                string[] nodes = [.. Guests.Select(g => g.Contains("\"node\":\"other\"") ? "other" : "server").Append("server").Distinct()];
                var all = nodes.Select(n => $$"""{"id":"node/{{n}}","type":"node","node":"{{n}}","status":"online","cpu":0.1,"maxcpu":8,"mem":8589934592,"maxmem":34359738368,"uptime":86400}""")
                    .Concat(Guests).Append("""{"id":"storage/server/local","type":"storage","node":"server","storage":"local","status":"available"}""");
                lock (Guests) return Json($"{{\"data\":[{string.Join(',', all)}]}}");
            }
            if (path.Contains("/status/", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                var vmid = path.Split('/')[3];
                return Json($"{{\"data\":\"UPID:server:0001:0002:65A1B2C3:qm{path.Split('/')[^1]}:{vmid}:root@pam:\"}}");
            }
            if (path.Contains("/tasks/", StringComparison.Ordinal) && path.EndsWith("/status", StringComparison.Ordinal))
            {
                var failed = Uri.UnescapeDataString(path).Contains($":{FailingVmId}:", StringComparison.Ordinal);
                return Json($"{{\"data\":{{\"status\":\"stopped\",\"exitstatus\":\"{(failed ? "VM is locked (backup)" : "OK")}\"}}}}");
            }
            if (path.Contains("/tasks/", StringComparison.Ordinal) && path.EndsWith("/log", StringComparison.Ordinal))
                return Json("""{"data":[{"n":1,"t":"trying to acquire lock..."},{"n":2,"t":"TASK ERROR: VM is locked (backup)"}]}""");
            if (request.Method == HttpMethod.Put && path == "nodes/server/network") return Json("""{"data":"UPID:server:0009:000A:65A1B2C9:srvreload:networking:root@pam:"}""");
            if (request.Method == HttpMethod.Post && path.Contains("/token/", StringComparison.Ordinal)) return Json("""{"data":{"full-tokenid":"alice@pve!deploy","value":"aaaa-bbbb"}}""");
            if (request.Method == HttpMethod.Post && path.StartsWith("nodes/server/services/", StringComparison.Ordinal))
                return Json("""{"data":"UPID:server:000B:000C:65A1B2CA:srvrestart:pveproxy:root@pam:"}""");
            if (request.Method == HttpMethod.Put) return Json("""{"data":null}""");
            if (path == "nodes/server/storage/local/content" && request.RequestUri.Query.Contains("content=vztmpl", StringComparison.Ordinal))
                return Json("""{"data":[{"volid":"local:vztmpl/debian-12-standard_12.7-1_amd64.tar.zst","content":"vztmpl","size":125000000},{"volid":"local:vztmpl/alpine-3.20-default_20240908_amd64.tar.xz","content":"vztmpl","size":3000000}]}""");
            if (request.Method == HttpMethod.Post && path == "nodes/server/lxc") return Json("""{"data":"UPID:server:000F:0010:65A1B2CC:vzcreate:9901:root@pam:"}""");
            if (request.Method == HttpMethod.Post && path == "nodes/server/qemu/9000/clone") return Json("""{"data":"UPID:server:0005:0006:65A1B2C5:qmclone:9000:root@pam:"}""");
            return path switch
            {
                "nodes/server/qemu/9000/config" or "nodes/server/qemu/9901/config" => Json("""{"data":{"name":"debian-tpl","ostype":"l26","cores":2,"memory":2048,"digest":"t1","scsi0":"local-lvm:base-9000-disk-0,size=3G","ide2":"local-lvm:vm-9000-cloudinit,media=cdrom","boot":"order=scsi0","net0":"virtio=AA:BB,bridge=vmbr0","ciuser":"debian","ipconfig0":"ip=dhcp","sshkeys":"ssh-ed25519%20AAAAtpl%20ops%40lab%0A"}}"""),
                "storage" when request.Method == HttpMethod.Post => Json("""{"data":null}"""),
                "storage" => Json("""{"data":[{"storage":"local-lvm","type":"lvmthin","vgname":"pve","thinpool":"data","content":"images,rootdir"},{"storage":"nas","type":"nfs","server":"10.0.0.2","export":"/pve","content":"backup","disable":1}]}"""),
                "nodes/server/storage/local-lvm/content" => Json("""{"data":[{"volid":"local-lvm:vm-100-disk-0","content":"images","size":34359738368,"vmid":100,"format":"raw"}]}"""),
                "nodes/server/disks/list" => Json("""{"data":[{"devpath":"/dev/sda","model":"SSD","size":512110190592,"type":"ssd","health":"PASSED","used":"LVM","gpt":1},{"devpath":"/dev/sdb","model":"HDD","size":1000204886016,"type":"hdd","health":"FAILED","used":""}]}"""),
                "nodes/server/scan/nfs" => Json("""{"data":[{"path":"/pve"},{"path":"/media"}]}"""),
                "nodes/server/storage" => Json(StoragesJson ?? """{"data":[{"storage":"local-lvm","content":"images,rootdir","active":1}]}"""),
                "nodes/server/storage/local/content" => Json("""{"data":[{"volid":"local:iso/Win11_23H2.iso","content":"iso","size":6000000000},{"volid":"local:iso/virtio-win.iso","content":"iso","size":700000000},{"volid":"local:iso/debian-12.iso","content":"iso","size":650000000}]}"""),
                "nodes/server/qemu" when request.Method == HttpMethod.Post => Json("""{"data":"UPID:server:000D:000E:65A1B2CB:qmcreate:9901:root@pam:"}"""),
                "nodes/server/qemu/100/config" => Json("""{"data":{"name":"web","ostype":"l26","cores":2,"memory":2048,"digest":"d1","onboot":1,"scsi0":"local-lvm:vm-100-disk-0,size=32G","ide2":"none,media=cdrom","net0":"virtio=BC:24:11:00:00:01,bridge=vmbr0","agent":"1"}}"""),
                "nodes/server/qemu/100/pending" => Json("""{"data":[{"key":"name","value":"web"},{"key":"cores","value":2},{"key":"memory","value":2048,"pending":4096},{"key":"scsi0","value":"local-lvm:vm-100-disk-0,size=32G"},{"key":"ide2","value":"none,media=cdrom"},{"key":"net0","value":"virtio=BC:24:11:00:00:01,bridge=vmbr0"},{"key":"agent","value":"1"},{"key":"digest","value":"d1"}]}"""),
                "nodes/server/network" when request.Method == HttpMethod.Post => Json("""{"data":null}"""),
                "nodes/server/network" => Json("""{"data":[{"iface":"vmbr0","type":"bridge","cidr":"192.168.1.2/24","bridge_ports":"eno1","autostart":1,"active":1},{"iface":"vmbr1","type":"bridge"}],"changes":"+auto vmbr1\n"}"""),
                "nodes/server/dns" => Json("""{"data":{"search":"lan","dns1":"1.1.1.1"}}"""),
                "nodes/server/time" => Json("""{"data":{"timezone":"Europe/Berlin","time":1700000000}}"""),
                "nodes/server/apt/update" => Json("""{"data":[{"Package":"pve-manager","OldVersion":"8.2.4","Version":"8.2.7","Title":"Proxmox VE manager","Origin":"Proxmox"}]}"""),
                "nodes/server/apt/repositories" => Json("""{"data":{"digest":"r1","files":[{"path":"/etc/apt/sources.list","repositories":[{"Types":["deb"],"URIs":["http://deb.debian.org/debian"],"Suites":["bookworm"],"Components":["main"],"Enabled":1}]}],"standard-repos":[{"handle":"enterprise","name":"Enterprise","status":0},{"handle":"no-subscription","name":"No-Subscription"}]}}"""),
                "nodes/server/services" => Json("""{"data":[{"service":"pveproxy","desc":"PVE API Proxy Server","state":"running","active-state":"active","unit-state":"enabled"},{"service":"postfix","state":"dead","active-state":"inactive"}]}"""),
                "nodes/server/journal" => Json("""{"data":["Nov 11 10:00 pveproxy started","Nov 11 10:01 kernel: error on sdb","Nov 11 10:02 cron ran"]}"""),
                "nodes/server/certificates/info" => Json("""{"data":[{"filename":"pveproxy-ssl.pem","subject":"CN=pve.lan","issuer":"CN=Proxmox Virtual Environment","notafter":1700000000,"san":["pve.lan"]}]}"""),
                "access/users" => Json("""{"data":[{"userid":"root@pam","enable":1},{"userid":"alice@pve","enable":1,"groups":"ops","tokens":[{"tokenid":"ci","privsep":1}]}]}"""),
                "access/groups" => Json("""{"data":[{"groupid":"ops","users":"alice@pve"}]}"""),
                "access/roles" => Json("""{"data":[{"roleid":"Administrator","privs":"VM.Audit,VM.PowerMgmt,Sys.Audit","special":1},{"roleid":"PVEVMUser","privs":"VM.Audit,VM.PowerMgmt","special":1}]}"""),
                "access/acl" => Json("""{"data":[{"path":"/","type":"user","ugid":"alice@pve","roleid":"Administrator","propagate":1}]}"""),
                "access/domains" => Json("""{"data":[{"realm":"pam","type":"pam","comment":"Linux PAM"},{"realm":"pve","type":"pve","comment":"Proxmox VE"}]}"""),
                "pools" => Json("""{"data":[{"poolid":"web","comment":"front ends"}]}"""),
                "nodes/server/qemu/100/agent/ping" => Json("""{"data":{"result":{}}}"""),
                "nodes/server/qemu/100/agent/get-osinfo" => Json("""{"data":{"result":{"pretty-name":"Debian GNU/Linux 12 (bookworm)","kernel-release":"6.1.0-18-amd64"}}}"""),
                "nodes/server/qemu/100/agent/get-host-name" => Json("""{"data":{"result":{"host-name":"web"}}}"""),
                "nodes/server/qemu/100/agent/get-fsinfo" => Json("""{"data":{"result":[{"mountpoint":"/","type":"ext4","used-bytes":1073741824,"total-bytes":10737418240}]}}"""),
                "nodes/server/qemu/100/agent/get-users" => Json("""{"data":{"result":[]}}"""),
                "nodes/server/qemu/100/agent/fsfreeze-status" => Json("""{"data":{"result":"thawed"}}"""),
                "nodes/server/qemu/100/agent/exec" => Json("""{"data":{"pid":7}}"""),
                "nodes/server/qemu/100/agent/exec-status" => Json("""{"data":{"exited":1,"exitcode":0,"out-data":"up 3 days\n"}}"""),
                "cluster/firewall/rules" or "cluster/ha/resources" or "nodes/server/replication/100-0/schedule_now" or "cluster/ha/rules" or "access/domains" or "cluster/acme/plugins"
                    when request.Method == HttpMethod.Post => Json("""{"data":null}"""),
                "version" => Json($$$"""{"data":{"version":"{{{Version}}}","release":"x"}}"""),
                "cluster/ha/rules" when Version.StartsWith('9') => Json("""{"data":[{"rule":"pin-web","type":"node-affinity","resources":"vm:100","nodes":"server:2"}]}"""),
                "cluster/mapping/usb" => Json("""{"data":[{"id":"token","description":"YubiKey","map":["node=server,id=1050:0407"]}]}"""),
                "cluster/mapping/pci" => Json("""{"data":[]}"""),
                "nodes/server/hardware/usb" => Json("""{"data":[{"vendid":"0x1050","prodid":"0x0407","product":"YubiKey","busnum":1,"usbpath":"2"}]}"""),
                "access/tfa" => Json("""{"data":[{"userid":"alice@pve","entries":[{"id":"t1","type":"totp","description":"phone"}]}]}"""),
                "cluster/acme/challenge-schema" => Json("""{"data":[{"id":"cf","name":"Cloudflare","type":"dns","schema":{"fields":{"CF_Token":{},"CF_Account_ID":{}}}}]}"""),
                "cluster/acme/plugins" => Json("""{"data":[]}"""),
                "admin/datastore/main/gc" when request.Method == HttpMethod.Post => Json("""{"data":"UPID:pbs:0001:0002:65A1B2D0:garbage_collection:main:root@pam:"}"""),
                "status/datastore-usage" => Json("""{"data":[{"store":"main","total":1000,"used":400,"avail":600}]}"""),
                "admin/datastore" => Json("""{"data":[{"store":"main","comment":"nightly"}]}"""),
                "admin/datastore/main/namespace" => Json("""{"data":[{"ns":""}]}"""),
                "admin/datastore/main/snapshots" => Json("""{"data":[{"backup-type":"vm","backup-id":"100","backup-time":1700000000,"size":2048,"verification":{"state":"failed"}}]}"""),
                "admin/verify" => Json("""{"data":[{"id":"v-daily","store":"main","schedule":"daily","last-run-state":"ok"}]}"""),
                "admin/sync" or "admin/prune" or "nodes/localhost/rrd" or "nodes/localhost/tasks" or "cluster/sdn/vnets" or "cluster/sdn/controllers" => Json("""{"data":[]}"""),
                "nodes/server/ceph/status" => Json("""{"data":{"health":{"status":"HEALTH_OK","checks":{}},"pgmap":{"bytes_used":100,"bytes_total":1000,"num_pgs":32},"osdmap":{"num_osds":3,"num_up_osds":3,"num_in_osds":3}}}"""),
                "cluster/ceph/flags" => Json("""{"data":[{"name":"noout","value":0,"description":"OSDs will not automatically be marked out"}]}"""),
                "nodes/server/ceph/osd" => Json("""{"data":{"root":{"type":"root","children":[{"type":"host","name":"server","children":[{"id":0,"name":"osd.0","type":"osd","status":"up","in":1}]}]}}}"""),
                "cluster/sdn/zones" => Json("""{"data":[{"zone":"lab","type":"vlan","bridge":"vmbr0","state":"new"}]}"""),
                "cluster/firewall/rules" => Json("""{"data":[{"pos":0,"type":"in","action":"ACCEPT","macro":"SSH","enable":1,"digest":"f1"},{"pos":1,"type":"in","action":"DROP","source":"+dc/blocked","enable":0,"digest":"f1"}]}"""),
                "cluster/firewall/options" => Json("""{"data":{"enable":0,"policy_in":"DROP"}}"""),
                "cluster/firewall/macros" => Json("""{"data":[{"macro":"HTTPS","descr":"Web over TLS"},{"macro":"SSH","descr":"Secure shell"}]}"""),
                "cluster/firewall/refs" => Json("""{"data":[{"type":"alias","name":"office","ref":"dc/office"},{"type":"ipset","name":"blocked","ref":"dc/blocked"}]}"""),
                "cluster/firewall/groups" => Json("""{"data":[{"group":"web","comment":"web servers"}]}"""),
                "nodes/server/qemu/100/firewall/rules" => Json("""{"data":[]}"""),
                "nodes/server/qemu/100/firewall/options" => Json("""{"data":{"enable":1}}"""),
                "cluster/ha/resources" => Json("""{"data":[{"sid":"vm:100","state":"started","group":"prefer"}]}"""),
                "cluster/ha/status/current" => Json("""{"data":[{"id":"quorum","type":"quorum","status":"OK"},{"id":"service:vm:100","type":"service","sid":"vm:100","node":"server","crm_state":"started"}]}"""),
                "cluster/ha/groups" => Json("""{"data":[{"group":"prefer","nodes":"server:2","restricted":0}]}"""),
                "cluster/replication" => Json("""{"data":[{"id":"100-0","guest":100,"target":"other","schedule":"*/15","type":"local","source":"server"}]}"""),
                "nodes/server/replication" => Json("""{"data":[{"id":"100-0","last_sync":1700000000,"next_sync":1700000900,"duration":3.2}]}"""),
                "cluster/backup" when request.Method == HttpMethod.Post => Json("""{"data":null}"""),
                "cluster/backup" => Json("""{"data":[{"id":"backup-1","schedule":"21:00","storage":"nas","all":1,"mode":"snapshot","compress":"zstd","comment":"nightly","enabled":1}]}"""),
                "cluster/backup-info/not-backed-up" => Json("""{"data":[{"vmid":102,"name":"win","type":"qemu"}]}"""),
                "nodes/server/vzdump" => Json("""{"data":"UPID:server:0007:0008:65A1B2C7:vzdump::root@pam:"}"""),
                "nodes/server/qemu/102/config" => Json("""{"data":{"name":"win","ostype":"win11","cores":4,"memory":8192}}"""),
                "nodes/server/lxc/101/config" => Json("""{"data":{"hostname":"db","ostype":"debian","cores":1,"memory":512}}"""),
                "nodes/server/qemu/100/agent/network-get-interfaces" => Json("""{"data":{"result":[{"name":"lo","ip-addresses":[{"ip-address":"127.0.0.1"}]},{"name":"eth0","ip-addresses":[{"ip-address":"192.168.1.10"}]}]}}"""),
                "nodes/server/qemu/102/agent/network-get-interfaces" => Json("""{"data":{"result":[{"name":"Ethernet","ip-addresses":[{"ip-address":"192.168.1.12"}]}]}}"""),
                "nodes/server/lxc/101/interfaces" => Json("""{"data":[{"name":"eth0","inet":"192.168.1.11/24"}]}"""),
                "nodes/server/qemu/100/snapshot" => Json("""{"data":[{"name":"current","parent":"upgrade","description":"You are here!"},{"name":"base","snaptime":1700000000,"description":"clean install"},{"name":"upgrade","parent":"base","snaptime":1700100000,"vmstate":1}]}"""),
                "nodes/server/qemu/100/vncproxy" => Json("""{"data":{"port":5900,"ticket":"PVEVNC:abc","password":"secret12"}}"""),
                "nodes/server/rrddata" => Json("""{"data":[{"time":1700000000,"cpu":0.1,"memused":1000,"memtotal":4000,"loadavg":0.5}]}"""),
                "nodes/server/qemu/100/rrddata" => Json("""{"data":[{"time":1700000000,"cpu":0.1,"mem":1000,"maxmem":4000,"netin":10,"netout":20,"diskread":1,"diskwrite":2},{"time":1700000060,"cpu":0.2,"mem":1100,"maxmem":4000,"netin":12,"netout":22,"diskread":3,"diskwrite":4}]}"""),
                "cluster/tasks" => Json("""{"data":[{"upid":"UPID:server:0001:0002:65A1B2C3:qmstart:100:root@pam:","node":"server","type":"qmstart","id":"100","user":"root@pam","starttime":1700000000,"endtime":1700000005,"status":"OK"},{"upid":"UPID:server:0003:0004:65A1B2C4:vzdump:101:root@pam:","node":"server","type":"vzdump","id":"101","user":"root@pam","starttime":1700000000}]}"""),
                "cluster/nextid" => Json("""{"data":"9901"}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotImplemented) { Content = new StringContent($"{{\"message\":\"not faked: {path}\"}}") },
            };
        }
    }

    internal static (string Root, WorkspaceStore Store) Workspace()
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-pve-ui-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Proxmox");
        var store = new WorkspaceStore(root);
        var lab = new PveGroup { Name = "Lab" };
        store.Save(lab, store.ProxmoxPath);
        store.Save(new PveConnection { Id = ConnectionId, Name = "homelab", Url = "https://pve.lan:8006", User = "root@pam", Auth = PveAuthKind.ApiToken, TokenId = "pf" }, lab.Path);
        return (root, store);
    }

    internal static FakePve Cluster()
    {
        var api = new FakePve();
        api.Guests.AddRange([FakePve.Guest(100, "web", tags: "prod"), FakePve.Guest(101, "db", "lxc"), FakePve.Guest(102, "win", status: "stopped"), FakePve.Guest(9000, "debian-tpl", status: "stopped", template: 1)]);
        return api;
    }

    static async Task<(Window Window, MainViewModel Main, WorkspaceViewModel Ws, ProxmoxViewModel Pve, PveSession Session)> OpenAsync(string root, FakePve api)
    {
        var (window, main, ws) = await Open(root);
        var pve = ws.Proxmox;
        await pve.WhenIdle;
        pve.ClientFactory = t => new PveClient(t, api);
        var c = pve.Connections.Single();
        pve.SetSecret(c, "token-secret");
        var s = pve.Session(c.Id)!;
        await pve.PollAsync(s);
        return (window, main, ws, pve, s);
    }

    /// <summary>Shows the pane (a toggle: the layout saved by an earlier test may show it already).</summary>
    static async Task ShowPaneAsync(Window window, MainViewModel main)
    {
        await Settle(2);
        if (!window.GetVisualDescendants().OfType<ProxmoxPaneView>().Any(v => v.IsEffectivelyVisible)) main.TogglePanelCommand.Execute(MainViewModel.ProxmoxPanel);
        await Settle(6);
    }

    static string[] Names(ProxmoxViewModel vm) => [.. vm.Rows.Select(r => new string(' ', r.Depth) + r.Name)];

    [Fact]
    public Task Pane_rows_come_from_the_poll_and_later_polls_change_values_in_place() => Sta.Run(async () =>
    {
        var (root, store) = Workspace();
        var api = Cluster();
        var (window, main, ws, pve, s) = await OpenAsync(root, api);
        try
        {
            Assert.Null(s.Error);
            Assert.Equal(["Lab", " homelab", "  server", "   Virtual machines", "    web", "    win", "   Containers", "    db", "   Templates"], Names(pve));
            var web = pve.Rows.Single(r => r.Name == "web");
            Assert.True(web is { IsVm: true, IsRunning: true, Tags: "prod" });
            Assert.Equal("5% · 25%", web.Detail); // CPU · memory
            Assert.Contains("memory 1.0 GiB/4.0 GiB", web.Tip);
            Assert.Equal("2/3", pve.Rows.Single(r => r.IsConnection).Detail); // running of guests (templates aside)

            // Values change: same list, same row objects, new values.
            var rows = pve.Rows;
            api.Guests[0] = FakePve.Guest(100, "web", status: "stopped", tags: "prod");
            await pve.PollAsync(s);
            Assert.Same(rows, pve.Rows);
            Assert.Same(web, pve.Rows.Single(r => r.Name == "web"));
            Assert.True(web.IsDown);
            Assert.Null(web.Detail);

            // A new guest goes into the list; the rows that were there stay.
            var count = pve.Rows.Count;
            api.Guests.Add(FakePve.Guest(103, "cache", "lxc"));
            await pve.PollAsync(s);
            Assert.Equal(count + 1, pve.Rows.Count);
            Assert.Same(web, pve.Rows.Single(r => r.Name == "web"));
            Assert.Equal(["    db", "    cache"], Names(pve).SkipWhile(n => n != "   Containers").Skip(1).TakeWhile(n => n.StartsWith("    ", StringComparison.Ordinal)));

            // Templates open on demand; the filter shows matches under their parents.
            pve.ToggleCommand.Execute(pve.Rows.Single(r => r.Name == "Templates"));
            Assert.Contains("    debian-tpl", Names(pve));
            pve.Filter = "prod";
            Assert.Equal(["Lab", " homelab", "  server", "   Virtual machines", "    web"], Names(pve));
            pve.Filter = "";

            // The pane renders its rows; quick open finds guests.
            await ShowPaneAsync(window, main);
            var pane = window.GetVisualDescendants().OfType<ProxmoxPaneView>().Single(v => v.IsEffectivelyVisible);
            Assert.True(pve.IsPaneShown);
            Assert.Contains(pane.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "web");
            main.Palette.Open(PaletteMode.Requests);
            main.Palette.Query = "cache";
            Assert.Contains(main.Palette.Items, i => i.Payload is PveRow { Name: "cache" });
            main.Palette.IsOpen = false;

            // The secret is local state, never in the workspace files.
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(f => !f.Contains(".postfree", StringComparison.Ordinal) && !f.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
                Assert.DoesNotContain("token-secret", File.ReadAllText(file));
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Names_keep_their_room_in_a_narrow_pane() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var (window, main, ws, pve, s) = await OpenAsync(root, Cluster());
        var pane = new Window { Width = 240, Height = 500, Content = new ProxmoxPaneView { DataContext = pve } };
        try
        {
            pane.Show();
            await Settle(6);
            var texts = pane.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).ToList();
            foreach (var name in (string[])["web", "db", "win"])
                Assert.All(texts.Single(t => t.Text == name).TextLayout.TextLines, l => Assert.False(l.HasCollapsed));
            if (Environment.GetEnvironmentVariable("PF_SHOT") is { } shot) { using var f = pane.CaptureRenderedFrame()!; f.Save(shot, new Avalonia.Media.Imaging.PngBitmapEncoderOptions()); }
        }
        finally
        {
            pane.Close();
            Close(window, root);
        }
    });

    [Fact]
    public Task Details_tabs_come_back_with_the_session() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var (window, main, ws, pve, s) = await OpenAsync(root, Cluster());
        try
        {
            pve.OpenDetails(pve.Rows.Single(r => r.Name == "web"));
            ws.SelectedTab!.SubTab = PveGuestTabViewModel.HardwareTab;
            pve.OpenDetails(pve.Rows.Single(r => r.IsNode));
            pve.OpenDetails(pve.Rows.Single(r => r.IsConnection));
            pve.OpenNetworkMap(ConnectionId, null);
            var titles = ws.Tabs.OfType<PveTabBase>().Select(t => t.Title).ToArray();
            ws.SaveSessionNow();

            var again = new WorkspaceViewModel(await Task.Run(() => WorkspaceViewModel.Load(root)));
            var tabs = again.Tabs.OfType<PveTabBase>().ToList();
            Assert.Equal([typeof(PveGuestTabViewModel), typeof(PveNodeTabViewModel), typeof(PveClusterTabViewModel), typeof(PveTopologyTabViewModel)], tabs.Select(t => t.GetType()));
            Assert.Equal(titles, tabs.Select(t => t.Title));
            Assert.Equal((100, PveGuestTabViewModel.HardwareTab), (((PveGuestTabViewModel)tabs[0]).VmId, tabs[0].SubTab));
            Assert.Equal("server", ((PveNodeTabViewModel)tabs[1]).Node);
            await again.Proxmox.WhenIdle;
            Assert.All(tabs, t => Assert.NotNull(t.Session));
            await again.CloseAsync();
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Power_actions_run_tasks_and_a_failure_notifies_with_the_log() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var api = Cluster();
        var (window, _, ws, pve, s) = await OpenAsync(root, api);
        List<(string Title, string Message, UiNotice Kind)> notices = [];
        Ui.NotifyOverride = (t, m, k) => notices.Add((t, m, k));
        List<string> opened = [];
        Ui.OpenUrlOverride = opened.Add;
        try
        {
            var win = pve.Rows.Single(r => r.Name == "win");
            await pve.StartCommand.ExecuteAsync(win);
            Assert.Contains(api.Requests, r => r.StartsWith("POST nodes/server/qemu/102/status/start", StringComparison.Ordinal));
            Assert.Empty(notices);
            Assert.Null(win.Busy);

            // Stop asks first: declined, nothing is sent.
            Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.None);
            await pve.StopCommand.ExecuteAsync(pve.Rows.Single(r => r.Name == "web"));
            Assert.DoesNotContain(api.Requests, r => r.Contains("100/status/stop", StringComparison.Ordinal));
            Ui.ContentDialogOverride = null;

            // A task that fails: a notification.
            api.FailingVmId = 101;
            await pve.ShutdownCommand.ExecuteAsync(pve.Rows.Single(r => r.Name == "db"));
            var failure = Assert.Single(notices);
            Assert.Equal(("Shut down db failed", UiNotice.Error), (failure.Title, failure.Kind));
            Assert.Contains("VM is locked", failure.Message);

            // Bulk: the selection's guests.
            var web = pve.Rows.Single(r => r.Name == "web");
            pve.Selection = [web, pve.Rows.Single(r => r.Name == "win")];
            await pve.RebootCommand.ExecuteAsync(web);
            Assert.Contains(api.Requests, r => r.StartsWith("POST nodes/server/qemu/100/status/reboot", StringComparison.Ordinal));
            Assert.Contains(api.Requests, r => r.StartsWith("POST nodes/server/qemu/102/status/reboot", StringComparison.Ordinal));
            pve.Selection = [];

            // The graphical console: a VNC tab per guest, which asks for a fresh ticket as it connects; the browser is the other way.
            await pve.OpenGraphicalConsoleAsync(web.Guest);
            var vnc = Assert.Single(ws.Tabs.OfType<VncTabViewModel>());
            Assert.Equal($"pve:{ConnectionId}:server:100", vnc.Key);
            await Until(() => api.Requests.Any(r => r.StartsWith("POST nodes/server/qemu/100/vncproxy", StringComparison.Ordinal)), "the console ticket");
            await pve.OpenGraphicalConsoleAsync(web.Guest);
            Assert.Single(ws.Tabs.OfType<VncTabViewModel>());
            vnc.CloseCommand.Execute(null);
            await pve.OpenInBrowserCommand.ExecuteAsync(web);
            Assert.Equal(["https://pve.lan:8006/?console=kvm&novnc=1&vmid=100&node=server"], opened);
        }
        finally
        {
            (Ui.NotifyOverride, Ui.OpenUrlOverride) = (null, null);
            Close(window, root);
        }
    });

    [Fact]
    public Task Add_to_hosts_makes_the_folder_once_and_updates_synced_hosts_only() => Sta.Run(async () =>
    {
        var (root, store) = Workspace();
        store.Save(new HostModel { Name = "web", Address = "10.9.9.9", Labels = ["mine"] }, store.HostsPath); // made by hand, same name
        var api = Cluster();
        var (window, _, ws, pve, s) = await OpenAsync(root, api);
        Ui.NotifyOverride = (_, _, _) => { };
        try
        {
            await ws.Hosts.WhenIdle;
            await pve.SyncAllGuestsCommand.ExecuteAsync(pve.Rows.Single(r => r.IsConnection));
            await ws.Hosts.WhenIdle;
            await pve.WhenIdle;
            var folder = Assert.Single(ws.Hosts.Tree.AllGroups());
            Assert.Equal("Proxmox homelab", folder.Name);
            Assert.Equal(folder.Id, pve.Connections.Single().HostsFolderId);
            var synced = folder.Hosts.ToDictionary(h => h.Name);

            // Two guests with one name: two files, side by side.
            api.Guests.Add(FakePve.Guest(104, "db", "lxc", status: "stopped"));
            await pve.PollAsync(s);
            await pve.AddToHostsCommand.ExecuteAsync(pve.Rows.Single(r => r.VmId == 104));
            await ws.Hosts.WhenIdle;
            Assert.True(File.Exists(Path.Combine(folder.Path, "db (2).host.json")));
            api.Guests.RemoveAt(api.Guests.Count - 1);
            await pve.PollAsync(s);
            Assert.Equal(["db", "web", "win"], synced.Keys.Order());
            Assert.Equal("192.168.1.10", synced["web"].Address);
            Assert.Equal("192.168.1.11", synced["db"].Address);
            Assert.Equal("win", synced["win"].Address); // stopped: no address yet, the name for DNS
            Assert.Equal(["pve", "node:server"], synced["web"].Labels);
            Assert.Equal($"pve:{ConnectionId:N}:100", synced["web"].Source);
            Assert.True(synced["win"] is { Os: HostOs.Windows, Protocols.Rdp: not null, Protocols.Ssh: false });
            Assert.Equal(HostOs.Linux, synced["db"].Os);

            // Again: updated in place (a rename follows), no duplicates; the hand-made host is as it was.
            api.Guests[0] = FakePve.Guest(100, "web-renamed");
            await pve.PollAsync(s);
            await pve.AddToHostsCommand.ExecuteAsync(pve.Rows.Single(r => r.Name == "web-renamed"));
            await ws.Hosts.WhenIdle;
            // The gone guest's host stays: a sync never deletes.
            Assert.Equal(["db", "db", "web-renamed", "win"], ws.Hosts.Tree.AllGroups().Single().Hosts.Select(h => h.Name).Order());
            var mine = ws.Hosts.Tree.Root.Hosts.Single();
            Assert.True(mine is { Name: "web", Address: "10.9.9.9", Source: null });
            Assert.Equal(["mine"], mine.Labels);
        }
        finally
        {
            Ui.NotifyOverride = null;
            Close(window, root);
        }
    });

    [Fact]
    public Task Connection_form_keeps_the_secret_local_and_maps_node_hosts() => Sta.Run(async () =>
    {
        var (root, store) = Workspace();
        var node = new HostModel { Name = "pve-node", Address = "192.168.1.2", User = "root" };
        store.Save(node, store.HostsPath);
        var api = Cluster();
        var (window, _, ws, pve, s) = await OpenAsync(root, api);
        try
        {
            await ws.Hosts.WhenIdle;
            BrokerFormViewModel? seen = null;
            Ui.ShowDialogOverride = async w =>
            {
                var form = seen = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                w.Show();
                await Settle();
                form[ProxmoxViewModel.SecretField].Value = "new-secret";
                form[ProxmoxViewModel.NodeField("server")].Value = form[ProxmoxViewModel.NodeField("server")].Choices.Single(c => c.StartsWith("pve-node", StringComparison.Ordinal));
                var ok = form.TryAccept();
                w.Close();
                return ok;
            };
            await pve.EditAsync(s.Connection);
            Ui.ShowDialogOverride = null;
            await pve.WhenIdle;
            Assert.NotNull(seen);
            var saved = pve.Connections.Single();
            Assert.Equal(node.Id, saved.NodeHosts["server"]);
            Assert.Equal("new-secret", pve.Secret(saved));
            Assert.DoesNotContain("new-secret", File.ReadAllText(saved.Path));
            Assert.Equal(node.Id, pve.NodeHost(s, "server")?.Id);
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Deploy_from_a_template_and_the_cloud_init_section_send_only_what_changed() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var api = Cluster();
        var (window, _, ws, pve, s) = await OpenAsync(root, api);
        List<(string, string, UiNotice)> notices = [];
        Ui.NotifyOverride = (t, m, k) => notices.Add((t, m, k));
        try
        {
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                Assert.Equal("ssh-ed25519 AAAAtpl ops@lab", form.Value("SSH public keys")); // the template's, not ~/.ssh
                Assert.Equal(("dhcp", "3", "debian"), (form.Value("IPv4 (net0)"), form.Value("Disk size (GiB)"), form.Value("User")));
                form["Name"].Value = "web-02";
                form["Disk size (GiB)"].Value = "20";
                form["IPv4 (net0)"].Value = "192.168.1.50/24";
                form["Gateway (net0)"].Value = "192.168.1.1";
                return Task.FromResult<bool?>(form.TryAccept());
            };
            pve.ToggleCommand.Execute(pve.Rows.Single(r => r.Name == "Templates"));
            await pve.DeployFromTemplateCommand.ExecuteAsync(pve.Rows.Single(r => r.Name == "debian-tpl"));
            var sent = api.Requests.ToArray();
            Assert.Contains(sent, r => r.StartsWith("POST nodes/server/qemu/9000/clone newid=9901&full=0&name=web-02", StringComparison.Ordinal));
            var config = Assert.Single(sent, r => r.StartsWith("PUT nodes/server/qemu/9901/config", StringComparison.Ordinal));
            Assert.Equal("PUT nodes/server/qemu/9901/config ipconfig0=ip%3D192.168.1.50%2F24%2Cgw%3D192.168.1.1", config); // keys, user, size as the template's
            Assert.Contains("PUT nodes/server/qemu/9901/resize disk=scsi0&size=20G", sent);
            Assert.Contains(sent, r => r.StartsWith("POST nodes/server/qemu/9901/status/start", StringComparison.Ordinal));
            Assert.Contains(notices, n => n.Item1 == "Deployed");

            // The template's own Cloud-Init section.
            pve.OpenDetails(pve.Rows.Single(r => r.Name == "debian-tpl"));
            var tab = Assert.IsType<PveGuestTabViewModel>(ws.SelectedTab);
            tab.SubTab = PveGuestTabViewModel.CloudInitTab;
            await tab.RefreshCommand.ExecuteAsync(null);
            Assert.True(tab is { IsQemu: true, HasCloudInitDrive: true });
            Assert.Contains(tab.CloudInitFacts, f => f is { Label: "net0", Value: "ip=dhcp" });
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                form["DNS servers"].Value = "1.1.1.1";
                form["Upgrade packages on first boot"].IsChecked = false;
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await tab.EditCloudInitCommand.ExecuteAsync(null);
            Assert.Contains("PUT nodes/server/qemu/9000/config nameserver=1.1.1.1&ciupgrade=0&digest=t1", api.Requests);
        }
        finally
        {
            (Ui.ShowDialogOverride, Ui.NotifyOverride) = (null, null);
            Close(window, root);
        }
    });

    [Fact]
    public Task Datacenter_storages_and_a_nodes_storage_content_and_disks() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var api = Cluster();
        var (window, _, ws, pve, s) = await OpenAsync(root, api);
        try
        {
            pve.OpenDetails(pve.Rows.Single(r => r.Name == "homelab"));
            var dc = Assert.IsType<PveClusterTabViewModel>(ws.SelectedTab);
            await dc.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(["local-lvm", "nas"], dc.StorageConfigs.Select(c => c.Name));
            Assert.True(dc.StorageConfigs[1] is { IsDisabled: true, Kind: "NFS" });
            Assert.Contains("10.0.0.2 /pve", dc.StorageConfigs[1].Detail);

            var step = 0;
            string? scanned = null;
            Ui.ShowDialogOverride = async w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                if (step++ == 0)
                {
                    form["Type"].Value = "NFS";
                    return form.TryAccept();
                }
                (form["ID"].Value, form["Server"].Value, form["Export"].Value, form["Content"].Value) = ("nas2", "10.0.0.2", "/pve", "backup,iso");
                scanned = await form.Test!(form);
                form["Content"].Value = "backup,images,bogus";
                Assert.False(form.TryAccept()); // NFS can't hold "bogus"
                form["Content"].Value = "backup,iso";
                return form.TryAccept();
            };
            await dc.AddStorageCommand.ExecuteAsync(null);
            Assert.Equal("server sees: /media, /pve", scanned);
            Assert.Contains("POST storage storage=nas2&type=nfs&server=10.0.0.2&export=%2Fpve&content=backup%2Ciso", api.Requests);

            await dc.ToggleStorageCommand.ExecuteAsync(dc.StorageConfigs.Single(c => c.Name == "nas"));
            Assert.Contains("PUT storage/nas delete=disable", api.Requests);

            pve.OpenDetails(pve.Rows.Single(r => r.Name == "server"));
            var node = Assert.IsType<PveNodeTabViewModel>(ws.SelectedTab);
            node.SubTab = PveNodeTabViewModel.StorageTab;
            await node.RefreshCommand.ExecuteAsync(null);
            node.SelectedStorage = Assert.Single(node.Storages);
            Assert.Equal([PveNodeTabViewModel.AllContent, "images", "rootdir"], node.ContentKinds);
            await node.RefreshCommand.ExecuteAsync(null);
            var volume = Assert.Single(node.Volumes);
            Assert.Equal(("vm-100-disk-0", "guest 100 · raw"), (volume.Name, volume.Detail));
            await node.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(node.Storages[0], node.SelectedStorage); // a refresh keeps the selection (an equal row) and its content
            Assert.Single(node.Volumes);

            node.SubTab = PveNodeTabViewModel.DisksTab;
            await node.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(["/dev/sda", "/dev/sdb"], node.Disks.Select(d => d.Name));
            Assert.True(node.Disks[1] is { Usage: "free", IsFailing: true });
            Assert.Equal("LVM", node.Disks[0].Usage);
        }
        finally
        {
            Ui.ShowDialogOverride = null;
            Close(window, root);
        }
    });

    [Fact]
    public Task Cloud_init_builder_previews_live_saves_a_workspace_file_and_reopens_it() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var api = Cluster();
        var (window, _, ws, pve, _) = await OpenAsync(root, api);
        try
        {
            await pve.NewCloudProfileCommand.ExecuteAsync(null);
            var tab = Assert.IsType<PveCloudProfileTabViewModel>(ws.SelectedTab);
            Assert.Equal("New profile", tab.Title);
            Assert.Contains("- qemu-guest-agent", tab.Preview);
            await Until(() => window.GetVisualDescendants().OfType<PveCloudProfileView>().Any(v => v.IsEffectivelyVisible), "the builder");

            (tab.ProfileName, tab.User, tab.Packages, tab.RunCmd) = ("Web", "ops", "nginx curl", "systemctl enable --now nginx");
            tab.AddFileCommand.Execute(null);
            (tab.Files[0].Path, tab.Files[0].Content) = ("/etc/motd", "Hi\nthere");
            Assert.True(tab.IsDirty);
            await Settle(2);
            Assert.Contains("- name: ops", tab.Preview);
            Assert.Contains("- nginx\n- curl", tab.Preview);
            Assert.Contains("  content: |-\n    Hi\n    there", tab.Preview); // no final newline: |- keeps it that way
            Assert.Equal("Web", tab.Title);

            tab.Extra = "packages: [oops";
            await Settle(2);
            Assert.NotNull(tab.PreviewError);
            tab.Extra = "";
            await Settle(2);
            Assert.Null(tab.PreviewError);

            tab.SaveCommand.Execute(null);
            await pve.WhenIdle;
            var profile = Assert.Single(pve.Profiles);
            Assert.Equal(("Web", "ops"), (profile.Name, profile.User));
            Assert.Equal(["nginx", "curl"], profile.Packages);
            Assert.Equal(Path.Combine(root, "proxmox", "cloud-init", "Web.cloudinit.json"), profile.Path);
            Assert.False(tab.IsDirty);

            ws.Tabs.Remove(tab);
            pve.OpenCloudProfileCommand.Execute(profile);
            var again = Assert.IsType<PveCloudProfileTabViewModel>(ws.SelectedTab);
            Assert.Equal(("ops", "/etc/motd"), (again.User, again.Files.Single().Path));
            Assert.Equal(again.Preview, PveCloudConfig.Yaml(profile).Yaml);
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Hardware_section_shows_pending_changes_and_each_edit_sends_its_device_only() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var api = Cluster();
        var (window, _, ws, pve, _) = await OpenAsync(root, api);
        try
        {
            pve.OpenDetails(pve.Rows.Single(r => r.Name == "web"));
            var tab = Assert.IsType<PveGuestTabViewModel>(ws.SelectedTab);
            tab.SubTab = PveGuestTabViewModel.HardwareTab;
            await tab.RefreshCommand.ExecuteAsync(null);
            Assert.Contains(tab.Hardware, h => h is { Label: "Hard disk (scsi0)", CanMove: true });
            Assert.Contains(tab.Hardware, h => h.Label == "CD/DVD drive (ide2)");
            Assert.Equal("at the next start: 4096 MiB", tab.Hardware.Single(h => h.Key == "memory").PendingText);
            await Until(() => window.GetVisualDescendants().OfType<PveGuestView>().Any(v => v.IsEffectivelyVisible), "the details view");

            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                Assert.Equal(["local-lvm"], form["Storage"].Choices);
                form["Size (GiB)"].Value = "20";
                form["SSD emulation"].IsChecked = true;
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await tab.AddHardwareCommand.ExecuteAsync("disk");
            Assert.Contains("PUT nodes/server/qemu/100/config scsi1=local-lvm%3A20%2Cdiscard%3Don%2Cssd%3D1%2Ciothread%3D1&digest=d1", api.Requests);

            // A network device: the form edits its options, the MAC stays.
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                Assert.Equal(("virtio", "BC:24:11:00:00:01", "vmbr0"), (form.Value("Model"), form.Value("MAC address"), form.Value("Bridge")));
                (form["Bridge"].Value, form["VLAN tag"].Value) = ("vmbr1", "10");
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await tab.EditHardwareCommand.ExecuteAsync(tab.Hardware.Single(h => h.Key == "net0"));
            Assert.Contains("PUT nodes/server/qemu/100/config net0=virtio%3DBC%3A24%3A11%3A00%3A00%3A01%2Cbridge%3Dvmbr1%2Ctag%3D10&digest=d1", api.Requests);

            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                Assert.Equal("ide2 net0 scsi0", form.Value("Order")); // no order yet: what it has
                form["Order"].Value = "scsi0 bogus";
                Assert.False(form.TryAccept());
                form["Order"].Value = "scsi0 net0";
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await tab.EditHardwareCommand.ExecuteAsync(tab.Hardware.Single(h => h.Kind == PveHardwareKind.Boot));
            Assert.Contains("PUT nodes/server/qemu/100/config boot=order%3Dscsi0%3Bnet0&digest=d1", api.Requests);

            // Detach asks first; settings can't be removed.
            Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
            await tab.RemoveHardwareCommand.ExecuteAsync(tab.Hardware.Single(h => h.Key == "scsi0"));
            Assert.Contains("PUT nodes/server/qemu/100/config delete=scsi0&digest=d1", api.Requests);
            var sent = api.Requests.Count;
            await tab.RemoveHardwareCommand.ExecuteAsync(tab.Hardware.Single(h => h.Key == "memory"));
            Assert.DoesNotContain(api.Requests.Skip(sent), r => r.StartsWith("PUT", StringComparison.Ordinal));
        }
        finally
        {
            (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null);
            Close(window, root);
        }
    });

    [Fact]
    public Task Agent_section_reads_the_guest_and_runs_a_command() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var api = Cluster();
        var (window, _, ws, pve, _) = await OpenAsync(root, api);
        try
        {
            pve.OpenDetails(pve.Rows.Single(r => r.Name == "web"));
            var tab = Assert.IsType<PveGuestTabViewModel>(ws.SelectedTab);
            tab.SubTab = PveGuestTabViewModel.AgentTab;
            await tab.RefreshCommand.ExecuteAsync(null);
            Assert.True(tab is { IsVm: true, AgentEnabled: true, AgentRunning: true });
            Assert.Contains(tab.AgentFacts, f => f is { Label: "OS", Value: "Debian GNU/Linux 12 (bookworm)" });
            Assert.Contains(tab.AgentFacts, f => f is { Label: "File systems", Value: "thawed" });
            Assert.Contains(tab.AgentFacts, f => f.Label == "Mounted" && f.Value.StartsWith("/ (ext4) ", StringComparison.Ordinal));

            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                Assert.Equal("/bin/sh -c", form.Value("Run with")); // Linux
                form["Command"].Value = "uptime";
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await tab.RunInGuestCommand.ExecuteAsync(null);
            Assert.Equal("$ uptime\nup 3 days\nexit code 0", tab.AgentOutput);
            Assert.Contains("POST nodes/server/qemu/100/agent/exec command=%2Fbin%2Fsh&command=-c&command=uptime", api.Requests);
        }
        finally
        {
            Ui.ShowDialogOverride = null;
            Close(window, root);
        }
    });

    [Fact]
    public Task Backup_jobs_list_add_and_run_now() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var api = Cluster();
        var (window, _, ws, pve, _) = await OpenAsync(root, api);
        try
        {
            pve.OpenDetails(pve.Rows.Single(r => r.Name == "homelab"));
            var dc = Assert.IsType<PveClusterTabViewModel>(ws.SelectedTab);
            dc.SubTab = PveClusterTabViewModel.BackupJobsTab;
            await dc.RefreshCommand.ExecuteAsync(null);
            var job = Assert.Single(dc.BackupJobs);
            Assert.Equal(("nightly", "21:00", "All guests", "to nas · snapshot · zstd"), (job.Name, job.Schedule, job.Selection, job.Detail));
            Assert.Equal("In no backup job: win (102)", dc.NotBackedUp);

            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                Assert.Equal(["nas"], form["Storage"].Choices); // the storages that hold backups
                form["Guests"].Value = "These guests";
                Assert.False(form.TryAccept()); // which ones?
                form["Guest ids"].Value = "100 101";
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await dc.AddJobCommand.ExecuteAsync(null);
            Assert.Contains("POST cluster/backup schedule=21%3A00&storage=nas&mode=snapshot&compress=zstd&enabled=1&vmid=100%2C101&notes-template=%7B%7Bguestname%7D%7D", api.Requests);

            Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
            await dc.RunJobCommand.ExecuteAsync(job);
            var run = Assert.Single(api.Requests, r => r.StartsWith("POST nodes/server/vzdump", StringComparison.Ordinal));
            Assert.Contains("all=1", run);
            Assert.DoesNotContain("schedule", run);
        }
        finally
        {
            (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null);
            Close(window, root);
        }
    });

    [Fact]
    public Task Node_network_updates_services_and_log() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var api = Cluster();
        var (window, _, ws, pve, _) = await OpenAsync(root, api);
        try
        {
            pve.OpenDetails(pve.Rows.Single(r => r.Name == "server"));
            var node = Assert.IsType<PveNodeTabViewModel>(ws.SelectedTab);
            await node.RefreshCommand.ExecuteAsync(null);
            Assert.Contains(node.Facts, f => f is { Label: "DNS", Value: "1.1.1.1 · search lan" });
            Assert.Contains(node.Facts, f => f is { Label: "Time zone", Value: "Europe/Berlin" });

            node.SubTab = PveNodeTabViewModel.NetworkTab;
            await node.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(["vmbr0", "vmbr1"], node.Networks.Select(n => n.Name));
            Assert.Equal("192.168.1.2/24", node.Networks[0].Address);
            Assert.True(node.HasNetworkChanges);
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                (form["Name"].Value, form["IPv4/CIDR"].Value, form["Bridge ports"].Value) = ("vmbr2", "dhcp", "enp2s0");
                Assert.False(form.TryAccept()); // a bridge's address is static
                form["IPv4/CIDR"].Value = "10.0.0.1/24";
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await node.AddInterfaceCommand.ExecuteAsync("bridge");
            Assert.Contains("POST nodes/server/network cidr=10.0.0.1%2F24&autostart=1&bridge_ports=enp2s0&type=bridge&iface=vmbr2", api.Requests);
            Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
            await node.ApplyNetworkCommand.ExecuteAsync(null);
            Assert.Contains("PUT nodes/server/network", api.Requests);

            node.SubTab = PveNodeTabViewModel.UpdatesTab;
            await node.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(("pve-manager", "8.2.4 → 8.2.7"), (node.Updates.Single().Name, node.Updates.Single().Versions));
            Assert.Equal("1 update waiting.", node.UpdatesSummary);
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                Assert.Equal(["No-Subscription"], form["Repository"].Choices); // not the one that is there already
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await node.AddRepositoryCommand.ExecuteAsync(null);
            Assert.Contains("PUT nodes/server/apt/repositories handle=no-subscription&digest=r1", api.Requests);

            node.SubTab = PveNodeTabViewModel.ServicesTab;
            await node.RefreshCommand.ExecuteAsync(null);
            Assert.True(node.Services[1] is { Name: "pveproxy", IsRunning: true });
            node.SelectedService = node.Services[1];
            await node.ServiceActionCommand.ExecuteAsync("restart");
            Assert.Contains(api.Requests, r => r.StartsWith("POST nodes/server/services/pveproxy/restart", StringComparison.Ordinal));

            node.SubTab = PveNodeTabViewModel.LogTab;
            await node.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(3, node.LogText.Split('\n').Length);
            node.LogFilter = "ERROR";
            Assert.Equal("Nov 11 10:01 kernel: error on sdb", node.LogText);

            node.SubTab = PveNodeTabViewModel.CertificatesTab;
            await node.RefreshCommand.ExecuteAsync(null);
            Assert.True(Assert.Single(node.Certificates) is { Name: "pveproxy-ssl.pem", IsExpiring: true });
        }
        finally
        {
            (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null);
            Close(window, root);
        }
    });

    [Fact]
    public Task Datacenter_users_tokens_permissions_and_pools() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var api = Cluster();
        var (window, _, ws, pve, _) = await OpenAsync(root, api);
        List<string> copied = [];
        Ui.CopyOverride = copied.Add;
        try
        {
            pve.OpenDetails(pve.Rows.Single(r => r.Name == "homelab"));
            var dc = Assert.IsType<PveClusterTabViewModel>(ws.SelectedTab);
            dc.SubTab = PveClusterTabViewModel.UsersTab;
            await dc.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(["alice@pve", "root@pam"], dc.Users.Select(u => u.Name));
            dc.SelectedUser = dc.Users[0];
            Assert.Equal(["alice@pve!ci"], dc.Tokens.Select(t => t.Name));

            // A new token: its secret goes to the clipboard, shown once.
            string? shown = null;
            Ui.ContentDialogOverride = d =>
            {
                shown = d.Content as string;
                return Task.FromResult(FAContentDialogResult.None);
            };
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                form["Token ID"].Value = "ci";
                Assert.False(form.TryAccept()); // alice has one already
                form["Token ID"].Value = "deploy";
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await dc.AddTokenCommand.ExecuteAsync(null);
            Assert.Contains(api.Requests, r => r.StartsWith("POST access/users/alice%40pve/token/deploy privsep=1", StringComparison.Ordinal));
            Assert.Equal(["aaaa-bbbb"], copied);
            Assert.Contains("alice@pve!deploy", shown);

            // New user in the pve realm, in a group that exists.
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                Assert.Equal("pve (Proxmox VE)", form.Value("Realm"));
                (form["User name"].Value, form["Password"].Value, form["Repeat"].Value, form["Groups"].Value) = ("bob", "long-password", "long-password", "nope");
                Assert.False(form.TryAccept());
                form["Groups"].Value = "ops";
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await dc.AddUserCommand.ExecuteAsync(null);
            Assert.Contains("POST access/users groups=ops&enable=1&userid=bob%40pve&password=long-password", api.Requests);

            dc.SubTab = PveClusterTabViewModel.PermissionsTab;
            await dc.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(("/", "user: alice@pve", "Administrator"), (dc.Permissions[0].Path, dc.Permissions[0].Who, dc.Permissions[0].Role));
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                Assert.Equal(["group: ops", "user: alice@pve", "user: root@pam", "token: alice@pve!ci"], form["For"].Choices);
                (form["Path"].Value, form["For"].Value) = ("/vms/100", "token: alice@pve!ci");
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await dc.AddPermissionCommand.ExecuteAsync(null);
            Assert.Contains("PUT access/acl path=%2Fvms%2F100&roles=PVEVMUser&tokens=alice%40pve%21ci&propagate=1", api.Requests);

            dc.SubTab = PveClusterTabViewModel.RolesTab;
            await dc.RefreshCommand.ExecuteAsync(null);
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                (form["Name"].Value, form["Privileges"].Value) = ("Watcher", "VM.Audit\nVM.Bogus");
                Assert.False(form.TryAccept()); // not one of Proxmox's
                form["Privileges"].Value = "VM.Audit\nSys.Audit";
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await dc.AddRoleCommand.ExecuteAsync(null);
            Assert.Contains("POST access/roles roleid=Watcher&privs=VM.Audit%2CSys.Audit", api.Requests);

            dc.SubTab = PveClusterTabViewModel.PoolsTab;
            await dc.RefreshCommand.ExecuteAsync(null);
            Assert.True(Assert.Single(dc.Pools) is { Name: "web", Comment: "front ends", Members: "no guests" });
        }
        finally
        {
            (Ui.ShowDialogOverride, Ui.ContentDialogOverride, Ui.CopyOverride) = (null, null, null);
            Close(window, root);
        }
    });

    [Fact]
    public Task Firewall_ha_and_replication() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var api = Cluster();
        var (window, _, ws, pve, _) = await OpenAsync(root, api);
        try
        {
            pve.OpenDetails(pve.Rows.Single(r => r.Name == "homelab"));
            var dc = Assert.IsType<PveClusterTabViewModel>(ws.SelectedTab);
            dc.SubTab = PveClusterTabViewModel.FirewallTab;
            await dc.RefreshCommand.ExecuteAsync(null);
            var fw = dc.Firewall;
            Assert.Equal(["0", "1"], fw.Rules.Rules.Select(r => r.Position));
            Assert.Equal(("SSH  any → any", true), (fw.Rules.Rules[0].Match, fw.Rules.Rules[1].IsDisabled));
            Assert.False(fw.IsOn);
            await Until(() => window.GetVisualDescendants().OfType<PveFirewallView>().Any(v => v.IsEffectivelyVisible), "the firewall panel");

            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                Assert.Contains("+dc/blocked", form["Source"].Help);
                form["Destination port"].Value = "443";
                Assert.False(form.TryAccept()); // a port needs a protocol or a macro
                (form["Destination port"].Value, form["Macro"].Value, form["Source"].Value) = ("", "HTTPS", "dc/office");
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await fw.Rules.AddRuleCommand.ExecuteAsync(null);
            Assert.Contains("POST cluster/firewall/rules type=in&action=ACCEPT&enable=1&macro=HTTPS&source=dc%2Foffice", api.Requests);

            fw.Rules.SelectedRule = fw.Rules.Rules[0];
            await fw.Rules.MoveRuleCommand.ExecuteAsync("down");
            Assert.Contains("PUT cluster/firewall/rules/0 moveto=2&digest=f1", api.Requests);

            // Turning the datacenter's firewall on asks first.
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                form["Firewall on"].IsChecked = true;
                return Task.FromResult<bool?>(form.TryAccept());
            };
            Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
            await fw.EditOptionsCommand.ExecuteAsync(null);
            Assert.Contains("PUT cluster/firewall/options enable=1", api.Requests);

            dc.SubTab = PveClusterTabViewModel.HaTab;
            await dc.RefreshCommand.ExecuteAsync(null);
            var ha = Assert.Single(dc.HaResources);
            Assert.Equal(("web (100)", "started on server"), (ha.Name, ha.Live));
            Assert.Contains(dc.HaFacts, f => f is { Label: "Quorum", Value: "OK" });
            Assert.Equal("server:2", Assert.Single(dc.HaGroups).Nodes);
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                Assert.Equal(["db (101)", "win (102)"], form["Guest"].Choices); // not web (in HA) nor the template
                (form["Guest"].Value, form["Group"].Value) = ("win (102)", "prefer");
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await dc.AddHaResourceCommand.ExecuteAsync(null);
            Assert.Contains("POST cluster/ha/resources state=started&max_restart=1&max_relocate=1&group=prefer&sid=vm%3A102", api.Requests);

            dc.SubTab = PveClusterTabViewModel.ReplicationTab;
            await dc.RefreshCommand.ExecuteAsync(null);
            var job = Assert.Single(dc.Replications);
            Assert.Equal("web (100) → other", job.Name);
            Assert.StartsWith("last ", job.Last, StringComparison.Ordinal);
            await dc.RunReplicationCommand.ExecuteAsync(job);
            Assert.Contains(api.Requests, r => r.StartsWith("POST nodes/server/replication/100-0/schedule_now", StringComparison.Ordinal));

            // A guest's own firewall.
            pve.OpenDetails(pve.Rows.Single(r => r.Name == "web"));
            var tab = Assert.IsType<PveGuestTabViewModel>(ws.SelectedTab);
            tab.SubTab = PveGuestTabViewModel.FirewallTab;
            await tab.RefreshCommand.ExecuteAsync(null);
            Assert.True(tab.Firewall is { IsOn: true, HasLog: true, HasSets: true, IsCluster: false });
            Assert.Equal("nodes/server/qemu/100/firewall", tab.Firewall.Scope.Base);
        }
        finally
        {
            (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null);
            Close(window, root);
        }
    });

    [Fact]
    public Task Compatibility_follows_the_server_version() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var api = Cluster();
        api.Version = "9.0.3";
        var (window, _, ws, pve, s) = await OpenAsync(root, api);
        try
        {
            // Proxmox 9: HA rules instead of groups, and failback on the resource.
            pve.OpenDetails(pve.Rows.Single(r => r.Name == "homelab"));
            var dc = Assert.IsType<PveClusterTabViewModel>(ws.SelectedTab);
            dc.SubTab = PveClusterTabViewModel.HaTab;
            await dc.RefreshCommand.ExecuteAsync(null);
            Assert.True(dc.HaUsesRules);
            var rule = Assert.Single(dc.HaRules);
            Assert.Equal(("pin-web", "node affinity", "web (100)", "on server:2"), (rule.Name, rule.Kind, rule.Guests, rule.Detail));
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                Assert.DoesNotContain(form.Fields, f => f.Label == "Group");
                form["Failback"].IsChecked = false;
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await dc.EditHaResourceCommand.ExecuteAsync(dc.HaResources.Single());
            Assert.Contains("PUT cluster/ha/resources/vm:100 failback=0", api.Requests.Select(r => Uri.UnescapeDataString(r)));
            var step = 0;
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                if (step++ == 0) return Task.FromResult<bool?>(form.TryAccept()); // node affinity
                (form["Name"].Value, form["Guests"].Value, form["Nodes"].Value) = ("prefer", "101", "server");
                Assert.False(form.TryAccept()); // 101 isn't under HA
                form["Guests"].Value = "100";
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await dc.AddHaRuleCommand.ExecuteAsync(null);
            Assert.Contains("POST cluster/ha/rules rule=prefer&resources=vm%3A100&nodes=server&type=node-affinity", api.Requests);

            // Resource mappings, offered in a guest's USB form.
            dc.SubTab = PveClusterTabViewModel.MappingsTab;
            await dc.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(("token", "USB", "server: 1050:0407"), (dc.Mappings[0].Name, dc.Mappings[0].Kind, dc.Mappings[0].Devices));
            Assert.Null(dc.MappingsNote);

            // Second factors show with the user; a DNS plugin's settings go as Proxmox keeps them.
            dc.SubTab = PveClusterTabViewModel.UsersTab;
            await dc.RefreshCommand.ExecuteAsync(null);
            Assert.Equal("totp", dc.Users.Single(u => u.Name == "alice@pve").Factors);
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                Assert.Contains("CF_Token", form["Settings"].Help);
                (form["ID"].Value, form["Settings"].Value) = ("cf", "CF_Token=abc");
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await dc.AddAcmePluginCommand.ExecuteAsync(null);
            Assert.Contains(api.Requests, r => r.StartsWith("POST cluster/acme/plugins id=cf&type=dns&api=cf&data=", StringComparison.Ordinal));

            // Proxmox 8.0: pools by their own path, no forward rules, groups (no rules).
            api.Version = "8.0.4";
            s.VersionRead = false;
            dc.SubTab = PveClusterTabViewModel.PoolsTab;
            await dc.RefreshCommand.ExecuteAsync(null);
            dc.SelectedPool = dc.Pools.Single();
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                form["Guest ids"].Value = "102";
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await dc.PoolMembersCommand.ExecuteAsync("add");
            Assert.Contains("PUT pools/web vms=102", api.Requests);
            dc.SubTab = PveClusterTabViewModel.FirewallTab;
            await dc.RefreshCommand.ExecuteAsync(null);
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                Assert.Equal(["in", "out", "group"], form["Direction"].Choices);
                return Task.FromResult<bool?>(false);
            };
            await dc.Firewall.Rules.AddRuleCommand.ExecuteAsync(null);
            dc.SubTab = PveClusterTabViewModel.HaTab;
            await dc.RefreshCommand.ExecuteAsync(null);
            Assert.True(dc.HaUsesGroups);

            // Proxmox 7.4: no resource mappings.
            api.Version = "7.4-3";
            s.VersionRead = false;
            dc.SubTab = PveClusterTabViewModel.MappingsTab;
            await dc.RefreshCommand.ExecuteAsync(null);
            Assert.Empty(dc.Mappings);
            Assert.Contains("Proxmox VE 8", dc.MappingsNote);
        }
        finally
        {
            Ui.ShowDialogOverride = null;
            Close(window, root);
        }
    });

    [Fact]
    public Task Backup_server_connection_ceph_and_sdn() => Sta.Run(async () =>
    {
        var (root, store) = Workspace();
        var pbsId = Guid.Parse("99999999-2222-3333-4444-555555555555");
        store.Save(new PveConnection { Id = pbsId, Name = "backup", Url = "https://pbs.lan:8007", User = "root@pam", Auth = PveAuthKind.ApiToken, TokenId = "pf", Product = PveProduct.BackupServer },
            Path.Combine(store.ProxmoxPath, "Lab"));
        var api = Cluster();
        var (window, _, ws) = await Open(root);
        var pve = ws.Proxmox;
        await pve.WhenIdle;
        pve.ClientFactory = t => new PveClient(t, api);
        foreach (var c in pve.Connections) pve.SetSecret(c, "token-secret");
        try
        {
            // The backup server in the pane: its datastores make its row.
            var b = pve.Session(pbsId)!;
            await pve.PollAsync(b);
            Assert.Null(b.Error);
            var row = pve.Rows.Single(r => r.Name == "backup");
            Assert.Equal("1", row.Detail);
            Assert.Contains("Proxmox Backup Server", row.Tip);

            pve.OpenDetails(row);
            var tab = Assert.IsType<PbsTabViewModel>(ws.SelectedTab);
            tab.SubTab = PbsTabViewModel.DatastoresTab;
            await tab.RefreshCommand.ExecuteAsync(null);
            tab.SelectedDatastore = Assert.Single(tab.Datastores);
            Assert.Equal("400 B of 1000 B (40%)", tab.SelectedDatastore.Usage);
            await tab.RefreshCommand.ExecuteAsync(null);
            var snap = Assert.Single(tab.Snapshots);
            Assert.Equal(("vm/100", "verify failed", true), (snap.Group, snap.Verified, snap.IsVerifyFailed));
            await tab.GarbageCollectCommand.ExecuteAsync(null);
            Assert.Contains(api.Requests, r => r.StartsWith("POST admin/datastore/main/gc", StringComparison.Ordinal));
            Assert.Contains(api.Requests, r => r.StartsWith("GET nodes/localhost/tasks/", StringComparison.Ordinal)); // the task, on the backup server

            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                Assert.Equal(["homelab"], form["Proxmox VE connection"].Choices); // VE connections only
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await tab.AddToProxmoxVeCommand.ExecuteAsync(null);
            Assert.Contains("POST storage storage=main&type=pbs&server=pbs.lan&datastore=main&content=backup&username=root%40pam%21pf&password=token-secret", api.Requests);

            tab.SubTab = PbsTabViewModel.JobsTab;
            await tab.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(("v-daily", "Verify"), (tab.Jobs.Single().Name, tab.Jobs.Single().Kind));
            await Until(() => window.GetVisualDescendants().OfType<PbsView>().Any(v => v.IsEffectivelyVisible), "the backup server tab");

            // Ceph through a node, SDN in the Datacenter tab.
            var s = pve.Session(ConnectionId)!;
            await pve.PollAsync(s);
            pve.OpenDetails(pve.Rows.Single(r => r.Name == "server"));
            var node = Assert.IsType<PveNodeTabViewModel>(ws.SelectedTab);
            node.SubTab = PveNodeTabViewModel.CephTab;
            await node.RefreshCommand.ExecuteAsync(null);
            Assert.True(node.Ceph is { IsSetUp: true, IsHealthy: true });
            Assert.Contains(node.Ceph.Facts, f => f is { Label: "OSDs", Value: "3 up, 3 in, of 3" });
            Assert.False(Assert.Single(node.Ceph.Flags).IsSet);
            node.Ceph.Section = PveCephViewModel.OsdsSection;
            await node.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(("osd.0", "server", "up · in"), (node.Ceph.Osds.Single().Name, node.Ceph.Osds.Single().Host, node.Ceph.Osds.Single().State));

            pve.OpenDetails(pve.Rows.Single(r => r.Name == "homelab"));
            var dc = Assert.IsType<PveClusterTabViewModel>(ws.SelectedTab);
            dc.SubTab = PveClusterTabViewModel.SdnTab;
            await dc.RefreshCommand.ExecuteAsync(null);
            var zone = Assert.Single(dc.Sdn.Zones);
            Assert.Equal(("lab", "VLAN", "new", "on vmbr0"), (zone.Name, zone.Kind, zone.Pending, zone.Detail));
            Assert.True(dc.Sdn.HasPending);
        }
        finally
        {
            Ui.ShowDialogOverride = null;
            Close(window, root);
        }
    });

    [Fact]
    public Task Network_map_shows_the_cluster_and_acts_on_it() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var api = Cluster();
        var (window, _, ws, pve, _) = await OpenAsync(root, api);
        try
        {
            pve.OpenNetworkMapCommand.Execute(pve.Rows.Single(r => r.Name == "server"));
            var tab = Assert.IsType<PveTopologyTabViewModel>(ws.SelectedTab);
            Assert.Equal("n:server", tab.SelectedId); // opened from the node: the node selected
            await tab.RefreshCommand.ExecuteAsync(null);
            var ids = tab.Topology.Items.Select(i => i.Id).ToHashSet();
            Assert.Superset(new HashSet<string> { "n:server", "i:server:vmbr0", "i:server:vmbr1", "g:100", "g:101", "g:102" }, ids);
            Assert.DoesNotContain("g:9000", ids); // a template, hidden by default
            Assert.Contains(tab.Topology.Links, l => l is { From: "i:server:vmbr0", To: "g:100", Label: "net0", Down: false });
            Assert.Equal("1 nodes · 2 bridges · 0 VNets · 3 guests", tab.Summary);

            // Drawn: the bridge left of the guest on it, at its height.
            await Until(() => window.GetVisualDescendants().OfType<PveTopologyTabView>().Any(v => v.IsEffectivelyVisible), "the network map");
            var map = window.GetVisualDescendants().OfType<PveTopologyView>().Single(v => v.IsEffectivelyVisible);
            var (bridge, guest) = (map.Layout.Placed["i:server:vmbr0"].Box, map.Layout.Placed["g:100"].Box);
            Assert.True(bridge.Right < guest.Left);
            Assert.True(Math.Abs(bridge.Center.Y - guest.Center.Y) <= PveTopologyLayout.ItemHeight);
            Assert.True(map.RenderPng().Length > 1000);

            // The selection's details and actions; a guest starts from the map.
            tab.SelectedId = "g:102";
            Assert.Contains(tab.SelectedFacts, f => f is { Label: "Status", Value: "stopped" });
            Assert.Equal("Start", tab.Actions[0].Label);
            await tab.RunActionCommand.ExecuteAsync(tab.Actions[0]);
            Assert.Contains(api.Requests, r => r.StartsWith("POST nodes/server/qemu/102/status/start", StringComparison.Ordinal));

            // A bridge edits with the node tab's own form, without leaving the map.
            tab.SelectedId = "i:server:vmbr0";
            Assert.Contains(tab.SelectedFacts, f => f.Label == "Connected to" && f.Value.Contains("web (net0)", StringComparison.Ordinal));
            Ui.ShowDialogOverride = w =>
            {
                var form = Assert.IsType<BrokerFormViewModel>(w.DataContext);
                form["Comment"].Value = "uplink";
                return Task.FromResult<bool?>(form.TryAccept());
            };
            await tab.RunActionCommand.ExecuteAsync(tab.Actions.Single(a => a.Label == "Edit…"));
            Assert.Contains(api.Requests, r => r.StartsWith("PUT nodes/server/network/vmbr0", StringComparison.Ordinal) && r.Contains("comments=uplink", StringComparison.Ordinal));
            Assert.Same(tab, ws.SelectedTab);

            // Search by MAC; arrows move along links.
            tab.Search = "bc:24:11:00:00:01";
            Assert.Equal(["g:100"], tab.Matches!);
            tab.Search = "";
            tab.SelectedId = "g:100";
            map.Focus();
            map.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Left });
            Assert.Equal("i:server:vmbr0", tab.SelectedId);
        }
        finally
        {
            Ui.ShowDialogOverride = null;
            Close(window, root);
        }
    });

    [Fact]
    public Task New_vm_builder_walks_its_steps_and_creates_the_vm() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var api = Cluster();
        api.StoragesJson = """{"data":[{"storage":"local-lvm","content":"images,rootdir","active":1,"avail":500000000000,"total":1000000000000},{"storage":"local","content":"iso,vztmpl,backup","active":1,"avail":50000000000,"total":100000000000}]}""";
        var (window, _, ws, pve, _) = await OpenAsync(root, api);
        PveVmWizardViewModel? seen = null;
        try
        {
            Ui.ShowDialogOverride = async w =>
            {
                var b = seen = Assert.IsType<PveVmWizardViewModel>(w.DataContext);
                w.Show();
                await b.Ready;
                Assert.Equal(("server", "9901", "local-lvm", 3), (b.Node, b.VmId, b.Disks.Single().Storage!.Name, b.AllIsos.Count));
                Assert.Equal("vmbr0", b.Bridge?.Name);

                // A step checks itself: no name, no next step (and no jumping past it).
                b.NextCommand.Execute(null);
                Assert.Equal((0, "Give it a name."), (b.Step, b.Error));
                b.GoToCommand.Execute(b.Steps[PveVmWizardViewModel.ConfirmStep]);
                Assert.Equal(0, b.Step);
                b.Name = "win-01";
                b.NextCommand.Execute(null);

                // OS: a Windows ISO sets the type, UEFI, q35, a TPM and the VirtIO drivers CD; the search narrows the list.
                b.IsoFilter = "debian";
                Assert.Equal(["debian-12.iso"], b.Isos.Select(i => i.Name));
                b.IsoFilter = "";
                b.Iso = b.Isos.Single(i => i.Name == "Win11_23H2.iso");
                Assert.True(b is { IsWindows: true, IsUefi: true, AddTpm: true, Machine: "q35" });
                Assert.Equal("virtio-win.iso", b.DriversIso?.Name);
                b.NextCommand.Execute(null);
                b.NextCommand.Execute(null); // System as Windows set it

                b.Disks[0].Size = "64";
                b.AddDiskCommand.Execute(null);
                (b.Disks[1].Bus, b.Disks[1].Size) = ("sata", "x");
                b.NextCommand.Execute(null);
                Assert.Equal("Disk 2: a size in GiB from 1.", b.Error);
                b.Disks[1].Size = "100";
                b.NextCommand.Execute(null);
                b.Cores = "4";
                Assert.Equal("4 vCPUs", b.CpuSummary);
                b.NextCommand.Execute(null);
                b.SetMemoryCommand.Execute(8192);
                Assert.Equal("8 GiB", b.MemorySummary);
                b.NextCommand.Execute(null);
                b.Vlan = "abc";
                b.NextCommand.Execute(null);
                Assert.Equal("VLAN tag: 1 to 4094.", b.Error);
                b.Vlan = "10";
                b.NextCommand.Execute(null);
                Assert.Equal(PveVmWizardViewModel.ConfirmStep, b.Step);
                Assert.Contains(b.Summary, f => f.Label == "Disks" && f.Value == "scsi0: 64 GiB on local-lvm\nsata0: 100 GiB on local-lvm");
                b.Start = true;
                await Settle(2);
                Assert.True(b.TryFinish());
                w.Close();
                (b.Disks[0].Storage, b.Bridge, b.Iso) = (null, null, null); // a real window's pickers clear as it closes: Create keeps what was picked
                return true;
            };
            await pve.CreateVmCommand.ExecuteAsync(pve.Rows.Single(r => r.Name == "server"));
            Assert.NotNull(seen);
            var create = Assert.Single(api.Requests, r => r.StartsWith("POST nodes/server/qemu ", StringComparison.Ordinal));
            foreach (var part in (string[])["vmid=9901", "name=win-01", "ostype=win11", "bios=ovmf", "machine=q35", "efidisk0=local-lvm%3A1%2Cefitype%3D4m%2Cpre-enrolled-keys%3D1",
                         "tpmstate0=local-lvm%3A1%2Cversion%3Dv2.0", "cores=4", "memory=8192", "scsi0=local-lvm%3A64%2Cdiscard%3Don%2Ciothread%3D1", "sata0=local-lvm%3A100%2Cdiscard%3Don",
                         "ide2=local%3Aiso%2FWin11_23H2.iso%2Cmedia%3Dcdrom", "ide0=local%3Aiso%2Fvirtio-win.iso%2Cmedia%3Dcdrom", "net0=virtio%2Cbridge%3Dvmbr0%2Ctag%3D10%2Cfirewall%3D1",
                         "boot=order%3Dscsi0%3Bide2%3Bnet0", "start=1"])
                Assert.Contains(part, create, StringComparison.Ordinal);
        }
        finally
        {
            Ui.ShowDialogOverride = null;
            Close(window, root);
        }
    });

    [Fact]
    public Task New_container_builder_walks_its_steps_and_creates_the_container() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var api = Cluster();
        api.StoragesJson = """{"data":[{"storage":"local-lvm","content":"images,rootdir","active":1,"avail":500000000000,"total":1000000000000},{"storage":"local","content":"iso,vztmpl,backup","active":1,"avail":50000000000,"total":100000000000}]}""";
        var (window, _, _, pve, _) = await OpenAsync(root, api);
        PveCtWizardViewModel? seen = null;
        try
        {
            Ui.ShowDialogOverride = async w =>
            {
                var b = seen = Assert.IsType<PveCtWizardViewModel>(w.DataContext);
                w.Show();
                await b.Ready;
                Assert.Equal(("server", "9901", "local-lvm", 2), (b.Node, b.CtId, b.RootStorage?.Name, b.AllTemplates.Count));
                Assert.Equal(("vmbr0", true), (b.Bridge?.Name, b.Pools.Contains("web")));

                // General checks itself: a DNS hostname, matching passwords, some way to sign in; no jumping past it.
                b.Hostname = "bad name";
                b.NextCommand.Execute(null);
                Assert.Equal((0, "Hostname: letters, digits, - and . (a DNS name)."), (b.Step, b.Error));
                b.GoToCommand.Execute(b.Steps[PveCtWizardViewModel.ConfirmStep]);
                Assert.Equal(0, b.Step);
                b.Hostname = "app-01";
                b.NextCommand.Execute(null);
                Assert.Equal("Set a root password or an SSH key: else nobody can sign in.", b.Error);
                (b.Password, b.Repeat) = ("secret1", "secret2");
                b.NextCommand.Execute(null);
                Assert.Equal("The two passwords differ.", b.Error);
                (b.Repeat, b.Keyctl) = ("secret1", true);
                b.NextCommand.Execute(null);

                // Template: none picked, no next step; the search narrows the list.
                b.NextCommand.Execute(null);
                Assert.Equal((PveCtWizardViewModel.TemplateStep, "Pick a template (or download one from the catalogue)."), (b.Step, b.Error));
                b.TemplateFilter = "debian";
                b.Template = Assert.Single(b.Templates);
                b.NextCommand.Execute(null);

                // Disks: a bind mount needs the node directory's full path.
                b.RootSize = "16";
                b.AddMountCommand.Execute(null);
                b.AddMountCommand.Execute(null);
                (b.Mounts[1].Kind, b.Mounts[1].Path) = (PveCtMountRow.Bind, "/srv");
                b.NextCommand.Execute(null);
                Assert.Equal("Mount point 2: the node directory's full path.", b.Error);
                b.Mounts[1].HostPath = "/tank/media";
                b.NextCommand.Execute(null);
                (b.Cores, b.CpuLimit) = ("2", "1.5");
                b.NextCommand.Execute(null);
                b.SetMemoryCommand.Execute(1024);
                Assert.Equal("1 GiB", b.MemorySummary);
                b.NextCommand.Execute(null);

                // Network: a static address is checked.
                b.Ipv4Mode = PveCtWizardViewModel.Static;
                b.Ip = "192.168.1.50";
                b.NextCommand.Execute(null);
                Assert.Equal("IPv4: an address with its prefix, such as 192.168.1.50/24.", b.Error);
                (b.Ip, b.Gateway, b.Ipv6Mode, b.Vlan) = ("192.168.1.50/24", "192.168.1.1", PveCtWizardViewModel.Slaac, "20");
                b.NextCommand.Execute(null);
                b.DnsServers = "1.1.1.1, nope";
                b.NextCommand.Execute(null);
                Assert.Equal("DNS server nope: an IP address.", b.Error);
                b.DnsServers = "1.1.1.1, 9.9.9.9";
                b.NextCommand.Execute(null);
                Assert.Equal(PveCtWizardViewModel.ConfirmStep, b.Step);
                Assert.Contains(b.Summary, f => f.Label == "Disks" && f.Value == "root: 16 GiB on local-lvm\n/data: 8 GiB on local-lvm\n/srv: /tank/media on the node");
                b.Start = true;
                await Settle(2);
                Assert.True(b.TryFinish());
                w.Close();
                (b.RootStorage, b.Bridge, b.Template, b.Mounts[0].Storage) = (null, null, null, null); // as above
                return true;
            };
            await pve.CreateContainerCommand.ExecuteAsync(pve.Rows.Single(r => r.Name == "server"));
            Assert.NotNull(seen);
            Assert.Equal(("", ""), (seen.Password, seen.Repeat)); // forgotten once sent
            var create = Assert.Single(api.Requests, r => r.StartsWith("POST nodes/server/lxc ", StringComparison.Ordinal));
            foreach (var part in (string[])["vmid=9901", "hostname=app-01", "ostemplate=local%3Avztmpl%2Fdebian-12-standard_12.7-1_amd64.tar.zst", "rootfs=local-lvm%3A16",
                         "unprivileged=1", "features=nesting%3D1%2Ckeyctl%3D1", "password=secret1", "cores=2", "cpulimit=1.5", "memory=1024", "swap=512",
                         "mp0=local-lvm%3A8%2Cmp%3D%2Fdata%2Cbackup%3D1", "mp1=%2Ftank%2Fmedia%2Cmp%3D%2Fsrv",
                         "net0=name%3Deth0%2Cbridge%3Dvmbr0%2Cip%3D192.168.1.50%2F24%2Cgw%3D192.168.1.1%2Cip6%3Dauto%2Ctag%3D20%2Cfirewall%3D1",
                         "nameserver=1.1.1.1+9.9.9.9", "start=1"])
                Assert.Contains(part, create, StringComparison.Ordinal);
        }
        finally
        {
            Ui.ShowDialogOverride = null;
            Close(window, root);
        }
    });

    [Fact]
    public Task Guest_details_show_summary_snapshots_as_a_tree_and_tasks() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var api = Cluster();
        var (window, _, ws, pve, s) = await OpenAsync(root, api);
        try
        {
            pve.OpenDetails(pve.Rows.Single(r => r.Name == "web"));
            var tab = Assert.IsType<PveGuestTabViewModel>(ws.SelectedTab);
            Assert.Equal("web (100)", tab.Title);
            await tab.RefreshCommand.ExecuteAsync(null);
            Assert.Contains(tab.Facts, f => f is { Label: "Addresses", Value: "192.168.1.10" });
            Assert.Contains(tab.Facts, f => f is { Label: "OS type", Value: "l26 (Linux)" });
            Assert.Equal(["scsi0"], PveGuestTabViewModel.Disks(tab.Config!));
            await Until(() => window.GetVisualDescendants().OfType<PveGuestView>().Any(v => v.IsEffectivelyVisible), "the details view");

            tab.SubTab = PveGuestTabViewModel.SnapshotsTab;
            await tab.RefreshCommand.ExecuteAsync(null);
            Assert.Equal([("base", 0), ("upgrade", 1), ("Now (running state)", 2)], tab.Snapshots.Select(x => (x.Name, x.Depth)));
            Assert.True(tab.Snapshots[1].WithRam);

            tab.SubTab = PveGuestTabViewModel.MetricsTab;
            await tab.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(["CPU %", "Memory", "Network", "Disk IO"], tab.Charts.Select(c => c.Title));
            Assert.Equal([10d, 20d], tab.Charts[0].Lines[0].Values.Select(v => Math.Round(v)));

            tab.SubTab = PveGuestTabViewModel.GuestTasksTab;
            await tab.RefreshCommand.ExecuteAsync(null);
            var task = Assert.Single(tab.Tasks); // the guest's only, not 101's
            tab.SelectedTask = task;
            await tab.RefreshCommand.ExecuteAsync(null);
            Assert.Contains("TASK ERROR", tab.TaskLog);

            // One tab per guest.
            pve.OpenDetails(pve.Rows.Single(r => r.Name == "web"));
            Assert.Single(ws.Tabs.OfType<PveGuestTabViewModel>());
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task A_poll_of_500_guests_costs_the_ui_thread_little() => Sta.Run(async () =>
    {
        var (root, _) = Workspace();
        var api = new FakePve();
        for (var i = 0; i < 500; i++)
            api.Guests.Add(FakePve.Guest(1000 + i, $"guest-{i:D3}", i % 3 == 0 ? "lxc" : "qemu", i % 4 == 0 ? "stopped" : "running", node: i % 2 == 0 ? "server" : "other", tags: i % 5 == 0 ? "prod" : ""));
        var (window, main, _, pve, s) = await OpenAsync(root, api);
        try
        {
            await ShowPaneAsync(window, main);
            Assert.True(pve.Rows.Count > 500);
            var rng = new Random(1);
            ConcurrentQueue<double> stalls = new();
            Perf.StartWatchdog(Dispatcher.UIThread, stalls.Enqueue, 0, 2);
            // The apply itself, and the worst UI-thread step after it (bindings, layout and render of the visible rows included).
            async Task<(double Apply, double Step)> Worst(int rounds, bool reshape)
            {
                var (apply, step) = (0d, 0d);
                for (var r = 0; r < rounds; r++)
                {
                    lock (api.Guests)
                    {
                        api.Guests.Clear();
                        for (var i = 0; i < 500; i++)
                            if (!reshape || i != 10 + r) // reshape: a different guest is missing each round (one goes, one comes back)
                                api.Guests.Add(FakePve.Guest(1000 + i, $"guest-{i:D3}", i % 3 == 0 ? "lxc" : "qemu", rng.Next(4) == 0 ? "stopped" : "running",
                                    node: i % 2 == 0 ? "server" : "other", cpu: rng.NextDouble()));
                    }
                    var view = await Task.Run(async () => ProxmoxViewModel.Build(await s.Client!.ResourcesAsync(CancellationToken.None)));
                    await Settle(2);
                    stalls.Clear();
                    var sw = Stopwatch.StartNew();
                    pve.Apply(s, view);
                    apply = Math.Max(apply, sw.Elapsed.TotalMilliseconds);
                    await Settle(3);
                    step = Math.Max(step, stalls.IsEmpty ? 0 : stalls.Max());
                }
                return (apply, step);
            }
            await Worst(2, false);
            await Worst(2, true); // warm up (JIT, first containers)
            var values = await Worst(10, false);
            var reshaped = await Worst(5, true);
            // The UI step includes the headless platform's render, which the real app does on its render thread.
            var line = $"PVEPERF 500 guests: values-only poll apply {values.Apply:0.0} ms (worst UI step {values.Step:0} ms); a guest comes and goes (list change) {reshaped.Apply:0.0} ms (worst UI step {reshaped.Step:0} ms)";
            TestContext.Current.TestOutputHelper?.WriteLine(line);
            Console.WriteLine(line);
            Assert.True(values.Apply < 50 && reshaped.Apply < 50 && values.Step < 50 && reshaped.Step < 50, line);
        }
        finally { Close(window, root); }
    });
}
