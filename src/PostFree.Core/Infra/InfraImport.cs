using PostFree.Core.Network;

namespace PostFree.Core.Infra;

/// <summary>A device found by a network scan (the app's LAN scanner maps its results to this).</summary>
public sealed record DiscoveredDevice(string Ip, string? Mac = null, string? Vendor = null, string? Hostname = null,
    HardwareKind? Kind = null, IReadOnlyList<int>? OpenPorts = null);

/// <summary>Items a merge created and the existing ones it changed; the caller saves both lists.</summary>
public sealed record InfraImportResult(IReadOnlyList<HardwareItem> Added, IReadOnlyList<HardwareItem> Updated);

public static class InfraImport
{
    public const string DiscoveredTag = "discovered";

    /// <summary>Merges scan results into the inventory's hardware: matched by MAC, then IP; unmatched devices become new items.
    /// A matched item only gets its empty fields filled (never overwritten). Nothing is saved.</summary>
    public static InfraImportResult ImportDiscoveredDevices(InfraInventory inventory, IEnumerable<DiscoveredDevice> devices)
    {
        List<HardwareItem> added = [], updated = [];
        foreach (var d in devices)
        {
            var ip = Blank(d.Ip);
            var mac = Blank(d.Mac);
            var vendor = Blank(d.Vendor);
            var item = Match(inventory, NormalizeMac(mac), ip);
            if (item is null)
            {
                item = new HardwareItem
                {
                    Name = Blank(d.Hostname) ?? (vendor is not null && ip is not null ? $"{vendor} {ip}" : ip ?? vendor ?? mac ?? "Device"),
                    Kind = d.Kind ?? Guess(d.OpenPorts),
                    Manufacturer = vendor,
                    Nics = [new Nic { Name = "eth0", Mac = mac, Ip = ip }],
                    Tags = [DiscoveredTag],
                    Notes = d.OpenPorts is { Count: > 0 } ports ? "Open ports: " + string.Join(", ", ports.Order()) : null,
                };
                inventory.Items.Add(item);
                added.Add(item);
            }
            else if (Merge(item, d, mac, ip, vendor) && !added.Contains(item) && !updated.Contains(item))
                updated.Add(item);
        }
        return new(added, updated);
    }

    static HardwareItem? Match(InfraInventory inventory, string? mac, string? ip) =>
        (mac is null ? null : inventory.Hardware.FirstOrDefault(h => h.Nics.Any(n => NormalizeMac(n.Mac) == mac)))
        ?? (ip is null ? null : inventory.Hardware.FirstOrDefault(h => h.Nics.Any(n => n.Ip?.Trim() == ip)));

    /// <summary>Fills the item's empty fields from the device; true if anything changed.</summary>
    static bool Merge(HardwareItem item, DiscoveredDevice d, string? mac, string? ip, string? vendor)
    {
        var changed = false;
        var norm = NormalizeMac(mac);
        var nic = item.Nics.FirstOrDefault(n => norm is not null && NormalizeMac(n.Mac) == norm)
            ?? item.Nics.FirstOrDefault(n => ip is not null && n.Ip?.Trim() == ip);
        if (nic is null)
        {
            item.Nics.Add(new Nic { Name = $"eth{item.Nics.Count}", Mac = mac, Ip = ip });
            changed = true;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(nic.Mac) && mac is not null) { nic.Mac = mac; changed = true; }
            if (string.IsNullOrWhiteSpace(nic.Ip) && ip is not null) { nic.Ip = ip; changed = true; }
        }
        if (string.IsNullOrWhiteSpace(item.Manufacturer) && vendor is not null) { item.Manufacturer = vendor; changed = true; }
        if (item.Kind == HardwareKind.Other && (d.Kind ?? Guess(d.OpenPorts)) is var kind and not HardwareKind.Other) { item.Kind = kind; changed = true; }
        if (!item.Tags.Contains(DiscoveredTag)) { item.Tags.Add(DiscoveredTag); changed = true; }
        return changed;
    }

    // NOTE: two port heuristics only (DNS + DHCP: router; SMB with a web UI: NAS), anything else is Other. Fingerprinting
    // (SNMP sysDescr, mDNS service types, HTTP banners) is the upgrade.
    /// <summary>A LAN scanner result as a discovered device: the scanner's kind mapped to hardware (null: guessed from the ports).</summary>
    public static DiscoveredDevice FromLan(LanDevice d) => new(d.IpAddress, d.Mac,
        d.Vendor is { Length: > 0 } vendor && vendor != OuiVendors.Randomized ? vendor : null, d.HostName, d.Kind switch
        {
            DeviceKind.Router => HardwareKind.Router,
            DeviceKind.NetworkGear => HardwareKind.Switch,
            DeviceKind.Server => HardwareKind.Server,
            DeviceKind.Nas => HardwareKind.Nas,
            DeviceKind.Computer or DeviceKind.ThisComputer => HardwareKind.Desktop,
            DeviceKind.Unknown => null,
            _ => HardwareKind.Other,
        }, d.OpenPorts);

    /// <summary>Personal and entertainment devices (phones, tablets, TVs, speakers, consoles): left out of an "infrastructure only" import.</summary>
    public static bool IsPersonal(DeviceKind kind) => kind is DeviceKind.Phone or DeviceKind.Tablet or DeviceKind.Tv or DeviceKind.Speaker or DeviceKind.GameConsole;

    static HardwareKind Guess(IReadOnlyList<int>? ports)
    {
        if (ports is null) return HardwareKind.Other;
        if (ports.Contains(53) && ports.Contains(67)) return HardwareKind.Router;
        if ((ports.Contains(445) || ports.Contains(139)) && (ports.Contains(80) || ports.Contains(443))) return HardwareKind.Nas;
        return HardwareKind.Other;
    }

    /// <summary>Upper-case hex digits only ("aa-bb-cc..." and "AABB.CC..." compare equal); null when empty.</summary>
    static string? NormalizeMac(string? mac) =>
        Blank(mac) is { } m ? m.Replace("-", "", StringComparison.Ordinal).Replace(":", "", StringComparison.Ordinal)
            .Replace(".", "", StringComparison.Ordinal).ToUpperInvariant() is { Length: > 0 } n ? n : null : null;

    static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
