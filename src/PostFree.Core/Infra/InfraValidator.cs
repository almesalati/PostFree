using System.Net;

namespace PostFree.Core.Infra;

public enum InfraSeverity { Warning, Error }

/// <summary>A problem in the inventory; <see cref="ItemId"/> is the item to open for it (null: inventory-wide).</summary>
public sealed record InfraIssue(InfraSeverity Severity, Guid? ItemId, string Message);

public static class InfraValidator
{
    /// <summary>Dangling and odd relations, duplicate IPs/MACs, undefined VLANs, rack overlaps, plain-text credentials, incomplete services and networks.</summary>
    public static IReadOnlyList<InfraIssue> Validate(InfraInventory inventory)
    {
        List<InfraIssue> issues = [];
        Dictionary<Guid, InfraItem> byId = [];
        foreach (var item in inventory.Items) byId.TryAdd(item.Id, item);

        Dictionary<string, List<InfraItem>> ips = [], macs = []; // value -> owners, in inventory order
        Dictionary<(string Location, string Rack), List<HardwareItem>> racks = [];
        HashSet<int> definedVlans = [];
        List<(HardwareItem Item, Nic Nic)> vlanNics = [];

        foreach (var item in inventory.Items)
        {
            if (item.RunsOn is { } hostId) CheckRunsOn(item, hostId);
            foreach (var link in item.Links)
                if (!byId.ContainsKey(link.Target))
                    issues.Add(new(InfraSeverity.Error, item.Id, $"{Label(item)}: {Hyphenated(link.Kind)} link points at a missing item ({link.Target})."));

            switch (item)
            {
                case HardwareItem hw:
                    CheckCredentials(hw, hw.Credentials);
                    foreach (var nic in hw.Nics)
                    {
                        if (IpKey(nic.Ip) is { } ip) Add(ips, ip, hw);
                        if (MacKey(nic.Mac) is { } mac) Add(macs, mac, hw);
                        if (nic.Vlan is not null) vlanNics.Add((hw, nic));
                    }
                    if (hw.RackUnit is not null && !string.IsNullOrWhiteSpace(hw.Rack))
                    {
                        var key = ((hw.Location ?? "").Trim().ToUpperInvariant(), hw.Rack.Trim().ToUpperInvariant());
                        if (!racks.TryGetValue(key, out var list)) racks[key] = list = [];
                        list.Add(hw);
                    }
                    break;
                case SystemItem sys:
                    CheckCredentials(sys, sys.Credentials);
                    foreach (var raw in sys.Ips)
                        if (IpKey(raw) is { } ip) Add(ips, ip, sys);
                    break;
                case ServiceItem svc:
                    if (string.IsNullOrWhiteSpace(svc.Url) && string.IsNullOrWhiteSpace(svc.Host))
                        issues.Add(new(InfraSeverity.Warning, svc.Id, $"{Label(svc)}: no URL or host, so it can't be checked or linked."));
                    // A service doesn't own its host's address: it counts as the item it runs on (two services on one VM aren't a clash).
                    if (IsIpLiteral(svc.Host) && IpKey(svc.Host) is { } hostIp)
                        Add(ips, hostIp, svc.RunsOn is { } r && byId.TryGetValue(r, out var owner) ? owner : svc);
                    break;
                case NetworkItem net:
                    if (net.Vlan is { } vlan) definedVlans.Add(vlan);
                    if (!string.IsNullOrWhiteSpace(net.Subnet) && !IPNetwork.TryParse(net.Subnet.Trim(), out _))
                        issues.Add(new(InfraSeverity.Warning, net.Id, $"{Label(net)}: subnet \"{net.Subnet}\" is not a valid CIDR (like 192.168.10.0/24)."));
                    break;
            }
        }

        foreach (var (ip, owners) in ips)
        {
            // An address shared along a RunsOn chain (a host OS and its hardware, a service and its VM) is one machine, not a clash.
            var distinct = owners.Distinct().ToList();
            var clashing = distinct.FindAll(o => !distinct.Exists(other => other != o && IsAncestor(other, o)));
            if (clashing.Count > 1)
                issues.Add(new(InfraSeverity.Error, clashing[0].Id, $"IP {ip} is used by {Names(clashing)}."));
        }
        foreach (var (mac, owners) in macs)
            if (owners.Count > 1)
                issues.Add(new(InfraSeverity.Error, owners[0].Id, $"MAC {mac} is used by {Names(owners.Distinct())}."));

        // NOTE: undefined VLANs are only reported once at least one network is documented, so a fresh inventory isn't flooded.
        // Upgrade path: a per-workspace "strict" setting that always reports them.
        if (inventory.Networks.Any())
            foreach (var (hw, nic) in vlanNics)
                if (!definedVlans.Contains(nic.Vlan!.Value))
                    issues.Add(new(InfraSeverity.Warning, hw.Id, $"{Label(hw)}: VLAN {nic.Vlan} on {NicLabel(nic)} is not defined by any network."));

        foreach (var ((location, rack), items) in racks)
        {
            if (items.Count < 2) continue;
            items.Sort((a, b) => a.RackUnit!.Value.CompareTo(b.RackUnit!.Value));
            var top = items[0]; // the item reaching highest so far
            for (var i = 1; i < items.Count; i++)
            {
                var hw = items[i];
                if (hw.RackUnit <= Top(top))
                    issues.Add(new(InfraSeverity.Error, hw.Id, $"{Label(hw)} overlaps {Label(top)} in rack {hw.Rack} (U{hw.RackUnit}-U{Top(hw)} and U{top.RackUnit}-U{Top(top)})."));
                if (Top(hw) > Top(top)) top = hw;
            }
        }
        return issues;

        void CheckRunsOn(InfraItem item, Guid hostId)
        {
            if (hostId == item.Id)
                issues.Add(new(InfraSeverity.Warning, item.Id, $"{Label(item)} runs on itself."));
            else if (!byId.TryGetValue(hostId, out var host))
                issues.Add(new(InfraSeverity.Error, item.Id, $"{Label(item)} runs on a missing item ({hostId})."));
            else if (item is ServiceItem && host is not SystemItem || item is SystemItem && host is ServiceItem or NetworkItem)
                issues.Add(new(InfraSeverity.Warning, item.Id, $"{Label(item)} runs on {Label(host)} ({host.KindName}); expected {(item is ServiceItem ? "a system" : "hardware or a system")}."));
        }

        void CheckCredentials(InfraItem item, string? credentials)
        {
            if (!string.IsNullOrWhiteSpace(credentials) && !credentials.Contains("{{", StringComparison.Ordinal))
                issues.Add(new(InfraSeverity.Warning, item.Id, $"{Label(item)}: credentials look like a plain-text secret; reference a {{{{variable}}}} instead."));
        }

        bool IsAncestor(InfraItem candidate, InfraItem of)
        {
            var current = of;
            for (var depth = 0; depth < 16 && current.RunsOn is { } up && byId.TryGetValue(up, out var next); depth++) // depth guards cycles
            {
                if (next == candidate) return true;
                current = next;
            }
            return false;
        }
    }

    static void Add(Dictionary<string, List<InfraItem>> map, string key, InfraItem item)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
        list.Add(item);
    }

    static int Top(HardwareItem hw) => hw.RackUnit!.Value + Math.Max(hw.RackHeight ?? 1, 1) - 1;

    /// <summary>Canonical form of an address ("10.0.0.5", "10.0.0.5/24" → "10.0.0.5"); unparseable text compares as typed.</summary>
    static string? IpKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.IndexOf('/') is var slash and > 0) s = s[..slash];
        return IsIpLiteral(s) && IPAddress.TryParse(s, out var ip) ? ip.ToString() : s.ToLowerInvariant();
    }

    /// <summary>A dotted-quad IPv4 or an IPv6 literal (IPAddress.TryParse alone also takes "24" as 0.0.0.24).</summary>
    static bool IsIpLiteral(string? s) =>
        s is { Length: > 0 } && (s.Contains(':') || s.Count(c => c == '.') == 3) && IPAddress.TryParse(s, out _);

    /// <summary>"00-11-22-AA-bb-cc", "0011.22aa.bbcc" → "00:11:22:aa:bb:cc".</summary>
    static string? MacKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var hex = string.Concat(raw.Where(c => c is not ('-' or ':' or '.') && !char.IsWhiteSpace(c))).ToLowerInvariant();
        return hex.Length == 12 ? string.Join(':', hex.Chunk(2).Select(p => new string(p))) : hex;
    }

    static string Label(InfraItem item) => item.Name.Length > 0 ? $"\"{item.Name}\"" : $"Unnamed {item.KindName.ToLowerInvariant()}";

    static string NicLabel(Nic nic) => nic.Name.Length > 0 ? nic.Name : "a NIC";

    static string Names(IEnumerable<InfraItem> items) => string.Join(", ", items.Select(Label));

    static string Hyphenated(RelationKind kind) => kind switch
    {
        RelationKind.DependsOn => "depends-on",
        RelationKind.RunsOn => "runs-on",
        _ => "connected-to",
    };
}
