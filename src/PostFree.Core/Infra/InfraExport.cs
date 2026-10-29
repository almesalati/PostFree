using System.Globalization;
using System.Text;
using YamlDotNet.Serialization;

namespace PostFree.Core.Infra;

/// <summary>Whole-inventory exchange: one YAML document (hardware, systems, services, networks) and a CSV listing.</summary>
public static class InfraExport
{
    /// <summary>One document with the lists <c>hardware</c>, <c>systems</c>, <c>services</c>, <c>networks</c> (empty ones omitted); items as in their files.</summary>
    public static string ToYaml(InfraInventory inventory) => InfraStore.SerializeValue(new Document
    {
        Hardware = [.. inventory.Hardware],
        Systems = [.. inventory.Systems],
        Services = [.. inventory.Services],
        Networks = [.. inventory.Networks],
    });

    /// <summary>Parses a document written by <see cref="ToYaml"/>; items keep their ids and have no Path. Throws YamlException on bad input.</summary>
    public static InfraInventory FromYaml(string yaml)
    {
        var inventory = new InfraInventory();
        if (InfraStore.DeserializeValue<Document>(yaml) is { } doc)
            inventory.Items.AddRange([.. doc.Hardware, .. doc.Systems, .. doc.Services, .. doc.Networks]);
        return inventory;
    }

    const string CsvHeader = "category,kind,name,id,ips,macs,location,rack,rackUnit,url,runsOn,tags,notes";

    /// <summary>One row per item (RFC 4180, LF): multi-values joined with ';', runsOn as the target's name.</summary>
    public static string ToCsv(InfraInventory inventory)
    {
        Dictionary<Guid, string> names = [];
        foreach (var item in inventory.Items) names.TryAdd(item.Id, item.Name);
        var sb = new StringBuilder(CsvHeader).Append('\n');
        foreach (var item in inventory.Items)
        {
            var hw = item as HardwareItem;
            IEnumerable<string?> ips = item switch
            {
                HardwareItem h => h.Nics.Select(n => n.Ip),
                SystemItem s => s.Ips,
                NetworkItem net => [net.Subnet],
                _ => [],
            };
            var url = item is ServiceItem svc
                ? svc.Url is { Length: > 0 } ? svc.Url : svc.Port is { } port ? $"{svc.Host}:{port.ToString(CultureInfo.InvariantCulture)}" : svc.Host
                : null;
            string? runsOn = item.RunsOn is { } id ? names.TryGetValue(id, out var name) && name.Length > 0 ? name : id.ToString() : null;
            string?[] row =
            [
                InfraNames.Dir(item.Category), item.KindName, item.Name, item.Id.ToString(), Join(ips), Join(hw?.Nics.Select(n => n.Mac)),
                hw?.Location, hw?.Rack, hw?.RackUnit?.ToString(CultureInfo.InvariantCulture), url, runsOn, Join(item.Tags), item.Notes,
            ];
            for (var i = 0; i < row.Length; i++)
            {
                if (i > 0) sb.Append(',');
                Field(sb, row[i]);
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    static string Join(IEnumerable<string?>? values) => values is null ? "" : string.Join(';', values.Where(v => !string.IsNullOrEmpty(v)));

    static void Field(StringBuilder sb, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        value = value.ReplaceLineEndings("\n");
        if (value.AsSpan().IndexOfAny(",\"\n") < 0) sb.Append(value);
        else sb.Append('"').Append(value.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
    }

    /// <summary>The export document; key order is part of the format.</summary>
    sealed class Document
    {
        [YamlMember(Order = 0)] public List<HardwareItem> Hardware { get; set; } = [];
        [YamlMember(Order = 1)] public List<SystemItem> Systems { get; set; } = [];
        [YamlMember(Order = 2)] public List<ServiceItem> Services { get; set; } = [];
        [YamlMember(Order = 3)] public List<NetworkItem> Networks { get; set; } = [];
    }
}
