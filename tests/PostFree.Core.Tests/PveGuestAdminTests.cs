using System.Net;
using System.Text;
using PostFree.Core.Proxmox;

namespace PostFree.Core.Tests;

/// <summary>
/// Guest administration: option strings, the Hardware list (order, labels, what waits for the next start, free slots, boot order),
/// backup jobs (option objects as text, the edit's changes, Run now per node) and the guest agent (exec polled to its end, files).
/// </summary>
public sealed class PveGuestAdminTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Options_parse_set_and_keep_their_order()
    {
        const string nic = "virtio=BC:24:11:00:00:01,bridge=vmbr0,firewall=1";
        Assert.Equal([new("virtio", "BC:24:11:00:00:01"), new("bridge", "vmbr0"), new("firewall", "1")], PveOptions.Parse(nic));
        Assert.Equal("virtio=BC:24:11:00:00:01,bridge=vmbr1,firewall=1,tag=10", PveOptions.Set(PveOptions.Set(nic, "bridge", "vmbr1"), "tag", "10"));
        Assert.Equal("virtio=BC:24:11:00:00:01,bridge=vmbr0", PveOptions.Set(nic, "firewall", null));
        Assert.Equal("local-lvm:vm-100-disk-0", PveOptions.Parse("local-lvm:vm-100-disk-0,size=32G")[0].Value);
        Assert.Equal("", PveOptions.Parse("local-lvm:vm-100-disk-0,size=32G")[0].Key);
        Assert.Equal("scsi0;ide2", PveOptions.Get("order=scsi0;ide2", "order"));
    }

    static readonly Dictionary<string, string> Vm = new()
    {
        ["name"] = "web", ["memory"] = "4096", ["balloon"] = "1024", ["sockets"] = "1", ["cores"] = "4", ["cpu"] = "host,flags=+aes", ["bios"] = "ovmf",
        ["scsi10"] = "local-lvm:vm-100-disk-2,size=8G", ["scsi0"] = "local-lvm:vm-100-disk-0,size=32G,discard=on", ["scsi2"] = "local-lvm:vm-100-disk-1,size=8G",
        ["ide2"] = "local:iso/debian.iso,media=cdrom", ["ide0"] = "local-lvm:vm-100-cloudinit,media=cdrom", ["efidisk0"] = "local-lvm:vm-100-disk-9,efitype=4m",
        ["net0"] = "virtio=BC:24:11:00:00:01,bridge=vmbr0", ["usb0"] = "host=0781:5583", ["hostpci0"] = "0000:01:00,pcie=1", ["unused0"] = "local-lvm:vm-100-disk-5",
        ["boot"] = "order=scsi0;ide2;net0", ["agent"] = "enabled=1,fstrim_cloned_disks=1", ["digest"] = "d1", ["smbios1"] = "uuid=1",
    };

    [Fact]
    public void A_vms_hardware_list_is_ordered_and_labelled()
    {
        var items = PveHardware.Items(PveGuestKind.Qemu, Vm);
        Assert.Equal(
        [
            "Memory", "Processors", "BIOS", "Display", "Machine", "SCSI controller", "Hard disk (scsi0)", "Hard disk (scsi2)", "Hard disk (scsi10)", "EFI disk (efidisk0)",
            "CD/DVD drive (ide2)", "Cloud-init drive (ide0)", "Network device (net0)", "USB device (usb0)", "PCI device (hostpci0)", "Unused disk (unused0)", "Boot order", "QEMU guest agent",
        ], items.Select(i => i.Label));
        Assert.Equal("4096 MiB · at least 1024 MiB", items[0].Value);
        Assert.Equal("4 (1 socket, 4 cores) · host", items[1].Value);
        Assert.Equal(("OVMF (UEFI)", "scsi0, ide2, net0", "enabled"), (items[2].Value, items[^2].Value, items[^1].Value));
        Assert.True(items.Single(i => i.Key == "scsi0") is { CanMove: true, CanResize: true, CanRemove: true });
        Assert.True(items.Single(i => i.Key == "memory") is { CanRemove: false, CanMove: false });
        Assert.True(PveHardware.AgentEnabled(Vm));
        Assert.Equal(["ide2", "net0", "scsi0", "scsi2", "scsi10"], PveHardware.BootCandidates(Vm)); // not the cloud-init drive
        Assert.Equal(("scsi1", "net1", "sata0", "usb1"), (PveHardware.FreeKey(Vm, "scsi"), PveHardware.FreeKey(Vm, "net"), PveHardware.FreeKey(Vm, "sata"), PveHardware.FreeKey(Vm, "usb")));

        var lxc = PveHardware.Items(PveGuestKind.Lxc, new Dictionary<string, string>
        {
            ["memory"] = "1024", ["swap"] = "256", ["rootfs"] = "local-lvm:subvol-101-disk-0,size=8G", ["mp0"] = "/srv/data,mp=/data", ["net0"] = "name=eth0,bridge=vmbr0,ip=dhcp", ["features"] = "nesting=1",
        });
        Assert.Equal(["Memory", "Cores", "Root disk", "Mount point (mp0)", "Network device (net0)", "Features"], lxc.Select(i => i.Label));
        Assert.True(lxc[3] is { CanMove: false, CanResize: false, CanRemove: true }); // a bind mount
    }

    [Fact]
    public async Task Pending_changes_show_on_their_rows()
    {
        var api = new Fake(r => r.Path == "nodes/pve/qemu/100/pending" ? Data("""
            [{"key":"memory","value":2048,"pending":4096},{"key":"cores","value":2},{"key":"net0","value":"virtio=AA,bridge=vmbr0"},
             {"key":"net1","pending":"virtio=BB,bridge=vmbr1"},{"key":"usb0","value":"spice","delete":1},{"key":"digest","value":"d1"}]
            """) : null);
        using var client = api.Client();
        var (now, next) = await client.PendingAsync(new PveGuest("pve", PveGuestKind.Qemu, 100), Ct);
        Assert.Equal(("2048", "4096"), (now["memory"], next["memory"]));
        Assert.False(next.ContainsKey("usb0"));

        var items = PveHardware.WithPending(PveGuestKind.Qemu, now, next);
        Assert.Equal("4096 MiB", items.Single(i => i.Key == "memory").Pending);
        Assert.Null(items.Single(i => i.Key == "net0").Pending);
        Assert.True(items.Single(i => i.Key == "net1") is { Value: "", Pending: "virtio=BB,bridge=vmbr1", PendingText: "at the next start: virtio=BB,bridge=vmbr1" });
        Assert.Equal("removed at the next start", items.Single(i => i.Key == "usb0").PendingText);
        Assert.Equal(["net0", "net1", "usb0"], items.Where(i => i.Kind is PveHardwareKind.Network or PveHardwareKind.Usb).Select(i => i.Key));
    }

    [Fact]
    public async Task Backup_jobs_read_their_options_as_text_and_run_now_per_node()
    {
        var api = new Fake(r => (r.Method, r.Path) switch
        {
            ("GET", "cluster/backup") => Data("""
                [{"id":"backup-b","schedule":"sat 02:00","storage":"pbs","vmid":"100,101,102","mode":"snapshot","enabled":0,"prune-backups":{"keep-last":"3","keep-weekly":2},"next-run":1700000000},
                 {"id":"backup-a","schedule":"21:00","storage":"nas","all":1,"exclude":"105","compress":"zstd","comment":"nightly","node":"pve1","type":"vzdump"}]
                """),
            ("GET", "cluster/backup-info/not-backed-up") => Data("""[{"vmid":105,"name":"scratch","type":"qemu"}]"""),
            ("POST", "nodes/pve2/vzdump") => Data("\"UPID:pve2:1:2:3:vzdump::root@pam:\""),
            _ => Data("null"),
        });
        using var client = api.Client();
        var jobs = await client.BackupJobsAsync(Ct);
        Assert.Equal(["backup-a", "backup-b"], jobs.Select(j => j.Id)); // by schedule
        var (nightly, weekly) = (jobs[0], jobs[1]);
        Assert.Equal(("All but 105", "Guests 100, 101, 102"), (nightly.Selection, weekly.Selection));
        Assert.Equal("keep-last=3,keep-weekly=2", weekly.Get("prune-backups"));
        Assert.False(weekly.Enabled);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000), weekly.NextRun);
        Assert.Equal(["scratch (105)"], await client.NotBackedUpAsync(Ct));

        // An edit sends what changed and deletes what was emptied.
        var (set, delete) = PveBackupJobs.Changes(weekly.All, new Dictionary<string, string> { ["schedule"] = "sat 02:00", ["vmid"] = "", ["all"] = "1", ["storage"] = "nas" }, ["schedule", "vmid", "all", "storage"]);
        Assert.Equal(new Dictionary<string, string> { ["all"] = "1", ["storage"] = "nas" }, set);
        Assert.Equal(["vmid"], delete);
        Assert.Null(PveBackupJobs.ParseIds("100 abc"));
        Assert.Equal([100, 101], PveBackupJobs.ParseIds("100, 101 100"));

        // Run now: guests by their node (an offline node's are left out); all guests on the job's node only.
        var plan = PveBackupJobs.RunNow(weekly, ["pve1", "pve2"], new Dictionary<int, string> { [100] = "pve2", [101] = "pve1", [102] = "pve3" });
        Assert.Equal([("pve1", "101"), ("pve2", "100")], plan.Select(p => (p.Node, p.Args["vmid"])));
        Assert.False(plan[0].Args.ContainsKey("schedule") || plan[0].Args.ContainsKey("enabled") || plan[0].Args.ContainsKey("id"));
        Assert.Equal("keep-last=3,keep-weekly=2", plan[0].Args["prune-backups"]);
        var all = Assert.Single(PveBackupJobs.RunNow(nightly, ["pve1", "pve2"], new Dictionary<int, string>()));
        Assert.Equal(("pve1", "1", "105"), (all.Node, all.Args["all"], all.Args["exclude"]));
        Assert.False(all.Args.ContainsKey("comment") || all.Args.ContainsKey("node"));

        await client.VzdumpAsync("pve2", plan[1].Args, Ct);
        Assert.Contains(api.Requests, r => r.Path == "nodes/pve2/vzdump" && r.Body.Contains("vmid=100", StringComparison.Ordinal) && r.Body.Contains("storage=pbs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Agent_exec_waits_for_the_end_and_files_go_both_ways()
    {
        var polls = 0;
        var api = new Fake(r => (r.Method, r.Path) switch
        {
            ("POST", "nodes/pve/qemu/100/agent/exec") => Data("""{"pid":42}"""),
            ("GET", "nodes/pve/qemu/100/agent/exec-status") => ++polls < 2 ? Data("""{"exited":0}""") : Data("""{"exited":1,"exitcode":3,"out-data":"hello\n","err-data":"oops\n"}"""),
            ("GET", "nodes/pve/qemu/100/agent/file-read") => Data("""{"content":"PRETTY_NAME=Debian","bytes-read":18}"""),
            ("POST", "nodes/pve/qemu/100/agent/fsfreeze-freeze") => Data("""{"result":2}"""),
            ("GET", "nodes/pve/qemu/100/agent/get-osinfo") => Data("""{"result":{"pretty-name":"Debian GNU/Linux 12 (bookworm)","kernel-release":"6.1.0"}}"""),
            ("GET", "nodes/pve/qemu/100/agent/get-fsinfo") => Data("""{"result":[{"mountpoint":"/","type":"ext4","used-bytes":1073741824,"total-bytes":10737418240}]}"""),
            ("GET", "nodes/pve/qemu/100/agent/get-host-name") => Data("""{"result":{"host-name":"web"}}"""),
            ("GET", _) when r.Path.StartsWith("nodes/pve/qemu/100/agent/", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            _ => Data("null"),
        });
        using var client = api.Client();
        var guest = new PveGuest("pve", PveGuestKind.Qemu, 100);

        var r = await client.AgentExecAsync(guest, ["/bin/sh", "-c", "echo hello; exit 3"], null, Ct);
        Assert.Equal((3, "hello\n", "oops\n", false), (r.ExitCode, r.Out, r.Err, r.Truncated));
        Assert.Equal("command=%2Fbin%2Fsh&command=-c&command=echo+hello%3B+exit+3", api.Requests.First(x => x.Path.EndsWith("/exec", StringComparison.Ordinal)).Body);
        Assert.Equal(2, polls);

        Assert.Equal(("PRETTY_NAME=Debian", false), await client.AgentReadFileAsync(guest, "/etc/os-release", Ct));
        Assert.Contains(api.Requests, x => x.Query == "?file=%2Fetc%2Fos-release");
        await client.AgentWriteFileAsync(guest, "/etc/motd", "hi", Ct);
        Assert.Contains(api.Requests, x => x.Body == "file=%2Fetc%2Fmotd&content=hi");
        Assert.Equal("2", await client.AgentCommandAsync(guest, "fsfreeze-freeze", Ct));

        var info = await client.AgentInfoAsync(guest, Ct);
        Assert.Equal(("Debian GNU/Linux 12 (bookworm)", "6.1.0", "web"), (info.Os, info.Kernel, info.HostName));
        Assert.Equal(new PveAgentFs("/", "ext4", 1073741824, 10737418240), Assert.Single(info.FileSystems));
        Assert.Null(info.Users); // the agent didn't answer that one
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
