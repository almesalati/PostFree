using PostFree.Core.Infra;

namespace PostFree.Desktop.ViewModels;

/// <summary>A rectangle in layout units (the views draw at these coordinates).</summary>
public readonly record struct LayoutRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public bool Contains(double x, double y) => x >= X && x < Right && y >= Y && y < Bottom;
    public bool Intersects(LayoutRect r) => r.X < Right && X < r.Right && r.Y < Bottom && Y < r.Bottom;
}

/// <summary>A device in a rack: units <see cref="Bottom"/> to <see cref="Top"/> (1 = the bottom unit).</summary>
public sealed record RackDevice(HardwareItem Item, int Bottom, int Height, bool Overlaps)
{
    public int Top => Bottom + Height - 1;
}

/// <summary>One rack: <see cref="Units"/> positions, unit 1 at the bottom.</summary>
public sealed record RackGroup(string Location, string Rack, int Units, IReadOnlyList<RackDevice> Devices)
{
    public string Title => Location.Length > 0 ? $"{Location} · {Rack}" : Rack;
    public bool HasOverlaps => Devices.Any(d => d.Overlaps);

    /// <summary>Row of a unit counted from the top (0 = the highest unit).</summary>
    public int RowOf(int unit) => Units - unit;

    /// <summary>The unit drawn at row <paramref name="row"/> (0 = the top), clamped to the rack.</summary>
    public int UnitAt(int row) => Math.Clamp(Units - row, 1, Units);

    /// <summary>Whether <paramref name="item"/> fits with its bottom at <paramref name="bottom"/>: inside the rack and over no other device.</summary>
    public bool Fits(HardwareItem item, int bottom)
    {
        var top = bottom + Math.Max(1, item.RackHeight ?? 1) - 1;
        return bottom >= 1 && top <= Units && Devices.All(d => d.Item.Id == item.Id || d.Top < bottom || d.Bottom > top);
    }

    /// <summary>The device's block: from its top unit's row, <see cref="RackDevice.Height"/> rows tall.</summary>
    public LayoutRect RectOf(RackDevice device, double x, double width, double unitHeight) =>
        new(x, RowOf(device.Top) * unitHeight, width, device.Height * unitHeight);
}

/// <summary>Groups racked hardware by location and rack; overlapping devices are flagged.</summary>
public static class RackLayout
{
    public const int DefaultUnits = 42;

    /// <param name="empty">Racks made in the rack builder that hold nothing yet (location, rack); listed unless a device is in them.</param>
    public static (IReadOnlyList<RackGroup> Racks, IReadOnlyList<HardwareItem> Unracked) Build(IEnumerable<HardwareItem> hardware,
        IEnumerable<(string Location, string Rack)>? empty = null)
    {
        List<RackGroup> racks = [];
        List<HardwareItem> unracked = [];
        List<HardwareItem> racked = [];
        foreach (var h in hardware)
            (h is { Rack.Length: > 0, RackUnit: >= 1 } && h.Rack.Trim().Length > 0 ? racked : unracked).Add(h);
        foreach (var g in racked.GroupBy(h => (Location: h.Location?.Trim() ?? "", Rack: h.Rack!.Trim()))
                     .OrderBy(g => g.Key.Location, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Key.Rack, StringComparer.OrdinalIgnoreCase))
        {
            var devices = g.OrderBy(h => h.RackUnit).ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
                .Select(h => new RackDevice(h, h.RackUnit!.Value, Math.Max(1, h.RackHeight ?? 1), false)).ToList();
            // NOTE: pairwise overlap check, O(n²) per rack; fine for the ~50 devices a rack holds.
            for (var i = 0; i < devices.Count; i++)
                for (var j = i + 1; j < devices.Count; j++)
                    if (devices[j].Bottom <= devices[i].Top && devices[i].Bottom <= devices[j].Top)
                    {
                        devices[i] = devices[i] with { Overlaps = true };
                        devices[j] = devices[j] with { Overlaps = true };
                    }
            racks.Add(new(g.Key.Location, g.Key.Rack, Math.Max(DefaultUnits, devices.Max(d => d.Top)), devices));
        }
        foreach (var (location, rack) in empty ?? [])
            if (!racks.Any(r => r.Location.Equals(location, StringComparison.OrdinalIgnoreCase) && r.Rack.Equals(rack, StringComparison.OrdinalIgnoreCase)))
                racks.Add(new(location, rack, DefaultUnits, []));
        unracked.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return (racks, unracked);
    }
}

/// <summary>A node of the map at <see cref="Rect"/>; <see cref="Layer"/> is its column.</summary>
public sealed record InfraMapNode(InfraItem Item, int Layer, LayoutRect Rect);

/// <summary>An edge between node indexes: RunsOn (item → host), ConnectedTo, DependsOn.</summary>
public readonly record struct MapEdge(int From, int To, RelationKind Kind);

/// <summary>
/// Deterministic layered layout: one column per layer (networks when shown, hardware, systems, services), each column centred.
/// Systems follow the order of the hardware they run on (a system on a system right after its host), services the order of their
/// system, so most RunsOn edges stay horizontal and few cross.
/// </summary>
public sealed class MapLayout
{
    public const double NodeWidth = 200, NodeHeight = 48, ColumnGap = 120, RowGap = 16;

    public static readonly MapLayout Empty = new([], [], 0, 0);

    MapLayout(IReadOnlyList<InfraMapNode> nodes, IReadOnlyList<MapEdge> edges, double width, double height) =>
        (Nodes, Edges, Width, Height) = (nodes, edges, width, height);

    public IReadOnlyList<InfraMapNode> Nodes { get; }
    public IReadOnlyList<MapEdge> Edges { get; }
    public double Width { get; }
    public double Height { get; }

    /// <summary>The last node whose box holds the point, or -1.</summary>
    // NOTE: a linear scan per pointer move, fine for hundreds of nodes; a per-column binary search on Y if maps grow to thousands.
    public int NodeAt(double x, double y)
    {
        for (var i = Nodes.Count - 1; i >= 0; i--)
            if (Nodes[i].Rect.Contains(x, y)) return i;
        return -1;
    }

    public static MapLayout Build(InfraInventory inventory, bool networks)
    {
        static IOrderedEnumerable<T> ByName<T>(IEnumerable<T> items) where T : InfraItem =>
            items.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Id);

        List<List<InfraItem>> layers = [];
        if (networks) layers.Add([.. ByName(inventory.Networks)]);
        List<InfraItem> hardware = [.. ByName(inventory.Hardware)];
        layers.Add(hardware);
        Dictionary<Guid, int> rank = [];
        for (var i = 0; i < hardware.Count; i++) rank[hardware[i].Id] = i;

        // Systems: on hardware (by its rank), then free-standing ones; each followed by the systems that run on it.
        var systems = inventory.Systems.ToList();
        var systemIds = systems.Select(s => s.Id).ToHashSet();
        var children = systems.Where(s => s.RunsOn is { } p && systemIds.Contains(p)).ToLookup(s => s.RunsOn!.Value);
        List<InfraItem> systemOrder = [];
        HashSet<Guid> placed = [];
        void Place(SystemItem s)
        {
            if (!placed.Add(s.Id)) return; // a RunsOn cycle
            systemOrder.Add(s);
            foreach (var c in ByName(children[s.Id])) Place(c);
        }
        foreach (var s in ByName(systems.Where(s => !(s.RunsOn is { } p && systemIds.Contains(p))))
                     .OrderBy(s => s.RunsOn is { } p && rank.TryGetValue(p, out var r) ? r : int.MaxValue))
            Place(s);
        foreach (var s in ByName(systems)) Place(s); // left over from cycles
        layers.Add(systemOrder);
        for (var i = 0; i < systemOrder.Count; i++) rank[systemOrder[i].Id] = i;

        layers.Add([.. ByName(inventory.Services).OrderBy(s => s.RunsOn is { } p && rank.TryGetValue(p, out var r) ? r : int.MaxValue)]);

        var rows = layers.Max(l => l.Count);
        var pitch = NodeHeight + RowGap;
        List<InfraMapNode> nodes = [];
        Dictionary<Guid, int> index = [];
        for (var layer = 0; layer < layers.Count; layer++)
        {
            var top = (rows - layers[layer].Count) * pitch / 2;
            for (var row = 0; row < layers[layer].Count; row++)
            {
                var item = layers[layer][row];
                index[item.Id] = nodes.Count;
                nodes.Add(new(item, layer, new(layer * (NodeWidth + ColumnGap), top + row * pitch, NodeWidth, NodeHeight)));
            }
        }
        List<MapEdge> edges = [];
        foreach (var (from, kind, to, _) in inventory.Relations())
            if (index.TryGetValue(from.Id, out var f) && index.TryGetValue(to, out var t) && f != t) edges.Add(new(f, t, kind));
        return new(nodes, edges, layers.Count * (NodeWidth + ColumnGap) - ColumnGap, Math.Max(0, rows * pitch - RowGap));
    }
}
