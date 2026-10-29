using PostFree.Core.Infra;

namespace PostFree.Core.Tests;

public sealed class InfraValidatorTests
{
    readonly HardwareItem _server = new()
    {
        Name = "srv1", Location = "Room", Rack = "A1", RackUnit = 1, RackHeight = 2, Credentials = "{{srv_login}}",
        Nics = [new() { Name = "eth0", Ip = "10.0.0.5", Mac = "AA:BB:CC:DD:EE:01", Vlan = 10 }],
    };
    readonly HardwareItem _switch = new()
    {
        Name = "sw1", Kind = HardwareKind.Switch, Location = "room", Rack = "a1", RackUnit = 3,
        Nics = [new() { Name = "mgmt", Ip = "10.0.0.2", Mac = "aa:bb:cc:dd:ee:02" }],
    };
    readonly SystemItem _host = new() { Name = "host1", Ips = ["10.0.0.5"] };
    readonly SystemItem _vm = new() { Name = "vm1", Kind = SystemKind.Vm, Ips = ["10.0.0.20/24"], Credentials = "{{vm_login}}" };
    readonly ServiceItem _web = new() { Name = "web", Host = "10.0.0.20", Port = 443 };
    readonly ServiceItem _api = new() { Name = "api", Url = "https://api.lan", Host = "10.0.0.20" };
    readonly NetworkItem _lan = new() { Name = "lan", Subnet = "10.0.0.0/24", Vlan = 10 };

    InfraInventory Inventory()
    {
        _host.RunsOn = _server.Id;
        _vm.RunsOn = _server.Id;
        _web.RunsOn = _vm.Id;
        _api.RunsOn = _vm.Id;
        _switch.Links = [new() { Target = _server.Id, Port = "1", TargetPort = "eth0" }];
        _web.Links = [new() { Kind = RelationKind.DependsOn, Target = _api.Id }];
        var inventory = new InfraInventory();
        inventory.Items.AddRange([_server, _switch, _host, _vm, _web, _api, _lan]);
        return inventory;
    }

    static InfraIssue Single(InfraInventory inventory) => Assert.Single(InfraValidator.Validate(inventory));

    [Fact]
    public void A_consistent_inventory_has_no_issues()
    {
        // srv1 and host1 share 10.0.0.5 (host OS on its hardware); web, api and vm1 share 10.0.0.20 (services on their VM).
        Assert.Empty(InfraValidator.Validate(Inventory()));
        Assert.Empty(InfraValidator.Validate(new InfraInventory()));
    }

    [Fact]
    public void Dangling_run_on_and_link_targets_are_errors()
    {
        var inventory = Inventory();
        _vm.RunsOn = Guid.NewGuid();
        var issues = InfraValidator.Validate(inventory);
        Assert.Contains(issues, i => i is { Severity: InfraSeverity.Error } && i.ItemId == _vm.Id && i.Message.Contains("runs on a missing item", StringComparison.Ordinal));

        inventory = Inventory();
        _switch.Links[0].Target = Guid.NewGuid();
        var issue = Single(inventory);
        Assert.Equal((InfraSeverity.Error, _switch.Id), (issue.Severity, issue.ItemId));
        Assert.Contains("\"sw1\": connected-to link points at a missing item", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Running_on_itself_or_on_the_wrong_kind_is_a_warning()
    {
        var inventory = Inventory();
        _lan.RunsOn = _lan.Id;
        Assert.Equal(new InfraIssue(InfraSeverity.Warning, _lan.Id, "\"lan\" runs on itself."), Single(inventory));
        _lan.RunsOn = null;

        inventory = Inventory();
        _web.RunsOn = _server.Id; // service on hardware: its host IP now counts for srv1, which vm1 runs on, so no clash
        var issues = InfraValidator.Validate(inventory);
        Assert.Contains(issues, i => i.Severity == InfraSeverity.Warning && i.ItemId == _web.Id && i.Message == "\"web\" runs on \"srv1\" (Server); expected a system.");

        inventory = Inventory();
        _host.RunsOn = _api.Id;
        Assert.Contains(InfraValidator.Validate(inventory), i => i.ItemId == _host.Id && i.Message.EndsWith("expected hardware or a system.", StringComparison.Ordinal));

        inventory = Inventory();
        _vm.RunsOn = _host.Id; // a VM on a system is fine
        Assert.Empty(InfraValidator.Validate(inventory));
    }

    [Fact]
    public void Duplicate_ips_across_machines_are_one_error_per_value()
    {
        var inventory = Inventory();
        _switch.Nics[0].Ip = " 10.0.0.5 ";
        var dup = new SystemItem { Name = "other", Ips = ["10.0.0.5/16"] };
        inventory.Items.Add(dup);

        var issue = Single(inventory);

        Assert.Equal(InfraSeverity.Error, issue.Severity);
        Assert.Equal("IP 10.0.0.5 is used by \"srv1\", \"sw1\", \"other\".", issue.Message); // host1 runs on srv1: not a separate machine
    }

    [Fact]
    public void A_service_host_ip_clashes_only_with_other_machines()
    {
        var inventory = Inventory();
        var stray = new ServiceItem { Name = "stray", Host = "10.0.0.2" }; // runs on nothing, uses sw1's address
        var named = new ServiceItem { Name = "named", Host = "24" }; // not an IP literal
        inventory.Items.AddRange([stray, named]);
        Assert.Equal("IP 10.0.0.2 is used by \"sw1\", \"stray\".", Single(inventory).Message);

        inventory = Inventory();
        _web.Host = "10.0.0.2"; // web runs on vm1, but sw1 owns that address
        Assert.Equal("IP 10.0.0.2 is used by \"sw1\", \"vm1\".", Single(inventory).Message);
    }

    [Fact]
    public void Duplicate_macs_compare_normalized()
    {
        var inventory = Inventory();
        _switch.Nics[0].Mac = "aa-bb-cc-dd-ee-01";
        var issue = Single(inventory);
        Assert.Equal(new InfraIssue(InfraSeverity.Error, _server.Id, "MAC aa:bb:cc:dd:ee:01 is used by \"srv1\", \"sw1\"."), issue);

        inventory = Inventory();
        _switch.Nics[0].Mac = "aabb.ccdd.ee01";
        Assert.Contains("aa:bb:cc:dd:ee:01", Single(inventory).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Undefined_vlans_are_reported_only_once_networks_are_documented()
    {
        var inventory = Inventory();
        _switch.Nics[0].Vlan = 30;
        var issue = Single(inventory);
        Assert.Equal(new InfraIssue(InfraSeverity.Warning, _switch.Id, "\"sw1\": VLAN 30 on mgmt is not defined by any network."), issue);

        inventory.Items.Remove(_lan);
        Assert.Empty(InfraValidator.Validate(inventory));
    }

    [Fact]
    public void Overlapping_rack_units_in_the_same_rack_are_errors()
    {
        var inventory = Inventory();
        _switch.RackUnit = 2; // srv1 occupies U1-U2
        var issue = Single(inventory);
        Assert.Equal((InfraSeverity.Error, _switch.Id), (issue.Severity, issue.ItemId));
        Assert.Equal("\"sw1\" overlaps \"srv1\" in rack a1 (U2-U2 and U1-U2).", issue.Message);

        inventory = Inventory();
        _switch.RackUnit = 2;
        _switch.Rack = "A2"; // another rack
        Assert.Empty(InfraValidator.Validate(inventory));

        inventory = Inventory();
        _switch.RackUnit = 2;
        _switch.Rack = "A1";
        _switch.Location = "Other room";
        Assert.Empty(InfraValidator.Validate(inventory));

        inventory = Inventory();
        var tall = new HardwareItem { Name = "ups", Location = "Room", Rack = "A1", RackUnit = 4, RackHeight = 3 };
        var inside = new HardwareItem { Name = "pdu", Location = "Room", Rack = "A1", RackUnit = 6 };
        inventory.Items.AddRange([tall, inside]);
        Assert.Equal(inside.Id, Single(inventory).ItemId);
    }

    [Fact]
    public void Plain_text_credentials_are_a_warning()
    {
        var inventory = Inventory();
        _vm.Credentials = "root:hunter2";
        Assert.Equal(new InfraIssue(InfraSeverity.Warning, _vm.Id, "\"vm1\": credentials look like a plain-text secret; reference a {{variable}} instead."), Single(inventory));

        inventory = Inventory();
        _server.Credentials = "admin / {{srv_password}}";
        _vm.Credentials = "  ";
        Assert.Empty(InfraValidator.Validate(inventory));
    }

    [Fact]
    public void A_service_without_url_or_host_is_a_warning()
    {
        var inventory = Inventory();
        _web.Host = null;
        Assert.Equal(new InfraIssue(InfraSeverity.Warning, _web.Id, "\"web\": no URL or host, so it can't be checked or linked."), Single(inventory));

        inventory = Inventory();
        _web.Host = null;
        _web.Url = "https://web.lan";
        Assert.Empty(InfraValidator.Validate(inventory));
    }

    [Theory]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.0")]
    [InlineData("lan")]
    public void A_malformed_subnet_is_a_warning(string subnet)
    {
        var inventory = Inventory();
        _lan.Subnet = subnet;
        var issue = Single(inventory);
        Assert.Equal((InfraSeverity.Warning, _lan.Id), (issue.Severity, issue.ItemId));
        Assert.Contains("is not a valid CIDR", issue.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("192.168.10.0/24")]
    [InlineData("fd00::/64")]
    [InlineData("")]
    public void A_valid_or_empty_subnet_is_fine(string subnet)
    {
        var inventory = Inventory();
        _lan.Subnet = subnet;
        Assert.Empty(InfraValidator.Validate(inventory));
    }
}
