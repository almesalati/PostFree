using System.Net;
using System.Text;
using PostFree.Core.Proxmox;

namespace PostFree.Core.Tests;

/// <summary>Cloud-init: settings parsing and the update form, disk helpers, and the quick-deploy and cloud-template flows against a fake API.</summary>
public sealed class PveCloudInitTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Settings_parse_and_updates_encode_as_proxmox_wants()
    {
        var all = new Dictionary<string, string>
        {
            ["ide2"] = "local-lvm:vm-101-cloudinit,media=cdrom", ["scsi0"] = "local-lvm:vm-101-disk-0,size=2252M", ["net0"] = "virtio=AA,bridge=vmbr0",
            ["net1"] = "virtio=BB,bridge=vmbr1", ["ipconfig0"] = "ip=10.0.0.5/24,gw=10.0.0.1,ip6=auto", ["ciuser"] = "debian", ["cipassword"] = "**********",
            ["sshkeys"] = "ssh-ed25519%20AAAA%2Bx%20me%40pc%0A", ["ciupgrade"] = "0", ["boot"] = "order=ide2;scsi0;net0",
        };
        var s = PveCloudInitSettings.From(all);
        Assert.Equal(("ide2", "debian", true, "ssh-ed25519 AAAA+x me@pc", false), (s.Drive, s.User, s.HasPassword, s.SshKeys, s.Upgrade));
        Assert.Equal([0, 1], s.Nics);
        Assert.Equal(new PveIpConfig("10.0.0.5/24", "10.0.0.1", "auto"), s.IpConfigs[0]);
        Assert.Equal("ip=10.0.0.5/24,gw=10.0.0.1,ip6=auto", s.IpConfigs[0].ToString());
        Assert.Equal("ip=dhcp", PveIpConfig.Dhcp.ToString());
        Assert.True(PveIpConfig.IsValid("10.0.0.5/24", v6: false) && PveIpConfig.IsValid("dhcp", false) && PveIpConfig.IsValid("", false) && PveIpConfig.IsValid("auto", v6: true));
        Assert.True(PveIpConfig.IsValid("2001:db8::5/64", v6: true));
        Assert.False(PveIpConfig.IsValid("10.0.0.5", false) || PveIpConfig.IsValid("10.0.0.5/33", false) || PveIpConfig.IsValid("2001:db8::5/64", false) || PveIpConfig.IsValid("auto", false));
        Assert.False(PveIpConfig.IsValidGateway("10.0.0.1/24", false));

        var (set, delete) = new PveCloudInitUpdate
        {
            User = "ops", Password = "", SshKeys = " ssh-ed25519 AAAA+x me@pc \r\n\n", IpConfigs = new Dictionary<int, PveIpConfig?> { [0] = PveIpConfig.Dhcp, [1] = null },
            Nameserver = "1.1.1.1 9.9.9.9", SearchDomain = "", Upgrade = true,
        }.Form();
        Assert.Equal("ops", set["ciuser"]);
        Assert.Equal("ssh-ed25519%20AAAA%2Bx%20me%40pc%0A", set["sshkeys"]);
        Assert.Equal(("ip=dhcp", "1.1.1.1 9.9.9.9", "1"), (set["ipconfig0"], set["nameserver"], set["ciupgrade"]));
        Assert.Equal(["cipassword", "ipconfig1", "searchdomain"], delete.Order());

        Assert.Equal("scsi0", PveCloudInit.BootDisk(all)); // ide2 is the cloud-init drive, not a disk
        Assert.Equal(["scsi0"], PveCloudInit.Disks(all));
        Assert.Equal("ide0", PveCloudInit.FreeDriveSlot(all));
        Assert.Equal(2252 / 1024d, PveCloudInit.SizeGiB(all["scsi0"]));
        Assert.Equal(32, PveCloudInit.SizeGiB("x,size=32G"));
        Assert.Null(PveCloudInit.SizeGiB("local:iso/x.iso,media=cdrom"));

        Assert.Equal("noble-server-cloudimg-amd64.qcow2", PveCloudInit.ImportName("https://cloud-images.ubuntu.com/noble/current/noble-server-cloudimg-amd64.img"));
        Assert.Equal("debian-13-genericcloud-amd64.qcow2", PveCloudInit.ImportName(PveCloudInit.Images[0].Url));
        Assert.Throws<ArgumentException>(() => PveCloudInit.ImportName("https://example.org/disk.iso"));
        Assert.Throws<ArgumentException>(() => PveCloudInit.ImportName("ftp://example.org/disk.qcow2"));
    }

    [Fact]
    public async Task Deploy_clones_configures_grows_the_boot_disk_and_starts()
    {
        const string Clone = "UPID:pve:1:1:1:qmclone:9000:root@pam:", Start = "UPID:pve:2:2:2:qmstart:101:root@pam:";
        var api = new Fake(r => (r.Method, r.Path) switch
        {
            ("POST", "nodes/pve/qemu/9000/clone") => Data($"\"{Clone}\""),
            ("POST", "nodes/pve/qemu/101/status/start") => Data($"\"{Start}\""),
            ("GET", var p) when p.EndsWith("/status", StringComparison.Ordinal) => Data("""{"status":"stopped","exitstatus":"OK"}"""),
            ("PUT", "nodes/pve/qemu/101/config") => Data("null"),
            ("GET", "nodes/pve/qemu/101/config") => Data("""{"scsi0":"local-lvm:base-9000-disk-0/vm-101-disk-0,size=2G","ide2":"local-lvm:vm-101-cloudinit,media=cdrom","boot":"order=scsi0"}"""),
            ("PUT", "nodes/pve/qemu/101/resize") => Data("null"),
            _ => null,
        });
        using var client = api.Client();
        List<string> steps = [];
        var deploy = new PveDeploy(new("pve", PveGuestKind.Qemu, 9000), 101, "web-01")
        {
            Cores = 4, DiskGiB = 20, Start = true,
            CloudInit = new() { User = "ops", SshKeys = "ssh-ed25519 AAAA me", IpConfigs = new Dictionary<int, PveIpConfig?> { [0] = new("10.0.0.7/24", "10.0.0.1") } },
        };

        Assert.Null(await client.DeployAsync(deploy, new SyncProgress(steps.Add), Ct));

        Assert.Equal(["Cloning…", "Configuring…", "Resizing the disk…", "Starting…"], steps);
        var clone = api.Requests.Single(r => r.Path.EndsWith("/clone", StringComparison.Ordinal));
        Assert.Contains("newid=101", clone.Body, StringComparison.Ordinal);
        Assert.Contains("full=0", clone.Body, StringComparison.Ordinal);
        var config = api.Requests.Single(r => r is { Method: "PUT", Path: "nodes/pve/qemu/101/config" }).Body;
        Assert.Contains("ciuser=ops", config, StringComparison.Ordinal);
        Assert.Contains("cores=4", config, StringComparison.Ordinal);
        Assert.Contains("sshkeys=ssh-ed25519%2520AAAA%2520me%250A", config, StringComparison.Ordinal); // URL-encoded, then form-encoded
        Assert.Contains("ipconfig0=ip%3D10.0.0.7%2F24%2Cgw%3D10.0.0.1", config, StringComparison.Ordinal);
        Assert.Equal("disk=scsi0&size=20G", api.Requests.Single(r => r.Path.EndsWith("/resize", StringComparison.Ordinal)).Body);
    }

    [Fact]
    public async Task Cloud_template_downloads_once_imports_and_stops_at_a_failed_step()
    {
        const string Download = "UPID:pve:3:3:3:download:x:root@pam:", Create = "UPID:pve:4:4:4:qmcreate:9001:root@pam:";
        var haveImage = false;
        var api = new Fake(r => (r.Method, r.Path) switch
        {
            ("GET", "nodes/pve/storage/local/content") => Data(haveImage ? """[{"volid":"local:import/debian-13-genericcloud-amd64.qcow2","content":"import"}]""" : "[]"),
            ("POST", "nodes/pve/storage/local/download-url") => Data($"\"{Download}\""),
            ("POST", "nodes/pve/qemu") => Data($"\"{Create}\""),
            ("GET", var p) when p.Contains("download", StringComparison.Ordinal) => Data("""{"status":"stopped","exitstatus":"OK"}"""),
            ("GET", var p) when p.Contains("qmcreate", StringComparison.Ordinal) => Data("""{"status":"stopped","exitstatus":"storage 'local-lvm' does not exist"}"""),
            _ => null,
        });
        using var client = api.Client();
        var t = new PveCloudTemplate("pve", 9001, "debian-13", PveCloudInit.Images[0].Url, "local", "local-lvm") { CloudInit = new() { User = "debian" } };

        Assert.Equal(Create, await client.CreateCloudTemplateAsync(t, null, Ct)); // the failed step, for its log
        var download = api.Requests.Single(r => r.Path.EndsWith("download-url", StringComparison.Ordinal)).Body;
        Assert.Contains("content=import", download, StringComparison.Ordinal);
        Assert.Contains("filename=debian-13-genericcloud-amd64.qcow2", download, StringComparison.Ordinal);
        var create = api.Requests.Single(r => r is { Method: "POST", Path: "nodes/pve/qemu" }).Body;
        Assert.Contains("scsi0=local-lvm%3A0%2Cimport-from%3Dlocal%3Aimport%2Fdebian-13-genericcloud-amd64.qcow2", create, StringComparison.Ordinal);
        Assert.Contains("ide2=local-lvm%3Acloudinit", create, StringComparison.Ordinal);
        Assert.Contains("ciuser=debian", create, StringComparison.Ordinal);
        Assert.DoesNotContain(api.Requests, r => r.Path.EndsWith("/template", StringComparison.Ordinal));

        haveImage = true;
        api.Requests.Clear();
        await client.CreateCloudTemplateAsync(t, null, Ct);
        Assert.DoesNotContain(api.Requests, r => r.Path.EndsWith("download-url", StringComparison.Ordinal)); // already on the storage
    }

    static HttpResponseMessage Data(string json) => new(HttpStatusCode.OK) { Content = new StringContent($"{{\"data\":{json}}}", Encoding.UTF8, "application/json") };

    sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    sealed record Seen(string Method, string Path, string Body);

    sealed class Fake(Func<Seen, HttpResponseMessage?> respond) : HttpMessageHandler
    {
        public List<Seen> Requests { get; } = [];

        public PveClient Client() => new(new PveTarget(new Uri("https://pve:8006/"), "root@pam", PveAuthKind.ApiToken, "t", "s", null), this);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var seen = new Seen(request.Method.Method, request.RequestUri!.AbsolutePath["/api2/json/".Length..],
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            lock (Requests) Requests.Add(seen);
            return respond(seen) ?? new HttpResponseMessage(HttpStatusCode.NotImplemented) { ReasonPhrase = $"{seen.Method} {seen.Path}" };
        }
    }
}
