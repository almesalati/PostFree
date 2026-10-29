using System.Text;
using PostFree.Core.Infra;

namespace PostFree.Core.Tests;

public sealed class InfraStoreTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-infra-" + Guid.NewGuid().ToString("N"));
    readonly InfraStore _store;

    public InfraStoreTests() => _store = new InfraStore(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    static readonly Guid SwitchId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    static readonly Guid ServerId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    static readonly Guid VmId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    static readonly Guid WebId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    static HardwareItem Switch() => new()
    {
        Id = SwitchId, Name = "Core Switch", Kind = HardwareKind.Switch, Manufacturer = "Ubiquiti", Model = "USW-24", Serial = "SN1",
        Location = "Server room", Rack = "A1", RackUnit = 10, RackHeight = 1, Ports = 24,
        Nics = [new() { Name = "mgmt", Mac = "00:11:22:33:44:55", Ip = "10.0.0.2", Speed = "1G", Vlan = 10 }],
        Credentials = "{{switch_login}}", Tags = ["core", "network"],
        Links = [new() { Kind = RelationKind.ConnectedTo, Target = ServerId, Port = "24", TargetPort = "eth0" }],
        Notes = "Line one\nLine two",
    };

    static ServiceItem Web() => new()
    {
        Id = WebId, Name = "Web", Protocol = "https", Url = "https://web.lan", Host = "10.0.0.20", Port = 443, RunsOn = VmId,
        Health = new() { Path = "/healthz", ExpectStatus = 200, TimeoutSeconds = 5 },
        Links = [new() { Kind = RelationKind.DependsOn, Target = ServerId }],
    };

    static InfraInventory Everything()
    {
        var inventory = new InfraInventory();
        inventory.Items.AddRange(
        [
            Switch(),
            new HardwareItem
            {
                Id = ServerId, Name = "Server", Kind = HardwareKind.Server, Cpu = "Xeon E-2236", RamGb = 31.5, Storage = "2x 4TB HDD, 1x 1TB NVMe",
                Location = "Server room", Rack = "A1", RackUnit = 1, RackHeight = 2,
                Nics = [new() { Name = "eth0", Mac = "aa-bb-cc-dd-ee-ff", Ip = "10.0.0.5" }, new() { Name = "eth1" }],
            },
            new SystemItem
            {
                Id = VmId, Name = "VM 1", Kind = SystemKind.Vm, Os = "Debian 13", Ips = ["10.0.0.20", "fd00::20"], Cpus = 4, RamGb = 8, DiskGb = 120.5,
                Credentials = "{{vm_login}}", RunsOn = ServerId, Tags = ["prod"], Notes = "multi\nline\n\nnotes",
            },
            Web(),
            new NetworkItem { Name = "LAN", Subnet = "10.0.0.0/24", Vlan = 10, Gateway = "10.0.0.1", Dns = "10.0.0.1", Tags = ["lan"] },
        ]);
        return inventory;
    }

    [Fact]
    public void Every_category_round_trips_through_save_and_load()
    {
        var items = Everything().Items;
        foreach (var item in items) _store.Save(item);

        var result = _store.Load();

        Assert.Empty(result.Notices);
        Assert.Equal(items.Count, result.Inventory.Items.Count);
        foreach (var item in items)
        {
            var loaded = result.Inventory.Find(item.Id);
            Assert.NotNull(loaded);
            Assert.Equal(item.GetType(), loaded.GetType());
            Assert.Equal(item.Path, loaded.Path);
            Assert.Equal(InfraStore.Serialize(item), InfraStore.Serialize(loaded));
        }
        Assert.Equal("multi\nline\n\nnotes", result.Inventory.Systems.Single().Notes);
        Assert.Equal(5, result.Inventory.Services.Single().Health!.TimeoutSeconds);
        Assert.Equal("aa-bb-cc-dd-ee-ff", Assert.IsType<HardwareItem>(result.Inventory.Find(ServerId)).Nics[0].Mac);
    }

    [Fact]
    public void On_disk_yaml_is_pinned_and_uses_lf_line_endings()
    {
        var hw = Switch();
        var svc = Web();
        hw.Notes = "Line one\r\nLine two";
        _store.Save(hw);
        _store.Save(svc);

        Assert.Equal(Path.Combine(_root, "infrastructure", "hardware", "core-switch.yaml"), hw.Path);
        Assert.Equal(Path.Combine(_root, "infrastructure", "services", "web.yaml"), svc.Path);
        Pin(hw.Path, """
            id: 11111111-1111-1111-1111-111111111111
            name: Core Switch
            kind: switch
            manufacturer: Ubiquiti
            model: USW-24
            serial: SN1
            location: Server room
            rack: A1
            rackUnit: 10
            rackHeight: 1
            ports: 24
            nics:
              - name: mgmt
                mac: 00:11:22:33:44:55
                ip: 10.0.0.2
                speed: 1G
                vlan: 10
            credentials: '{{switch_login}}'
            tags:
              - core
              - network
            links:
              - kind: connected-to
                target: 22222222-2222-2222-2222-222222222222
                port: "24"
                targetPort: eth0
            notes: |-
              Line one
              Line two

            """);
        Pin(svc.Path, """
            id: 44444444-4444-4444-4444-444444444444
            name: Web
            protocol: https
            url: https://web.lan
            host: 10.0.0.20
            port: 443
            health:
              path: /healthz
              expectStatus: 200
              timeoutSeconds: 5
            runsOn: 33333333-3333-3333-3333-333333333333
            links:
              - kind: depends-on
                target: 22222222-2222-2222-2222-222222222222

            """);

        static void Pin(string path, string expected)
        {
            var bytes = File.ReadAllBytes(path);
            Assert.DoesNotContain((byte)'\r', bytes);
            Assert.False(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble), "no BOM");
            Assert.Equal(expected.ReplaceLineEndings("\n"), Encoding.UTF8.GetString(bytes));
        }
    }

    [Fact]
    public void Saving_unchanged_item_does_not_rewrite_the_file()
    {
        var hw = Switch();
        _store.Save(hw);
        var past = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(hw.Path, past);

        Assert.Null(_store.Save(hw));

        Assert.Equal(past, File.GetLastWriteTimeUtc(hw.Path));
        hw.Model = "USW-48";
        _store.Save(hw);
        Assert.NotEqual(past, File.GetLastWriteTimeUtc(hw.Path));
    }

    [Theory]
    [InlineData("Core Switch #1", "core-switch-1")]
    [InlineData("Café Résumé", "cafe-resume")]
    [InlineData("  --Hello,  World!!--  ", "hello-world")]
    [InlineData("a/b\\c:d", "a-b-c-d")]
    [InlineData("", "item")]
    [InlineData("!!!", "item")]
    [InlineData("中文", "item")]
    public void Slugify_folds_accents_and_collapses_punctuation(string name, string slug) => Assert.Equal(slug, InfraStore.Slugify(name));

    [Fact]
    public void Slugify_truncates_long_names_without_a_trailing_dash()
    {
        var slug = InfraStore.Slugify(new string('a', 59) + " bcd" + new string('e', 40));
        Assert.Equal(new string('a', 59), slug);
        Assert.Equal(60, InfraStore.Slugify(new string('x', 100)).Length);
    }

    [Fact]
    public void Slugs_are_deduplicated_and_follow_renames()
    {
        var dir = _store.DirOf(InfraCategory.Hardware);
        var first = new HardwareItem { Name = "Server" };
        var second = new HardwareItem { Name = "server!" };
        _store.Save(first);
        _store.Save(second);
        Assert.Equal(Path.Combine(dir, "server.yaml"), first.Path);
        Assert.Equal(Path.Combine(dir, "server-2.yaml"), second.Path);
        Assert.Equal("server-2", second.Slug);

        second.Notes = "changed";
        Assert.Null(_store.Save(second)); // same name: keeps server-2
        Assert.Equal(Path.Combine(dir, "server-2.yaml"), second.Path);

        first.Name = "Web Server";
        Assert.Equal(Path.Combine(dir, "server.yaml"), _store.Save(first));
        Assert.Equal(Path.Combine(dir, "web-server.yaml"), first.Path);
        Assert.False(File.Exists(Path.Combine(dir, "server.yaml")));
        Assert.True(File.Exists(first.Path));

        InfraStore.Delete(second);
        Assert.False(File.Exists(second.Path));
        var loaded = Assert.Single(_store.Load().Inventory.Items);
        Assert.Equal(first.Id, loaded.Id);
    }

    [Fact]
    public void Strings_that_look_like_other_yaml_types_stay_strings()
    {
        var hw = new HardwareItem
        {
            Name = "null", Model = "yes", Serial = "24", Storage = "~", Cpu = "1e3", Rack = "true", Location = "0x1F",
            Nics = [new() { Name = "no", Mac = "00:11:22:33:44:55", Ip = "1.0", Speed = "2.5" }],
            Tags = ["off", "-", "#x", "a: b", "'q'", "\"d\""],
            Credentials = "{{x}}", Notes = "",
        };
        _store.Save(hw);

        var loaded = (HardwareItem)Assert.Single(_store.Load().Inventory.Items);

        Assert.Equal(InfraStore.Serialize(hw), InfraStore.Serialize(loaded));
        Assert.Equal("null", loaded.Name);
        Assert.Equal("yes", loaded.Model);
        Assert.Equal("24", loaded.Serial);
        Assert.Equal("~", loaded.Storage);
        Assert.Equal("00:11:22:33:44:55", loaded.Nics[0].Mac);
        Assert.Equal(hw.Tags, loaded.Tags);
    }

    [Fact]
    public void Load_skips_corrupt_and_duplicate_files_with_notices_and_reads_a_bom()
    {
        var hw = Switch();
        _store.Save(hw);
        var dir = _store.DirOf(InfraCategory.Hardware);
        File.Copy(hw.Path, Path.Combine(dir, "zz-copy.yaml"));
        File.WriteAllText(Path.Combine(dir, "bad.yaml"), "id: [unclosed\nname: x\n");
        File.WriteAllText(Path.Combine(dir, "empty.yaml"), "");
        var svcDir = _store.DirOf(InfraCategory.Service);
        Directory.CreateDirectory(svcDir);
        File.WriteAllBytes(Path.Combine(svcDir, "bom.yaml"), [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(InfraStore.Serialize(Web()))]);

        var result = _store.Load();

        Assert.Equal([SwitchId, WebId], result.Inventory.Items.Select(i => i.Id));
        Assert.Equal(3, result.Notices.Count);
        Assert.Contains(result.Notices, n => n.StartsWith("infrastructure/hardware/bad.yaml: ", StringComparison.Ordinal));
        Assert.Contains(result.Notices, n => n.StartsWith("infrastructure/hardware/empty.yaml: ", StringComparison.Ordinal));
        Assert.Contains(result.Notices, n => n.StartsWith("infrastructure/hardware/zz-copy.yaml: duplicate id", StringComparison.Ordinal));
    }

    [Fact]
    public void Clone_is_a_deep_copy_with_the_same_id_and_path()
    {
        var hw = Switch();
        _store.Save(hw);
        var copy = InfraStore.Clone(hw);
        copy.Nics[0].Ip = "10.9.9.9";
        Assert.Equal(hw.Id, copy.Id);
        Assert.Equal(hw.Path, copy.Path);
        Assert.Equal("10.0.0.2", hw.Nics[0].Ip);
    }

    [Fact]
    public void Yaml_export_round_trips_ids_and_fields()
    {
        var inventory = Everything();

        var yaml = InfraExport.ToYaml(inventory);
        var back = InfraExport.FromYaml(yaml);

        Assert.DoesNotContain('\r', yaml);
        Assert.StartsWith("hardware:\n  - id: 11111111-1111-1111-1111-111111111111\n", yaml, StringComparison.Ordinal);
        Assert.True(yaml.IndexOf("\nsystems:", StringComparison.Ordinal) < yaml.IndexOf("\nservices:", StringComparison.Ordinal));
        Assert.True(yaml.IndexOf("\nservices:", StringComparison.Ordinal) < yaml.IndexOf("\nnetworks:", StringComparison.Ordinal));
        Assert.Equal(inventory.Items.Select(i => i.Id), back.Items.Select(i => i.Id));
        Assert.All(back.Items, i => Assert.Equal("", i.Path));
        foreach (var item in inventory.Items) Assert.Equal(InfraStore.Serialize(item), InfraStore.Serialize(back.Find(item.Id)!));
    }

    [Fact]
    public void Yaml_export_omits_empty_sections_and_reads_partial_documents()
    {
        var inventory = new InfraInventory();
        inventory.Items.Add(new NetworkItem { Name = "LAN" });
        var yaml = InfraExport.ToYaml(inventory);

        Assert.StartsWith("networks:\n", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("hardware", yaml, StringComparison.Ordinal);
        Assert.Empty(InfraExport.FromYaml("").Items);
        var parsed = InfraExport.FromYaml("services:\n  - name: Api\n    url: https://api\n");
        Assert.Equal("https://api", Assert.IsType<ServiceItem>(Assert.Single(parsed.Items)).Url);
    }

    [Fact]
    public void Csv_export_has_the_header_and_quotes_per_rfc_4180()
    {
        var inventory = Everything();
        inventory.Find(SwitchId)!.Name = "Core, \"main\"";

        var lines = InfraExport.ToCsv(inventory).Split('\n');

        Assert.Equal("category,kind,name,id,ips,macs,location,rack,rackUnit,url,runsOn,tags,notes", lines[0]);
        Assert.Equal($"hardware,Switch,\"Core, \"\"main\"\"\",{SwitchId},10.0.0.2,00:11:22:33:44:55,Server room,A1,10,,,core;network,\"Line one", lines[1]);
        Assert.Equal("Line two\"", lines[2]);
        Assert.Equal($"hardware,Server,Server,{ServerId},10.0.0.5,aa-bb-cc-dd-ee-ff,Server room,A1,1,,,,", lines[3]);
        Assert.StartsWith($"systems,VM,VM 1,{VmId},10.0.0.20;fd00::20,,,,,,Server,prod,\"multi", lines[4]);
        Assert.Equal($"services,Service,Web,{WebId},,,,,,https://web.lan,VM 1,,", lines[8]);
        Assert.StartsWith("networks,Network,LAN,", lines[9]);
        Assert.Equal("", lines[^1]); // trailing LF
    }
}
