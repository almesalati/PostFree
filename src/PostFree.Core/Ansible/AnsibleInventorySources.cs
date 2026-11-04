using System.Text;
using PostFree.Core.Infra;

namespace PostFree.Core.Ansible;

/// <summary>A host a source offers for an inventory: its inventory name, the groups it belongs in, and its vars (ansible_host…).</summary>
public sealed record AnsibleSourceHost(string Name, IReadOnlyList<string> Groups, IReadOnlyList<(string Key, string Value)> Vars, string? Description = null);

/// <summary>
/// Somewhere hosts come from for an inventory ("Import hosts" in the inventory editor). The workspace's infrastructure inventory is one;
/// the saved SSH hosts will be another (same interface: a name and a snapshot of hosts).
/// </summary>
public interface IAnsibleInventorySource
{
    string Name { get; }
    /// <summary>The hosts it has now (a snapshot; called off the UI thread).</summary>
    IReadOnlyList<AnsibleSourceHost> Hosts();
}

/// <summary>Hosts from the infrastructure inventory: systems and hardware with an IP, grouped by kind and by tag.</summary>
public sealed class InfraInventorySource(InfraInventory inventory) : IAnsibleInventorySource
{
    public string Name => "Infrastructure inventory";

    public IReadOnlyList<AnsibleSourceHost> Hosts()
    {
        List<AnsibleSourceHost> hosts = [];
        foreach (var item in inventory.Items)
        {
            var (ip, kind) = item switch
            {
                SystemItem s => (s.Ips.FirstOrDefault(), s.Kind switch { SystemKind.Vm => "vms", SystemKind.Container => "containers", SystemKind.Hypervisor => "hypervisors", _ => "linux_hosts" }),
                HardwareItem h => (h.Nics.Select(n => n.Ip).FirstOrDefault(i => !string.IsNullOrWhiteSpace(i)), h.Kind switch
                {
                    HardwareKind.Switch => "switches",
                    HardwareKind.AccessPoint => "access_points",
                    HardwareKind.Nas => "nas",
                    HardwareKind.Ups => "ups",
                    HardwareKind.Other => "hardware",
                    _ => GroupName(h.Kind.ToString()) + "s",
                }),
                _ => (null, null),
            };
            if (string.IsNullOrWhiteSpace(ip) || kind is null) continue;
            List<string> groups = [kind, .. item.Tags.Select(GroupName).Where(g => g.Length > 0)];
            List<(string, string)> vars = [("ansible_host", ip.Trim())];
            if (item is SystemItem { Os: { Length: > 0 } os } && os.Contains("windows", StringComparison.OrdinalIgnoreCase)) vars.Add(("ansible_connection", "winrm"));
            hosts.Add(new(HostName(item.Name), [.. groups.Distinct()], vars, $"{item.KindName} · {ip}"));
        }
        return hosts;
    }

    /// <summary>A host name Ansible takes: lower case, letters, digits, '.', '_' and '-'.</summary>
    public static string HostName(string name) => Clean(name, '-');

    /// <summary>A group name Ansible takes without a warning: letters, digits and '_', not starting with a digit.</summary>
    public static string GroupName(string name)
    {
        var g = Clean(name, '_').Replace('-', '_').Replace('.', '_');
        return g.Length > 0 && char.IsDigit(g[0]) ? "g_" + g : g;
    }

    static string Clean(string name, char sep)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name.Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : sep);
        return sb.ToString().Trim(sep);
    }
}

public static class AnsibleInventoryMerge
{
    /// <summary>
    /// Adds <paramref name="hosts"/> to the inventory: each into its groups (made under <c>all</c> when missing) or, with
    /// <paramref name="into"/>, into that group only. A host already in a group stays as it is; its vars fill only keys it doesn't
    /// have. Returns how many host entries were added.
    /// </summary>
    public static int Merge(AnsibleInventory inv, IEnumerable<AnsibleSourceHost> hosts, AnsibleGroup? into = null)
    {
        var added = 0;
        foreach (var h in hosts)
        {
            IEnumerable<AnsibleGroup> targets = into is not null ? [into] : h.Groups.Count == 0 ? [inv.All] : h.Groups.Select(g => Group(inv, g));
            var first = true;
            foreach (var g in targets)
            {
                var entry = g.Hosts.Find(x => x.Name == h.Name);
                if (entry is null)
                {
                    g.Hosts.Add(entry = new AnsibleHost(h.Name));
                    added++;
                }
                if (first)
                    foreach (var (k, v) in h.Vars)
                        if (!entry.Vars.Children.Keys.Any(key => AnsibleYaml.Scalar(key) == k)) entry.Vars.Add(new YamlDotNet.RepresentationModel.YamlScalarNode(k), AnsibleYaml.Str(v));
                first = false;
            }
        }
        return added;
    }

    static AnsibleGroup Group(AnsibleInventory inv, string name)
    {
        if (inv.AllGroups().FirstOrDefault(g => g.Name == name) is { } found) return found;
        var g = new AnsibleGroup(name);
        inv.All.Children.Add(g);
        return g;
    }
}
