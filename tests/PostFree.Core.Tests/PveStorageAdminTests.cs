using System.Net;
using System.Text;
using PostFree.Core.Proxmox;

namespace PostFree.Core.Tests;

/// <summary>Storage administration against a fake API: the datacenter's storages, scans, uploads (multipart, progress), disks and SMART.</summary>
public sealed class PveStorageAdminTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Storage_config_reads_creates_updates_and_scans()
    {
        var api = new Fake(r => (r.Method, r.Path) switch
        {
            ("GET", "storage") => Data("""[{"storage":"nas","type":"nfs","server":"10.0.0.2","export":"/pve","content":"backup,iso","disable":1,"digest":"d9"},{"storage":"local","type":"dir","path":"/var/lib/vz","content":"iso"}]"""),
            ("GET", "nodes/pve/scan/nfs") => Data("""[{"path":"/pve","options":"*"},{"path":"/media","options":"*"}]"""),
            _ => Data("null"),
        });
        using var client = api.Client();

        var configs = await client.StorageConfigsAsync(Ct);
        Assert.Equal(["local", "nas"], configs.Select(c => c.Storage));
        Assert.True(configs[1] is { Type: "nfs", Disabled: true, Content: "backup,iso", Nodes: null });
        Assert.Equal("10.0.0.2", configs[1].Get("server"));

        Assert.Equal(["/media", "/pve"], await client.ScanAsync("pve", "nfs", "path", Ct, ("server", "10.0.0.2")));
        Assert.Contains(api.Requests, r => r.Query == "?server=10.0.0.2");

        await client.CreateStorageAsync(new Dictionary<string, string> { ["storage"] = "nas2", ["type"] = "nfs", ["server"] = "10.0.0.3", ["export"] = "/x", ["content"] = "backup" }, Ct);
        Assert.Equal("storage=nas2&type=nfs&server=10.0.0.3&export=%2Fx&content=backup", api.Requests.Single(r => r is { Method: "POST", Path: "storage" }).Body);

        await client.UpdateStorageAsync("nas", new Dictionary<string, string> { ["content"] = "backup" }, ["disable", "nodes"], Ct, "d9");
        Assert.Equal("content=backup&delete=disable%2Cnodes&digest=d9", api.Requests.Single(r => r is { Method: "PUT", Path: "storage/nas" }).Body);

        Assert.Equal("NFS", PveStorageTypes.Of("nfs").Name);
        Assert.Contains(PveStorageTypes.Of("pbs").Fields, f => f is { Key: "password", Secret: true });
    }

    [Fact]
    public async Task Upload_streams_the_file_last_in_a_multipart_form_with_progress()
    {
        var file = Path.Combine(Path.GetTempPath(), $"pf-upload-{Guid.NewGuid():N}.iso");
        await File.WriteAllBytesAsync(file, new byte[600 * 1024], Ct);
        try
        {
            var api = new Fake(r => r.Path == "nodes/pve/storage/local/upload" ? Data("\"UPID:pve:1:1:1:imgcopy::root@pam:\"") : null);
            using var client = api.Client();
            List<long> sent = [];
            var upid = await client.UploadAsync("pve", "local", "iso", file, new SyncProgress<long>(sent.Add), Ct, "ABCDEF");

            Assert.StartsWith("UPID:", upid, StringComparison.Ordinal);
            var body = api.Requests.Single().Body;
            var (content, sum, part) = (body.IndexOf("name=content", StringComparison.Ordinal), body.IndexOf("name=checksum", StringComparison.Ordinal),
                body.IndexOf($"name=filename; filename={Path.GetFileName(file)}", StringComparison.Ordinal));
            Assert.True(content >= 0 && sum > content && part > sum, body[..Math.Min(body.Length, 600)]); // fields first, the file last
            Assert.Contains("abcdef", body, StringComparison.Ordinal); // checksum lower-cased
            Assert.Equal(600 * 1024, sent[^1]);
            Assert.True(sent.Count >= 2);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Disks_and_smart_parse_and_create_sends_the_kind_and_disks()
    {
        var api = new Fake(r => (r.Method, r.Path) switch
        {
            ("GET", "nodes/pve/disks/list") => Data("""[{"devpath":"/dev/sdb","model":"WD","serial":"S1","size":1000204886016,"type":"hdd","health":"PASSED","used":"","wearout":"N/A","gpt":0},{"devpath":"/dev/nvme0n1","size":"512110190592","type":"nvme","health":"PASSED","used":"LVM","wearout":98,"gpt":1}]"""),
            ("GET", "nodes/pve/disks/smart") => Data("""{"health":"PASSED","type":"ata","attributes":[{"id":"  5","name":"Reallocated_Sector_Ct","value":100,"worst":100,"threshold":10,"raw":"0","fail":"-"}]}"""),
            ("POST", "nodes/pve/disks/zfs") => Data("\"UPID:pve:2:2:2:zfscreate:tank:root@pam:\""),
            _ => null,
        });
        using var client = api.Client();

        var disks = await client.DisksAsync("pve", Ct);
        Assert.Equal(["/dev/nvme0n1", "/dev/sdb"], disks.Select(d => d.DevPath));
        Assert.True(disks[1] is { IsFree: true, Gpt: false, Size: 1000204886016 });
        Assert.True(disks[0] is { IsFree: false, Used: "LVM", Wearout: "98", Gpt: true, Size: 512110190592 });

        var smart = await client.SmartAsync("pve", "/dev/sdb", Ct);
        Assert.StartsWith("Health: PASSED", smart, StringComparison.Ordinal);
        Assert.Contains("Reallocated_Sector_Ct", smart, StringComparison.Ordinal);

        await client.CreateOnDisksAsync("pve", "zfs", "tank", new Dictionary<string, string> { ["raidlevel"] = "mirror", ["devices"] = "/dev/sdb,/dev/sdc" }, true, Ct);
        Assert.Equal("name=tank&add_storage=1&raidlevel=mirror&devices=%2Fdev%2Fsdb%2C%2Fdev%2Fsdc", api.Requests.Single(r => r.Method == "POST").Body);
    }

    static HttpResponseMessage Data(string json) => new(HttpStatusCode.OK) { Content = new StringContent($"{{\"data\":{json}}}", Encoding.UTF8, "application/json") };

    sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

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
            return respond(seen) ?? new HttpResponseMessage(HttpStatusCode.NotImplemented) { ReasonPhrase = $"{seen.Method} {seen.Path}" };
        }
    }
}
