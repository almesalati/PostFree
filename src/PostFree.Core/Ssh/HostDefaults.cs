using System.Text.Json.Serialization;

namespace PostFree.Core.Ssh;

/// <summary>
/// What a folder gives a new host: a one-time copy into the host dialog (or, on request, into the hosts already there), never live
/// inheritance, so a host file always shows its real settings. Null is "not set". No secrets: passwords and passphrases stay local state.
/// Property order is the on-disk key order inside group.json: append, never reorder.
/// </summary>
public sealed class HostDefaults
{
    public string? User { get; set; }
    /// <summary>22 is kept here (it overrides a parent's port), though a host file leaves it out.</summary>
    public int? Port { get; set; }
    public SshAuthKind? Auth { get; set; }
    public string? KeyPath { get; set; }
    /// <summary>By id, first one first. May name a host deleted since: readers drop those.</summary>
    public List<Guid>? JumpHosts { get; set; }
    public string? Environment { get; set; }
    public List<string>? Labels { get; set; }

    [JsonIgnore]
    public bool IsEmpty => User is null && Port is null && Auth is null && KeyPath is null && JumpHosts is not { Count: > 0 } && Environment is null && Labels is not { Count: > 0 };

    /// <summary>What a new host in <paramref name="group"/> starts with: each field from the nearest folder that sets it.</summary>
    public static HostDefaults For(HostGroup? group)
    {
        var d = new HostDefaults();
        for (; group is not null; group = group.Parent)
        {
            if (group.Defaults is not { } g) continue;
            d.User ??= g.User;
            d.Port ??= g.Port;
            d.Auth ??= g.Auth;
            d.KeyPath ??= g.KeyPath;
            d.JumpHosts ??= g.JumpHosts is { Count: > 0 } ? g.JumpHosts : null;
            d.Environment ??= g.Environment;
            d.Labels ??= g.Labels is { Count: > 0 } ? g.Labels : null;
        }
        return d;
    }

    /// <summary>
    /// The fields of <paramref name="folder"/>'s own defaults that it decides for <paramref name="host"/> (in it, or anywhere under it):
    /// a field that a folder between them sets is that folder's to give, and stays out.
    /// </summary>
    public static HostDefaults Deciding(HostGroup folder, HostModel host)
    {
        var own = folder.Defaults ?? new HostDefaults();
        // Key sign-in with the key file from a folder above: a host with no key file of its own needs that one.
        var key = own.KeyPath ?? (own.Auth == SshAuthKind.PrivateKey && host.KeyPath is null ? For(folder).KeyPath : null);
        var d = new HostDefaults { User = own.User, Port = own.Port, Auth = own.Auth, KeyPath = key, JumpHosts = own.JumpHosts, Environment = own.Environment, Labels = own.Labels };
        for (var g = host.Group; g is not null && g.Id != folder.Id; g = g.Parent)
        {
            if (g.Defaults is not { } near) continue;
            if (near.User is not null) d.User = null;
            if (near.Port is not null) d.Port = null;
            if (near.Auth is not null) d.Auth = null;
            if (near.KeyPath is not null) d.KeyPath = null;
            if (near.JumpHosts is { Count: > 0 }) d.JumpHosts = null;
            if (near.Environment is not null) d.Environment = null;
            if (near.Labels is { Count: > 0 }) d.Labels = null;
        }
        return d;
    }

    /// <summary>
    /// Sets the fields this holds on <paramref name="host"/>; true when that changes it (with <paramref name="write"/> false it only
    /// tells). The login and route are SSH's, so a host without SSH takes only the environment and labels. Labels are added to the
    /// host's own. Jump hosts that no longer exist are dropped, and a route that would pass through the host itself is left out: the
    /// bastion a folder's defaults name keeps its own route.
    /// </summary>
    public bool ApplyTo(HostModel host, Func<Guid, HostModel?> find, bool write = true)
    {
        var changed = false;
        if (host.Protocols.Ssh)
        {
            if (User is { } user && user != host.User)
            {
                changed = true;
                if (write) host.User = user;
            }
            int? port = Port == 22 ? null : Port;
            if (Port is not null && port != host.Port)
            {
                changed = true;
                if (write) host.Port = port;
            }
            var auth = Auth ?? host.Auth;
            // The key file belongs to key sign-in: another kind clears it, as the host dialog does.
            var key = auth == SshAuthKind.PrivateKey ? KeyPath ?? host.KeyPath : Auth is null ? host.KeyPath : null;
            if (auth == SshAuthKind.PrivateKey && key is null) (auth, key) = (host.Auth, host.KeyPath); // key sign-in without any key file wouldn't connect
            if (auth != host.Auth || key != host.KeyPath)
            {
                changed = true;
                if (write) (host.Auth, host.KeyPath) = (auth, key);
            }
            if (Route(host, find) is { } route && !route.SequenceEqual(host.JumpHosts))
            {
                changed = true;
                if (write) host.JumpHosts = route;
            }
        }
        if (Environment is { } environment && environment != host.Environment)
        {
            changed = true;
            if (write) host.Environment = environment;
        }
        if (Labels is { Count: > 0 } labels && labels.Except(host.Labels, StringComparer.OrdinalIgnoreCase).Any())
        {
            changed = true;
            if (write) host.Labels = [.. host.Labels.Union(labels, StringComparer.OrdinalIgnoreCase)];
        }
        return changed;
    }

    /// <summary>The jump hosts that still exist, or null when there is nothing to set on this host.</summary>
    List<Guid>? Route(HostModel host, Func<Guid, HostModel?> find)
    {
        if (JumpHosts is not { Count: > 0 } jumps || jumps.Contains(host.Id)) return null;
        List<Guid> route = [.. jumps.Where(id => find(id) is not null)];
        if (route.Count == 0) return null;
        HashSet<Guid> seen = [];
        Stack<Guid> todo = new(route);
        while (todo.TryPop(out var id))
        {
            if (id == host.Id) return null; // the chain would come back here
            if (seen.Add(id) && find(id) is { } hop)
                foreach (var next in hop.JumpHosts) todo.Push(next);
        }
        return route;
    }
}
