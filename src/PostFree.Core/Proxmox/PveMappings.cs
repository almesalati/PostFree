namespace PostFree.Core.Proxmox;

/// <summary>
/// A cluster resource mapping (Proxmox 8): a name for a USB or PCI device, with the device on each node ("node=pve1,id=0781:5583",
/// "node=pve1,path=0000:01:00.0,id=10de:1b80,iommugroup=12"). A guest using it (<c>mapping=name</c>) can move between those nodes.
/// </summary>
public sealed record PveMapping(string Kind, string Id, string? Description, IReadOnlyList<string> Map)
{
    /// <summary>The nodes it has a device on.</summary>
    public IReadOnlyList<string> Nodes => [.. Map.Select(m => PveOptions.Get(m, "node")).Where(n => n is not null).Select(n => n!)];

    /// <summary>The device on <paramref name="node"/> ("0781:5583", "0000:01:00.0"), or null.</summary>
    public string? DeviceOn(string node) => Map.FirstOrDefault(m => PveOptions.Get(m, "node") == node) is { } m ? PveOptions.Get(m, Kind == "pci" ? "path" : "id") ?? PveOptions.Get(m, "path") : null;
}

public sealed partial class PveClient
{
    /// <summary>The cluster's mappings of a kind ("usb" or "pci").</summary>
    public async Task<PveMapping[]> MappingsAsync(string kind, CancellationToken ct)
    {
        var data = await GetAsync($"cluster/mapping/{kind}", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(e => new PveMapping(kind, Str(e, "id") ?? "", Str(e, "description"), [.. Strings(e, "map")]))
            .Where(m => m.Id.Length > 0).OrderBy(m => m.Id, StringComparer.Ordinal)];
    }

    /// <summary>Adds or (<paramref name="create"/> false) changes a mapping; <paramref name="map"/> holds one entry per node.</summary>
    public async Task SaveMappingAsync(string kind, string id, string? description, IReadOnlyList<string> map, bool create, CancellationToken ct)
    {
        List<KeyValuePair<string, string>> form = [.. map.Select(m => P("map", m)), P("description", description ?? "")];
        if (create) await CallAsync(HttpMethod.Post, $"cluster/mapping/{kind}", [P("id", id), .. form], ct).ConfigureAwait(false);
        else await CallAsync(HttpMethod.Put, $"cluster/mapping/{kind}/{E(id)}", form, ct).ConfigureAwait(false);
    }

    public async Task DeleteMappingAsync(string kind, string id, CancellationToken ct) =>
        await CallAsync(HttpMethod.Delete, $"cluster/mapping/{kind}/{E(id)}", null, ct).ConfigureAwait(false);

    /// <summary>A mapping entry for a node's device: USB by vendor:product, PCI by path with its id and IOMMU group (Proxmox checks them).</summary>
    public static string MappingEntry(string node, PveUsbDevice usb) => $"node={node},id={usb.Id}";

    public static string MappingEntry(string node, PvePciDevice pci) =>
        $"node={node},path={pci.Id}{(pci.VendorDevice is { Length: > 0 } id ? $",id={id}" : "")}{(pci.IommuGroup is >= 0 ? $",iommugroup={pci.IommuGroup}" : "")}";
}
