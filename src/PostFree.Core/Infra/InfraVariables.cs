using System.Globalization;

namespace PostFree.Core.Infra;

/// <summary>Inventory values as {{variables}}: <c>infra.&lt;slug&gt;.ip</c>, <c>.url</c>, ...</summary>
public static class InfraVariables
{
    /// <summary>hardware: ip, mac, ips; systems: ip, ips; services: url, host, port; networks: subnet, gateway, vlan. Empty values are left out.</summary>
    // NOTE: only the first NIC's ip/mac (no per-NIC keys), no credentials or other secrets, no names/kinds/rack fields; when two items
    // share a slug (across categories) the first in inventory order wins. Per-NIC keys or category-qualified names are the upgrade.
    public static Dictionary<string, string> Build(InfraInventory inventory)
    {
        Dictionary<string, string> vars = new(StringComparer.Ordinal);
        HashSet<string> slugs = new(StringComparer.Ordinal);
        foreach (var item in inventory.Items)
        {
            var slug = item.Slug;
            if (slug.Length == 0 || !slugs.Add(slug)) continue;
            void Add(string field, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value)) vars[$"infra.{slug}.{field}"] = value.Trim();
            }
            static string? Join(IEnumerable<string?> values) =>
                string.Join(",", values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim()));
            static string? Num(int? n) => n?.ToString(CultureInfo.InvariantCulture);

            switch (item)
            {
                case HardwareItem h:
                    Add("ip", h.Nics.Select(n => n.Ip).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)));
                    Add("mac", h.Nics.Select(n => n.Mac).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)));
                    Add("ips", Join(h.Nics.Select(n => n.Ip)));
                    break;
                case SystemItem sys:
                    Add("ip", sys.Ips.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)));
                    Add("ips", Join(sys.Ips));
                    break;
                case ServiceItem svc:
                    Add("url", InfraServices.UrlOf(svc));
                    Add("host", svc.Host);
                    Add("port", Num(svc.Port));
                    break;
                case NetworkItem net:
                    Add("subnet", net.Subnet);
                    Add("gateway", net.Gateway);
                    Add("vlan", Num(net.Vlan));
                    break;
            }
        }
        return vars;
    }
}
