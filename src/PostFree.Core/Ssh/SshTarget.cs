namespace PostFree.Core.Ssh;

/// <summary>
/// A host as it connects now: address, port and user resolved, the password and passphrase from local state, and the hop before
/// it (<see cref="Jump"/>, itself a target, so a ProxyJump chain is a linked list ending at the first hop). Value equality: the
/// connection pool reconnects when any of it changes (another environment, an edited host, a new password).
/// </summary>
public sealed record SshTarget(Guid Id, string Name, string Address, int Port, string User, SshAuthKind Auth, string? KeyPath,
    string? Password, string? Passphrase, SshTarget? Jump)
{
    /// <summary>
    /// Resolves <paramref name="host"/>: <c>{{variables}}</c> through <paramref name="resolve"/>, a relative key path against
    /// <paramref name="root"/> (the workspace folder) and <c>~/</c> against the user profile, and its jump hosts through
    /// <paramref name="find"/>. The first hop brings its own jump hosts along (as ssh does); later hops are direct from the one before.
    /// </summary>
    /// <exception cref="InvalidOperationException">A jump host is missing, or the chain loops.</exception>
    public static SshTarget From(HostModel host, Func<Guid, HostModel?> find, Func<HostModel, (string? Password, string? Passphrase)> secrets,
        Func<string, string>? resolve = null, string? root = null)
    {
        resolve ??= s => s;
        HashSet<Guid> path = [];
        return Build(host, ownJumps: true);

        SshTarget Build(HostModel h, bool ownJumps)
        {
            if (!path.Add(h.Id)) throw new InvalidOperationException($"The jump hosts of {host.Name} loop back to {h.Name}.");
            SshTarget? previous = null;
            if (ownJumps)
                for (var i = 0; i < h.JumpHosts.Count; i++)
                {
                    var hop = find(h.JumpHosts[i]) ?? throw new InvalidOperationException($"{h.Name}: one of its jump hosts no longer exists.");
                    previous = i == 0 ? Build(hop, ownJumps: true) : Build(hop, ownJumps: false) with { Jump = previous };
                }
            path.Remove(h.Id);
            var (password, passphrase) = secrets(h);
            var user = string.IsNullOrWhiteSpace(h.User) ? Environment.UserName : resolve(h.User).Trim();
            return new SshTarget(h.Id, h.Name, resolve(h.Address).Trim(), h.SshPort, user, h.Auth,
                string.IsNullOrWhiteSpace(h.KeyPath) ? null : ExpandPath(resolve(h.KeyPath).Trim(), root), password, passphrase, previous);
        }
    }

    /// <summary>"~/x" under the user profile; a relative path under <paramref name="root"/>; others as given.</summary>
    public static string ExpandPath(string path, string? root)
    {
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            return System.IO.Path.GetFullPath(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Length > 2 ? path[2..] : ""));
        return root is not null && !System.IO.Path.IsPathRooted(path) ? System.IO.Path.GetFullPath(System.IO.Path.Combine(root, path)) : path;
    }

    /// <summary>"web1 via bastion", for status text.</summary>
    public string Route => Jump is null ? Name : $"{Name} via {Jump.Route}";

    /// <summary>Never the secrets (a record's default ToString prints every property).</summary>
    public override string ToString() => $"{User}@{Address}:{Port}";
}
