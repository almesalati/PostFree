using System.Globalization;
using System.Text;
using System.Text.Json;
using PostFree.Core.Infra;
using PostFree.Core.Ssh;
using YamlDotNet.RepresentationModel;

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

/// <summary>
/// Hosts from the Remote hosts pane (saved SSH hosts): one entry per host with SSH, in a group per folder (every level), label and
/// environment, with <c>ansible_host</c>, <c>ansible_port</c>, <c>ansible_user</c>, <c>ansible_ssh_private_key_file</c> and, behind
/// jump hosts, <c>ansible_ssh_common_args='-o ProxyJump=…'</c>. <paramref name="resolve"/> fills <c>{{variables}}</c>;
/// <paramref name="root"/> (the workspace folder) makes relative key paths absolute.
/// </summary>
// NOTE: passwords are never written into an inventory. Hosts that sign in with a password need key auth for Ansible, or an
// --ask-pass style password handed to the run on stdin like the become password (not offered yet). Key paths are read on the
// control node ("~/" is that machine's home), and the hops of a ProxyJump chain use the control node's default keys. Hosts with
// remote desktop only (Windows over WinRM) aren't included.
public sealed class SavedHostsInventorySource(HostTree tree, Func<string, string>? resolve = null, string? root = null) : IAnsibleInventorySource
{
    public string Name => "Remote hosts";

    public IReadOnlyList<AnsibleSourceHost> Hosts()
    {
        var r = resolve ?? (s => s);
        List<AnsibleSourceHost> hosts = [];
        foreach (var h in tree.AllHosts())
        {
            if (!h.Protocols.Ssh || string.IsNullOrWhiteSpace(h.Address)) continue;
            List<string> groups = [];
            for (var g = h.Group; g?.Parent is not null; g = g.Parent) groups.Insert(0, InfraInventorySource.GroupName(g.Name));
            groups.AddRange(h.Labels.Select(InfraInventorySource.GroupName));
            if (!string.IsNullOrWhiteSpace(h.Environment)) groups.Add(InfraInventorySource.GroupName(h.Environment));
            List<(string, string)> vars = [("ansible_host", r(h.Address).Trim())];
            if (h.SshPort != 22) vars.Add(("ansible_port", h.SshPort.ToString(CultureInfo.InvariantCulture)));
            if (!string.IsNullOrWhiteSpace(h.User)) vars.Add(("ansible_user", r(h.User).Trim()));
            if (h.Auth == SshAuthKind.PrivateKey && !string.IsNullOrWhiteSpace(h.KeyPath))
            {
                var key = r(h.KeyPath).Trim();
                vars.Add(("ansible_ssh_private_key_file", key.StartsWith('~') || root is null ? key : SshTarget.ExpandPath(key, root)));
            }
            if (ProxyJump(h, r) is { } jump) vars.Add(("ansible_ssh_common_args", $"-o ProxyJump={jump}"));
            hosts.Add(new(InfraInventorySource.HostName(h.Name), [.. groups.Where(g => g.Length > 0).Distinct()], vars, h.Summary));
        }
        return hosts;
    }

    /// <summary>"user@bastion:2222,next" in hop order (as ssh -J takes it); null without jump hosts, or when one is missing.</summary>
    string? ProxyJump(HostModel h, Func<string, string> r)
    {
        if (h.JumpHosts.Count == 0) return null;
        SshTarget target;
        try { target = SshTarget.From(h, tree.Find, _ => (null, null), r); }
        catch (InvalidOperationException) { return null; }
        List<string> hops = [];
        for (var j = target.Jump; j is not null; j = j.Jump)
            hops.Insert(0, $"{j.User}@{j.Address}{(j.Port == 22 ? "" : ":" + j.Port.ToString(CultureInfo.InvariantCulture))}");
        return string.Join(',', hops);
    }

    /// <summary>
    /// The hosts as an inventory in one line of JSON (Ansible's YAML inventory plugin reads JSON), for a run on the saved hosts
    /// without an inventory file (<see cref="AnsibleRunRequest.InventoryJson"/>).
    /// </summary>
    public string ToJson()
    {
        var inv = new AnsibleInventory();
        AnsibleInventoryMerge.Merge(inv, Hosts());
        var map = new YamlMappingNode();
        foreach (var g in inv.Groups) map.Add(new YamlScalarNode(g.Name), g.ToNode());
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer)) AnsibleYaml.WriteJson(w, map);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
