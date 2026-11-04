using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using PostFree.Core.Storage;

namespace PostFree.Core.Ssh;

public enum HostKeyStatus { Trusted, Unknown, Changed }

/// <summary>A server's host key as it arrived: where from, its algorithm name ("ssh-ed25519") and its public key blob.</summary>
public sealed record HostKeyInfo(string Host, int Port, string KeyType, byte[] Key)
{
    /// <summary>"SHA256:…" as <c>ssh-keygen -l</c> prints it (unpadded base64 of the key blob's SHA-256).</summary>
    public string Fingerprint => "SHA256:" + Convert.ToBase64String(SHA256.HashData(Key)).TrimEnd('=');

    /// <summary>The known_hosts host field: "host" on port 22, "[host]:port" otherwise.</summary>
    public string Pattern => KnownHosts.PatternOf(Host, Port);

    /// <summary>The key type is the blob's own first field ("ssh-rsa"), not the negotiated algorithm ("rsa-sha2-512"), as in known_hosts.</summary>
    public static HostKeyInfo FromBlob(string host, int port, byte[] blob)
    {
        var length = blob.Length >= 4 ? BinaryPrimitives.ReadInt32BigEndian(blob) : -1;
        var type = length > 0 && length <= blob.Length - 4 ? Encoding.ASCII.GetString(blob, 4, length) : "unknown";
        return new HostKeyInfo(host, port, type, blob);
    }
}

/// <summary>
/// Trust on first use: the host keys this workspace has accepted, in <c>.postfree/known_hosts</c> (OpenSSH format, plain host
/// names, one "host keytype base64" line each), so they stay on this computer. Thread-safe; the file is read once and written
/// atomically on every change.
/// </summary>
// NOTE: hashed entries (|1|…) and @cert-authority / @revoked markers are skipped, and ~/.ssh/known_hosts isn't consulted: a host the
// user already trusts in OpenSSH is asked once more here. Reading ~/.ssh/known_hosts (HMAC-SHA1 for the hashed names) is the upgrade.
public sealed class KnownHosts(string path)
{
    readonly Lock _gate = new();
    List<(string[] Hosts, string KeyType, string Key)>? _entries;

    public string Path { get; } = path;

    public static KnownHosts ForWorkspace(string root) => new(System.IO.Path.Combine(root, WorkspaceStore.LocalDir, "known_hosts"));

    public static string PatternOf(string host, int port) => port == 22 ? host.ToLowerInvariant() : $"[{host.ToLowerInvariant()}]:{port}";

    /// <summary>Trusted: this key was accepted for the host. Changed: the host is known with another key of the same type. Unknown: neither.</summary>
    public HostKeyStatus Check(HostKeyInfo key)
    {
        var pattern = key.Pattern;
        var blob = Convert.ToBase64String(key.Key);
        lock (_gate)
        {
            var status = HostKeyStatus.Unknown;
            foreach (var e in Entries())
            {
                if (e.KeyType != key.KeyType || !e.Hosts.Contains(pattern)) continue;
                if (e.Key == blob) return HostKeyStatus.Trusted;
                status = HostKeyStatus.Changed;
            }
            return status;
        }
    }

    /// <summary>Accepts the key for the host: replaces any other key of that type it had, then writes the file.</summary>
    public void Trust(HostKeyInfo key)
    {
        var pattern = key.Pattern;
        lock (_gate)
        {
            var entries = Entries();
            entries.RemoveAll(e => e.KeyType == key.KeyType && e.Hosts.Length == 1 && e.Hosts[0] == pattern);
            for (var i = 0; i < entries.Count; i++)
                if (entries[i].KeyType == key.KeyType && entries[i].Hosts.Contains(pattern))
                    entries[i] = (entries[i].Hosts.Where(h => h != pattern).ToArray(), entries[i].KeyType, entries[i].Key);
            entries.Add(([pattern], key.KeyType, Convert.ToBase64String(key.Key)));
            Save(entries);
        }
    }

    /// <summary>Forgets every key of the host (the pane's "Forget host key").</summary>
    public void Forget(string host, int port)
    {
        var pattern = PatternOf(host, port);
        lock (_gate)
        {
            var entries = Entries();
            if (entries.RemoveAll(e => e.Hosts.Length == 1 && e.Hosts[0] == pattern) == 0) return;
            Save(entries);
        }
    }

    void Save(List<(string[] Hosts, string KeyType, string Key)> entries)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        WorkspaceStore.WriteAtomic(Path, Encoding.UTF8.GetBytes(string.Concat(entries.Select(e => $"{string.Join(',', e.Hosts)} {e.KeyType} {e.Key}\n"))));
    }

    List<(string[] Hosts, string KeyType, string Key)> Entries()
    {
        if (_entries is not null) return _entries;
        _entries = [];
        if (!File.Exists(Path)) return _entries;
        foreach (var raw in File.ReadLines(Path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#' || line[0] == '@' || line[0] == '|') continue;
            var parts = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3) _entries.Add((parts[0].ToLowerInvariant().Split(','), parts[1], parts[2]));
        }
        return _entries;
    }
}
