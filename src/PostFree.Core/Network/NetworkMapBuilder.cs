using System.Globalization;
using System.Text;

namespace PostFree.Core.Network;

/// <summary>Builds the graph the "Devices &amp; map" view draws: Internet ← traceroute hops ← routers → segments → devices.</summary>
public static class NetworkMapBuilder
{
    public const string InternetId = "internet";

    sealed record Segment(string Id, string Label, int? VlanId, List<(uint Net, int Prefix)> Subnets, List<string> Interfaces, string? Detail)
    {
        public bool Contains(uint ip)
        {
            foreach (var (net, prefix) in Subnets) if ((ip & LanUtil.Mask(prefix)) == net) return true;
            return false;
        }
    }

    /// <summary>The map of <paramref name="snapshot"/>'s network with <paramref name="devices"/> on it. Ids are stable across
    /// rescans ("router:&lt;ip&gt;", "seg:&lt;cidr&gt;", "vlan:&lt;id&gt;", "hop:&lt;ip&gt;", "dev:&lt;mac&gt;" or "dev:&lt;ip&gt;")
    /// so the view can keep node positions.</summary>
    public static NetworkMap Build(NetworkSnapshot snapshot, IReadOnlyList<LanDevice> devices, IReadOnlyList<TraceHop>? hops = null, IReadOnlyList<VlanInfo>? vlans = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(devices);
        var segments = vlans is { Count: > 0 } ? FromVlans(vlans) : FromSnapshot(snapshot);

        // Routers: the default gateway first, then every adapter gateway and gateway device.
        List<string> gateways = [];
        void AddGateway(string? ip)
        {
            if (ip is not null && LanUtil.TryParseIp(ip, out _) && !gateways.Contains(ip)) gateways.Add(ip);
        }
        AddGateway(snapshot.DefaultGateway);
        foreach (var a in snapshot.Adapters) if (a.IsUp) foreach (var g in a.Gateways) AddGateway(g);
        foreach (var d in devices) if (d.IsGateway) AddGateway(d.IpAddress);

        List<MapNode> nodes = [new(InternetId, "Internet", MapNodeKind.Internet, DeviceKind.Unknown, null, null)];
        List<MapEdge> edges = [];
        Dictionary<string, (string Id, Segment? Segment)> routers = [];
        HashSet<string> used = [InternetId];

        // Traceroute hops beyond the local networks and gateways, in TTL order.
        List<MapNode> hopNodes = [];
        foreach (var h in (hops ?? []).Where(h => !h.TimedOut && h.Address is not null).OrderBy(h => h.Ttl))
        {
            var local = LanUtil.TryParseIp(h.Address!, out var v) && segments.Any(s => s.Contains(v));
            var id = "hop:" + h.Address;
            if (local || gateways.Contains(h.Address!) || !used.Add(id)) continue;
            hopNodes.Add(new(id, ShortName(h.HostName) ?? h.Address!, MapNodeKind.Hop, DeviceKind.Unknown, HopDetail(h), null, h.Address, h.RttMs));
        }

        List<MapNode> routerNodes = [];
        foreach (var gw in gateways)
        {
            var device = devices.FirstOrDefault(d => d.IpAddress == gw);
            var segment = LanUtil.TryParseIp(gw, out var v) ? segments.FirstOrDefault(s => s.Contains(v)) : null;
            var id = "router:" + gw;
            used.Add(id);
            routers[gw] = (id, segment);
            var label = ShortName(device?.HostName) ?? (device?.Vendor is { } vendor && vendor != OuiVendors.Randomized ? vendor + " router" : "Router");
            routerNodes.Add(new(id, label, MapNodeKind.Router, DeviceKind.Router, device is null ? $"Gateway {gw}" : Detail(device), segment?.Id, gw, device?.RttMs));
        }

        // Internet ← hops ← default router; other routers straight to the Internet.
        var chainStart = routerNodes.Count > 0 ? routerNodes[0].Id : null;
        var previous = chainStart;
        foreach (var hop in hopNodes)
        {
            if (previous is not null) edges.Add(new(previous, hop.Id, null));
            previous = hop.Id;
        }
        if (previous is not null) edges.Add(new(previous, InternetId, null));
        foreach (var r in routerNodes.Skip(1)) edges.Add(new(r.Id, InternetId, null));

        // Devices, each on a segment (made up from its adapter when no known segment holds it).
        List<MapNode> deviceNodes = [];
        List<MapEdge> deviceEdges = [];
        HashSet<string> populated = [];
        foreach (var d in devices.OrderBy(d => LanUtil.TryParseIp(d.IpAddress, out var v) ? v : uint.MaxValue))
        {
            if (d.IsGateway && routers.ContainsKey(d.IpAddress)) continue; // drawn as its router node
            var segment = SegmentOf(segments, d);
            if (segment is null && string.IsNullOrEmpty(d.Interface) && LanUtil.TryParseIp(d.IpAddress, out var routedIp))
            {
                // Not on any local subnet: reached through the router (another VLAN or site). NOTE: grouped by /24, the usual size;
                // the real prefix isn't visible from here. Upgrade: the subnet of a matching inventory network.
                var net = routedIp & 0xFFFFFF00;
                var cidr = $"{LanUtil.Format(net)}/24";
                segment = segments.FirstOrDefault(s => s.Id == "seg:routed:" + cidr);
                if (segment is null) segments.Add(segment = new Segment("seg:routed:" + cidr, $"{cidr} · routed", null, [(net, 24)], [], "Reached through the router"));
            }
            if (segment is null)
            {
                var name = string.IsNullOrEmpty(d.Interface) ? "Other" : d.Interface;
                segment = new Segment("seg:" + name, name, null, [], [d.Interface], null);
                segments.Add(segment);
            }
            populated.Add(segment.Id);
            var id = d.Mac is { Length: > 0 } mac && used.Add("dev:" + mac) ? "dev:" + mac : "dev:" + d.IpAddress;
            used.Add(id);
            deviceNodes.Add(new(id, Label(d), d.IsSelf ? MapNodeKind.ThisComputer : MapNodeKind.Device, d.IsSelf ? DeviceKind.ThisComputer : d.Kind, Detail(d), segment.Id, d.IpAddress, d.RttMs));
            deviceEdges.Add(new(segment.Id, id, null));
        }

        // Segments with something on them, each under the routers inside it.
        List<MapNode> segmentNodes = [];
        foreach (var s in segments)
        {
            var routersIn = routers.Values.Where(r => r.Segment?.Id == s.Id).ToList();
            if (routersIn.Count == 0 && !populated.Contains(s.Id)) continue;
            segmentNodes.Add(new(s.Id, s.Label, MapNodeKind.Segment, DeviceKind.Unknown, s.Detail, s.Id));
            if (s.Id.StartsWith("seg:routed:", StringComparison.Ordinal) && routers.Count > 0) routersIn = [routers.Values.First()]; // the default router
            var edgeLabel = s.VlanId is int vlan ? $"VLAN {vlan}" : s.Interfaces.Count > 0 ? string.Join(", ", s.Interfaces) : null;
            foreach (var r in routersIn) edges.Add(new(r.Id, s.Id, edgeLabel));
        }
        // NOTE: a segment with no router in it (host-only VM network, isolated VLAN) hangs off nothing above; its devices
        // still link to it. Upgrade path: link it to ThisComputer when this machine bridges it.

        nodes.AddRange(hopNodes);
        nodes.AddRange(routerNodes);
        nodes.AddRange(segmentNodes);
        nodes.AddRange(deviceNodes);
        edges.AddRange(deviceEdges);
        return new NetworkMap(nodes, edges);
    }

    static List<Segment> FromVlans(IReadOnlyList<VlanInfo> vlans)
    {
        List<Segment> list = [];
        foreach (var v in vlans)
        {
            var subnets = ParseSubnets(v.Subnets);
            var id = v.VlanId is int n ? "vlan:" + n.ToString(CultureInfo.InvariantCulture) : "seg:" + (v.Subnets.FirstOrDefault() ?? v.Name);
            if (list.Any(s => s.Id == id)) continue;
            var label = v.VlanId is int vid
                ? (string.IsNullOrWhiteSpace(v.Name) || v.Name == $"VLAN {vid}" ? $"VLAN {vid}" : $"VLAN {vid} · {v.Name}")
                : v.Subnets.FirstOrDefault() ?? v.Name;
            var detail = Lines(v.Subnets.Count > 0 ? "Subnets " + string.Join(", ", v.Subnets) : null,
                v.Interfaces.Count > 0 ? "Interfaces " + string.Join(", ", v.Interfaces) : null, "Found by " + v.Source);
            list.Add(new Segment(id, label, v.VlanId, subnets, [.. v.Interfaces], detail));
        }
        return list;
    }

    static List<Segment> FromSnapshot(NetworkSnapshot snapshot)
    {
        List<Segment> list = [];
        foreach (var a in snapshot.Adapters)
        {
            if (!a.IsUp || a.Kind == AdapterKind.Loopback) continue;
            foreach (var addr in a.Addresses)
            {
                if (addr.IsIPv6 || addr.PrefixLength is < 1 or > 32 || !LanUtil.TryParseIp(addr.Address, out var ip) || (ip >> 24) == 127) continue;
                var net = ip & LanUtil.Mask(addr.PrefixLength);
                var cidr = $"{LanUtil.Format(net)}/{addr.PrefixLength.ToString(CultureInfo.InvariantCulture)}";
                var existing = list.FirstOrDefault(s => s.Id == "seg:" + cidr);
                if (existing is not null)
                {
                    if (!existing.Interfaces.Contains(a.Name)) existing.Interfaces.Add(a.Name);
                    continue;
                }
                list.Add(new Segment("seg:" + cidr, cidr, a.VlanId, [(net, addr.PrefixLength)], [a.Name],
                    Lines("Subnet " + cidr, "Adapter " + a.Name, a.WifiSsid is { } ssid ? "Wi-Fi " + ssid : null, a.VlanId is int vlan ? $"VLAN {vlan}" : null)));
            }
        }
        return list;
    }

    static List<(uint, int)> ParseSubnets(IReadOnlyList<string> cidrs)
    {
        List<(uint, int)> list = [];
        foreach (var c in cidrs)
        {
            var slash = c.IndexOf('/');
            if (slash > 0 && LanUtil.TryParseIp(c.AsSpan(0, slash), out var ip)
                && int.TryParse(c.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var prefix) && prefix <= 32)
                list.Add((ip & LanUtil.Mask(prefix), prefix));
        }
        return list;
    }

    static Segment? SegmentOf(List<Segment> segments, LanDevice d)
    {
        if (LanUtil.TryParseIp(d.IpAddress, out var ip))
            foreach (var s in segments) if (s.Contains(ip)) return s;
        if (d.VlanId is int vlan)
            foreach (var s in segments) if (s.VlanId == vlan) return s;
        if (!string.IsNullOrEmpty(d.Interface))
            foreach (var s in segments) if (s.Interfaces.Contains(d.Interface)) return s;
        return null;
    }

    /// <summary>The host name's first label, else the vendor, else the IP (the node's address is drawn under it).</summary>
    static string Label(LanDevice d) =>
        ShortName(d.HostName) ?? (d.Vendor is { Length: > 0 } vendor && vendor != OuiVendors.Randomized ? vendor : d.IpAddress);

    static string? ShortName(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return null;
        host = host.Trim();
        if (LanUtil.TryParseIp(host, out _)) return host;
        var dot = host.IndexOf('.');
        return dot > 0 ? host[..dot] : host;
    }

    static string Detail(LanDevice d) => Lines(
        d.HostName,
        "IP " + d.IpAddress,
        d.Mac is null ? null : "MAC " + d.Mac,
        d.Vendor is null ? null : "Vendor " + d.Vendor,
        "Kind " + d.Kind,
        d.OpenPorts.Count > 0 ? "Open ports " + string.Join(", ", d.OpenPorts) : null,
        d.Services.Count > 0 ? "Services " + string.Join(", ", d.Services) : null,
        d.RttMs is double rtt ? $"RTT {rtt.ToString("0.#", CultureInfo.InvariantCulture)} ms" : null,
        string.IsNullOrEmpty(d.Interface) ? null : "Adapter " + d.Interface);

    static string HopDetail(TraceHop h) => Lines(
        $"Hop {h.Ttl.ToString(CultureInfo.InvariantCulture)}",
        h.Address,
        h.HostName,
        h.RttMs is double rtt ? $"RTT {rtt.ToString("0.#", CultureInfo.InvariantCulture)} ms" : null);

    static string Lines(params string?[] lines)
    {
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            if (string.IsNullOrEmpty(line)) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(line);
        }
        return sb.ToString();
    }
}
