using YamlDotNet.Serialization;

namespace PostFree.Core.Infra;

// The infrastructure inventory: one YAML file per resource under <workspace>/infrastructure/<category>/<slug>.yaml.
// Property order (YamlMember.Order) is the on-disk key order and is pinned by a test: append new keys, never reorder.
// Secrets never go in these files: Credentials holds a {{variable}} reference resolved from an environment.

public enum InfraCategory { Hardware, System, Service, Network }

public enum HardwareKind { Server, Switch, Router, Firewall, AccessPoint, Nas, Desktop, Laptop, Ups, Other }

public enum SystemKind { Host, Hypervisor, Vm, Container }

/// <summary>RunsOn is the item's <see cref="InfraItem.RunsOn"/>; links carry the other two.</summary>
public enum RelationKind { RunsOn, ConnectedTo, DependsOn }

/// <summary>A resource of the inventory. Identity is <see cref="Id"/>; the file name (<see cref="Slug"/>) is for humans and follows the name.</summary>
public abstract class InfraItem
{
    [YamlMember(Order = 0)] public Guid Id { get; set; } = Guid.NewGuid();
    [YamlMember(Order = 1)] public string Name { get; set; } = "";
    [YamlMember(Order = 80)] public List<string> Tags { get; set; } = [];
    /// <summary>Hardware or system this runs on (a system on a host or hypervisor, a service on a system).</summary>
    [YamlMember(Order = 81)] public Guid? RunsOn { get; set; }
    [YamlMember(Order = 82)] public List<InfraLink> Links { get; set; } = [];
    [YamlMember(Order = 83)] public string? Notes { get; set; }

    [YamlIgnore] public abstract InfraCategory Category { get; }
    /// <summary>Full path of the item's file; empty until first saved.</summary>
    [YamlIgnore] public string Path { get; set; } = "";
    /// <summary>The file name without extension (<c>infra.&lt;slug&gt;.ip</c>); the slug of the name before the first save.</summary>
    [YamlIgnore] public string Slug => Path.Length > 0 ? System.IO.Path.GetFileNameWithoutExtension(Path) : InfraStore.Slugify(Name);
    /// <summary>Display name of the kind ("Access point", "VM", "Network").</summary>
    [YamlIgnore] public abstract string KindName { get; }
}

/// <summary>connected-to (with the ports at both ends) or depends-on, to another item by id.</summary>
public sealed class InfraLink
{
    [YamlMember(Order = 0)] public RelationKind Kind { get; set; } = RelationKind.ConnectedTo;
    [YamlMember(Order = 1)] public Guid Target { get; set; }
    /// <summary>Port on this item ("eth0", "ge-0/0/1", "24").</summary>
    [YamlMember(Order = 2)] public string? Port { get; set; }
    /// <summary>Port on the target.</summary>
    [YamlMember(Order = 3)] public string? TargetPort { get; set; }
}

public sealed class Nic
{
    [YamlMember(Order = 0)] public string Name { get; set; } = "";
    [YamlMember(Order = 1)] public string? Mac { get; set; }
    [YamlMember(Order = 2)] public string? Ip { get; set; }
    /// <summary>"1G", "2.5G", "10G".</summary>
    [YamlMember(Order = 3)] public string? Speed { get; set; }
    [YamlMember(Order = 4)] public int? Vlan { get; set; }
}

public sealed class HardwareItem : InfraItem
{
    [YamlMember(Order = 2)] public HardwareKind Kind { get; set; } = HardwareKind.Server;
    [YamlMember(Order = 3)] public string? Manufacturer { get; set; }
    [YamlMember(Order = 4)] public string? Model { get; set; }
    [YamlMember(Order = 5)] public string? Serial { get; set; }
    /// <summary>Room or site; the rack view groups by location and rack.</summary>
    [YamlMember(Order = 6)] public string? Location { get; set; }
    [YamlMember(Order = 7)] public string? Rack { get; set; }
    /// <summary>Lowest rack unit occupied (1 = bottom); null: not racked.</summary>
    [YamlMember(Order = 8)] public int? RackUnit { get; set; }
    /// <summary>Height in rack units.</summary>
    [YamlMember(Order = 9)] public int? RackHeight { get; set; }
    [YamlMember(Order = 10)] public string? Cpu { get; set; }
    [YamlMember(Order = 11)] public double? RamGb { get; set; }
    /// <summary>Free text: "2x 4TB HDD, 1x 1TB NVMe".</summary>
    [YamlMember(Order = 12)] public string? Storage { get; set; }
    /// <summary>Physical port count (switches, patch panels, routers).</summary>
    [YamlMember(Order = 13)] public int? Ports { get; set; }
    [YamlMember(Order = 14)] public List<Nic> Nics { get; set; } = [];
    /// <summary>A {{variable}} reference for the login (never the secret itself).</summary>
    [YamlMember(Order = 15)] public string? Credentials { get; set; }

    public override InfraCategory Category => InfraCategory.Hardware;
    public override string KindName => InfraNames.Of(Kind);
}

public sealed class SystemItem : InfraItem
{
    [YamlMember(Order = 2)] public SystemKind Kind { get; set; } = SystemKind.Host;
    [YamlMember(Order = 3)] public string? Os { get; set; }
    [YamlMember(Order = 4)] public List<string> Ips { get; set; } = [];
    [YamlMember(Order = 5)] public int? Cpus { get; set; }
    [YamlMember(Order = 6)] public double? RamGb { get; set; }
    [YamlMember(Order = 7)] public double? DiskGb { get; set; }
    [YamlMember(Order = 8)] public string? Credentials { get; set; }

    public override InfraCategory Category => InfraCategory.System;
    public override string KindName => InfraNames.Of(Kind);
}

public sealed class HealthCheck
{
    /// <summary>Appended to the service URL for HTTP checks ("/healthz").</summary>
    [YamlMember(Order = 0)] public string? Path { get; set; }
    /// <summary>Expected HTTP status; null: any 2xx/3xx.</summary>
    [YamlMember(Order = 1)] public int? ExpectStatus { get; set; }
    [YamlMember(Order = 2)] public int? TimeoutSeconds { get; set; }
}

public sealed class ServiceItem : InfraItem
{
    /// <summary>"http", "https", "tcp", "ssh", "dns"... http(s) are checked with a request, the others with a TCP connect.</summary>
    [YamlMember(Order = 2)] public string Protocol { get; set; } = "https";
    /// <summary>Full URL; when empty, the endpoint is <see cref="Host"/>:<see cref="Port"/>.</summary>
    [YamlMember(Order = 3)] public string? Url { get; set; }
    [YamlMember(Order = 4)] public string? Host { get; set; }
    [YamlMember(Order = 5)] public int? Port { get; set; }
    /// <summary>Null: no health check.</summary>
    [YamlMember(Order = 6)] public HealthCheck? Health { get; set; }

    public override InfraCategory Category => InfraCategory.Service;
    public override string KindName => "Service";
}

public sealed class NetworkItem : InfraItem
{
    /// <summary>CIDR: "192.168.10.0/24".</summary>
    [YamlMember(Order = 2)] public string? Subnet { get; set; }
    [YamlMember(Order = 3)] public int? Vlan { get; set; }
    [YamlMember(Order = 4)] public string? Gateway { get; set; }
    [YamlMember(Order = 5)] public string? Dns { get; set; }

    public override InfraCategory Category => InfraCategory.Network;
    public override string KindName => "Network";
}

/// <summary>The loaded inventory: every item, any category.</summary>
public sealed class InfraInventory
{
    public List<InfraItem> Items { get; } = [];

    public InfraItem? Find(Guid id) => Items.Find(i => i.Id == id);
    public IEnumerable<HardwareItem> Hardware => Items.OfType<HardwareItem>();
    public IEnumerable<SystemItem> Systems => Items.OfType<SystemItem>();
    public IEnumerable<ServiceItem> Services => Items.OfType<ServiceItem>();
    public IEnumerable<NetworkItem> Networks => Items.OfType<NetworkItem>();

    /// <summary>Every relation: each item's RunsOn, then its links.</summary>
    public IEnumerable<(InfraItem From, RelationKind Kind, Guid To, string? Port)> Relations()
    {
        foreach (var item in Items)
        {
            if (item.RunsOn is { } host) yield return (item, RelationKind.RunsOn, host, null);
            foreach (var link in item.Links) yield return (item, link.Kind, link.Target, link.Port);
        }
    }
}

public static class InfraNames
{
    public static string Of(HardwareKind kind) => kind switch
    {
        HardwareKind.AccessPoint => "Access point",
        HardwareKind.Nas => "NAS",
        HardwareKind.Ups => "UPS",
        _ => kind.ToString(),
    };

    public static string Of(SystemKind kind) => kind switch
    {
        SystemKind.Vm => "VM",
        SystemKind.Host => "OS host",
        _ => kind.ToString(),
    };

    public static string Of(InfraCategory category) => category switch
    {
        InfraCategory.Hardware => "Hardware",
        InfraCategory.System => "Systems",
        InfraCategory.Service => "Services",
        _ => "Networks",
    };

    /// <summary>Directory under infrastructure/ for the category.</summary>
    public static string Dir(InfraCategory category) => category switch
    {
        InfraCategory.Hardware => "hardware",
        InfraCategory.System => "systems",
        InfraCategory.Service => "services",
        _ => "networks",
    };
}
