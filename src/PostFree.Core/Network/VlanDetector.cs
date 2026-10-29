using System.Net;
using System.Net.Sockets;

namespace PostFree.Core.Network;

/// <summary>
/// Groups the adapters into VLANs (tagged) and untagged segments (by IPv4 subnet) and counts the devices in each. A tag the
/// computer can't see (Wi-Fi: the access point tags and untags; an access switch port) comes from <c>known</c>: subnets with a
/// VLAN id recorded elsewhere, such as the infrastructure inventory's networks.
/// </summary>
public static class VlanDetector
{
    public const string InventorySource = "infrastructure inventory";

    public static Task<IReadOnlyList<VlanInfo>> DetectAsync(NetworkSnapshot snapshot, IReadOnlyList<LanDevice>? devices = null,
        IReadOnlyList<(string Subnet, int Vlan)>? known = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Detect(snapshot, devices ?? [], known ?? []));
    }

    sealed record Segment(int? VlanId, string Prefix, string Source, int Order)
    {
        public List<string> Interfaces { get; } = [];
        public List<IPNetwork> Subnets { get; } = [];
    }

    internal static IReadOnlyList<VlanInfo> Detect(NetworkSnapshot snapshot, IReadOnlyList<LanDevice> devices, IReadOnlyList<(string Subnet, int Vlan)> known)
    {
        var knownNets = known
            .Select(k => (Net: IPNetwork.TryParse(k.Subnet.Trim(), out var n) ? n : (IPNetwork?)null, k.Vlan))
            .Where(k => k.Net is not null && k.Vlan is >= 1 and <= 4094)
            .ToList();
        var segments = new Dictionary<string, Segment>(StringComparer.Ordinal);
        foreach (var a in snapshot.Adapters)
        {
            if (!a.IsUp || a.Kind == AdapterKind.Loopback) continue;
            var subnets = a.Addresses
                .Where(x => !x.IsIPv6 && NetworkUtil.IsUsable(x) && IPAddress.TryParse(x.Address, out _))
                .Select(x => NetworkUtil.Subnet(IPAddress.Parse(x.Address), x.PrefixLength))
                .Distinct()
                .ToList();
            if (a.VlanId is null && subnets.Count == 0) continue;

            string key;
            Segment segment;
            var recorded = a.VlanId is null ? knownNets.FirstOrDefault(k => subnets.Contains(k.Net!.Value)) : default;
            if ((a.VlanId ?? (recorded.Net is null ? null : recorded.Vlan)) is { } id)
            {
                key = $"vlan:{id}";
                var source = a.VlanId is null ? InventorySource
                    : NetworkInfo.VlanFromName(a.Name) is not null || a.Name.StartsWith("vlan", StringComparison.OrdinalIgnoreCase) ? "802.1Q interface" : "adapter setting";
                segment = segments.TryGetValue(key, out var s) ? s : segments[key] = new Segment(id, $"VLAN {id}", source, 0);
            }
            else
            {
                // Virtual, bridge and VPN adapters are their own segments; physical ones on the same subnet share one.
                var (prefix, order) = a.Kind switch
                {
                    AdapterKind.Vpn => ("VPN", 2),
                    AdapterKind.Bridge => ("Bridge", 3),
                    AdapterKind.Virtual => ("Virtual", 3),
                    _ => ("Untagged", 1),
                };
                key = order == 1 ? $"net:{subnets[0]}" : $"{prefix}:{a.Id}";
                segment = segments.TryGetValue(key, out var s) ? s : segments[key] = new Segment(null, prefix, "subnet", order);
            }
            if (!segment.Interfaces.Contains(a.Name)) segment.Interfaces.Add(a.Name);
            foreach (var n in subnets) if (!segment.Subnets.Contains(n)) segment.Subnets.Add(n);
        }

        var parsed = devices
            .Select(d => (Device: d, Ip: IPAddress.TryParse(d.IpAddress, out var ip) ? ip : null))
            .Where(x => x.Ip is { AddressFamily: AddressFamily.InterNetwork })
            .ToList();

        return [.. segments.Values
            .OrderBy(s => s.Order).ThenBy(s => s.VlanId ?? 0).ThenBy(s => s.Subnets.Count == 0 ? "" : s.Subnets[0].ToString(), StringComparer.Ordinal)
            .Select(s =>
            {
                var count = parsed
                    .Where(x => s.VlanId is { } v ? x.Device.VlanId == v || (x.Device.VlanId is null && s.Subnets.Any(n => n.Contains(x.Ip!))) : s.Subnets.Any(n => n.Contains(x.Ip!)))
                    .Select(x => x.Device.IpAddress)
                    .Distinct()
                    .Count();
                var subnets = s.Subnets.Select(n => n.ToString()).ToList();
                var name = subnets.Count == 0 ? s.Prefix : $"{s.Prefix} · {string.Join(", ", subnets)}";
                return new VlanInfo(s.VlanId, name, s.Interfaces, subnets, count, s.Source);
            })];
    }
}
