using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PostFree.Core.Proxmox;

/// <summary>A storage of the datacenter's configuration (<c>/storage</c>): its id, type, and every key as text.</summary>
public sealed record PveStorageConfig(string Storage, string Type, IReadOnlyDictionary<string, string> All)
{
    public string? Get(string key) => All.GetValueOrDefault(key) is { Length: > 0 } v ? v : null;
    public bool Disabled => Get("disable") == "1";
    public string Content => Get("content") ?? "";
    /// <summary>The nodes it is limited to (","-separated); null: every node.</summary>
    public string? Nodes => Get("nodes");
}

/// <summary>A storage type the datacenter can add: its id ("nfs"), name, the content it may hold, and its own fields.</summary>
public sealed record PveStorageType(string Type, string Name, string Contents, IReadOnlyList<PveStorageField> Fields);

/// <summary>A type's field: the API key, its label, an example, whether it is needed, and whether it is a secret (a password).</summary>
public sealed record PveStorageField(string Key, string Label, string Example, bool Required = true, bool Secret = false, string? Help = null);

/// <summary>A container template of the appliance catalogue (<c>/nodes/{n}/aplinfo</c>).</summary>
public sealed record PveAplTemplate
{
    public string Template { get; init; } = "";
    public string? Package { get; init; }
    public string? Os { get; init; }
    public string? Version { get; init; }
    public string? Headline { get; init; }
    public string? Section { get; init; }
}

/// <summary>A physical disk of a node (<c>/nodes/{n}/disks/list</c>).</summary>
public sealed record PveDisk(string DevPath, string? Model, string? Serial, long? Size, string? Type, string? Health, string? Used, string? Wearout, bool Gpt)
{
    /// <summary>Not used by a partition table, file system, LVM, ZFS or Ceph: a create can take it.</summary>
    public bool IsFree => string.IsNullOrEmpty(Used) || Used == "unused";
}

/// <summary>The storage types and their fields, as the Proxmox UI asks for them.</summary>
public static class PveStorageTypes
{
    static readonly PveStorageField Path = new("path", "Directory", "/mnt/data"),
        Server = new("server", "Server", "192.168.1.20");

    /// <summary>The fields an external Ceph cluster needs; blank for this cluster's own (hyperconverged) Ceph.</summary>
    static readonly PveStorageField Monitors = new("monhost", "Monitors", "10.0.0.11 10.0.0.12 10.0.0.13", false, Help: "An external Ceph cluster's monitors; blank for this cluster's own Ceph"),
        CephUser = new("username", "Ceph user", "admin", false, Help: "External cluster: its client name (without client.)"),
        CephKey = new("keyring", "Ceph key", "", false, Secret: true, Help: "External cluster: the user's key (ceph auth get-key client.<user>)");

    public static IReadOnlyList<PveStorageType> All { get; } =
    [
        new("dir", "Directory", "images,rootdir,vztmpl,iso,backup,snippets,import", [Path, new("shared", "Shared (1: the same directory on every node)", "0", false)]),
        new("nfs", "NFS", "images,rootdir,vztmpl,iso,backup,snippets,import",
            [Server, new("export", "Export", "/srv/proxmox", Help: "Test lists the server's exports"), new("options", "Mount options", "vers=4.2", false)]),
        new("cifs", "SMB/CIFS", "images,rootdir,vztmpl,iso,backup,snippets,import",
            [Server, new("share", "Share", "proxmox", Help: "Test lists the server's shares (with the user and password)"), new("username", "User", "backup", false),
             new("password", "Password", "", false, Secret: true), new("domain", "Domain", "WORKGROUP", false), new("subdir", "Subdirectory", "/pve", false)]),
        new("pbs", "Proxmox Backup Server", "backup",
            [Server, new("datastore", "Datastore", "store1"), new("username", "User", "backup@pbs"), new("password", "Password or API token secret", "", Secret: true),
             new("fingerprint", "Fingerprint", "AB:CD:…", false, Help: "The server certificate's SHA-256, when it isn't trusted"), new("namespace", "Namespace", "", false)]),
        new("lvm", "LVM", "images,rootdir", [new("vgname", "Volume group", "vg0", Help: "Test lists the node's volume groups"), new("shared", "Shared (1: on a SAN every node sees)", "0", false)]),
        new("lvmthin", "LVM-thin", "images,rootdir", [new("vgname", "Volume group", "pve", Help: "Test lists the node's volume groups"), new("thinpool", "Thin pool", "data", Help: "Test lists the group's thin pools")]),
        new("zfspool", "ZFS", "images,rootdir", [new("pool", "Pool", "tank/vm", Help: "Test lists the node's pools"), new("sparse", "Thin provisioning (1)", "1", false), new("blocksize", "Block size", "16k", false)]),
        new("iscsi", "iSCSI", "images,none", [new("portal", "Portal", "192.168.1.30"), new("target", "Target", "iqn.2003-01.org.linux-iscsi:t1", Help: "Test lists the portal's targets")]),
        new("btrfs", "BTRFS", "images,rootdir,vztmpl,iso,backup,snippets,import", [Path]),
        new("rbd", "Ceph RBD", "images,rootdir",
            [new("pool", "Pool", "rbd"), Monitors, CephUser, CephKey, new("namespace", "Namespace", "", false), new("krbd", "Kernel driver (1: krbd, for containers too)", "0", false)]),
        new("cephfs", "CephFS", "vztmpl,iso,backup,snippets,import",
            [Monitors, CephUser, CephKey, new("fs-name", "File system", "cephfs", false), new("subdir", "Subdirectory", "/", false)]),
    ];

    /// <summary>The keyring Proxmox stores for an external Ceph cluster, from a user and its key (a full keyring pasted stays as it is).</summary>
    public static string Keyring(string? user, string key) =>
        key.Contains('[', StringComparison.Ordinal) ? key.Trim() + "\n" : $"[client.{(string.IsNullOrWhiteSpace(user) ? "admin" : user.Trim())}]\n\tkey = {key.Trim()}\n";

    public static PveStorageType Of(string type) => All.FirstOrDefault(t => t.Type == type) ?? new(type, type, "", []);
}

public sealed partial class PveClient
{
    // ---- Datacenter storage configuration ----

    static Dictionary<string, string> Flat(JsonElement e)
    {
        Dictionary<string, string> all = new(StringComparer.Ordinal);
        if (e.ValueKind == JsonValueKind.Object)
            foreach (var p in e.EnumerateObject()) all[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText();
        return all;
    }

    static IEnumerable<JsonElement> Items(JsonElement data) => data.ValueKind == JsonValueKind.Array ? data.EnumerateArray() : [];

    /// <summary>Every storage of the datacenter's configuration, by id.</summary>
    public async Task<PveStorageConfig[]> StorageConfigsAsync(CancellationToken ct)
    {
        var data = await GetAsync("storage", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(Flat).Select(a => new PveStorageConfig(a.GetValueOrDefault("storage", ""), a.GetValueOrDefault("type", ""), a))
            .OrderBy(c => c.Storage, StringComparer.Ordinal)];
    }

    /// <summary>Adds a storage: <paramref name="values"/> are its keys (storage, type, content, the type's own).</summary>
    public async Task CreateStorageAsync(IReadOnlyDictionary<string, string> values, CancellationToken ct) =>
        await CallAsync(HttpMethod.Post, "storage", values, ct).ConfigureAwait(false);

    /// <summary>Changes a storage's keys and deletes <paramref name="delete"/> (type and id don't change).</summary>
    public async Task UpdateStorageAsync(string storage, IReadOnlyDictionary<string, string> values, IReadOnlyList<string> delete, CancellationToken ct, string? digest = null)
    {
        List<KeyValuePair<string, string>> form = [.. values];
        if (delete.Count > 0) form.Add(P("delete", string.Join(',', delete)));
        if (digest is { Length: > 0 }) form.Add(P("digest", digest));
        await CallAsync(HttpMethod.Put, $"storage/{E(storage)}", form, ct).ConfigureAwait(false);
    }

    /// <summary>Removes a storage from the configuration; what it holds stays where it is.</summary>
    public async Task DeleteStorageAsync(string storage, CancellationToken ct) => await CallAsync(HttpMethod.Delete, $"storage/{E(storage)}", null, ct).ConfigureAwait(false);

    /// <summary>
    /// What a node finds for a storage type: <paramref name="kind"/> "nfs" (exports), "cifs" (shares), "lvm" (volume groups),
    /// "lvmthin" (a group's thin pools), "zfs" (pools), "iscsi" (targets); <paramref name="key"/> the field of each answer to list.
    /// </summary>
    public async Task<IReadOnlyList<string>> ScanAsync(string node, string kind, string key, CancellationToken ct, params (string Key, string? Value)[] args)
    {
        var data = await GetAsync(Query($"nodes/{E(node)}/scan/{kind}", args), PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(Flat).Select(a => a.GetValueOrDefault(key)).Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).Distinct().Order(StringComparer.Ordinal)];
    }

    // ---- Storage content ----

    /// <summary>
    /// Uploads a local file to a storage (<paramref name="content"/> "iso", "vztmpl" or "import"), streamed with <paramref name="progress"/>
    /// in bytes sent; Proxmox then moves it into place as a task (its UPID). <paramref name="checksum"/> (sha256) is checked there.
    /// </summary>
    public async Task<string> UploadAsync(string node, string storage, string content, string file, IProgress<long>? progress, CancellationToken ct, string? checksum = null)
    {
        var name = System.IO.Path.GetFileName(file);
        HttpContent Make()
        {
            var form = new MultipartFormDataContent { { new StringContent(content), "content" } };
            if (checksum is { Length: > 0 })
            {
                form.Add(new StringContent(checksum.Trim().ToLowerInvariant()), "checksum");
                form.Add(new StringContent("sha256"), "checksum-algorithm");
            }
            var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var part = new StreamContent(progress is null ? stream : new CountingStream(stream, progress), 1 << 16);
            part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            part.Headers.ContentLength = stream.Length;
            form.Add(part, "filename", name); // the file goes last: Proxmox reads the fields before it
            return form;
        }
        using var response = await SendAsync(HttpMethod.Post, $"nodes/{E(node)}/storage/{E(storage)}/upload", Make, _uploads.Value, ct).ConfigureAwait(false);
        using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var data = (await JsonSerializer.DeserializeAsync(body, PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false))?.Data;
        return data is { ValueKind: JsonValueKind.String } d ? d.GetString()! : throw new PveApiException(response.StatusCode, $"{name}: Proxmox started no task for the upload.");
    }

    /// <summary>Notes and protection of a volume (backups); null leaves one as it is.</summary>
    public async Task UpdateVolumeAsync(string node, string volId, CancellationToken ct, string? notes = null, bool? isProtected = null)
    {
        List<KeyValuePair<string, string>> form = [];
        if (notes is not null) form.Add(P("notes", notes));
        if (isProtected is { } p) form.Add(P("protected", p));
        await CallAsync(HttpMethod.Put, $"nodes/{E(node)}/storage/{E(volId[..Math.Max(0, volId.IndexOf(':'))])}/content/{E(volId)}", form, ct).ConfigureAwait(false);
    }

    /// <summary>The appliance catalogue: the container templates Proxmox can download.</summary>
    public async Task<PveAplTemplate[]> AplInfoAsync(string node, CancellationToken ct) =>
        [.. (await GetAsync($"nodes/{E(node)}/aplinfo", PveJsonContext.Default.PveDataPveAplTemplateArray, ct).ConfigureAwait(false) ?? []).OrderBy(t => t.Template, StringComparer.Ordinal)];

    /// <summary>Downloads a catalogue template to a storage (one that holds vztmpl); the task's UPID.</summary>
    public Task<string> DownloadTemplateAsync(string node, string storage, string template, CancellationToken ct) =>
        TaskAsync(HttpMethod.Post, $"nodes/{E(node)}/aplinfo", [P("storage", storage), P("template", template)], ct);

    // ---- Node disks ----

    public async Task<PveDisk[]> DisksAsync(string node, CancellationToken ct)
    {
        var data = await GetAsync($"nodes/{E(node)}/disks/list?include-partitions=0", PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        return [.. Items(data).Select(Flat).Select(a => new PveDisk(a.GetValueOrDefault("devpath", ""), a.GetValueOrDefault("model"), a.GetValueOrDefault("serial"),
            long.TryParse(a.GetValueOrDefault("size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) ? size : null, a.GetValueOrDefault("type"),
            a.GetValueOrDefault("health"), a.GetValueOrDefault("used"), a.GetValueOrDefault("wearout"), a.GetValueOrDefault("gpt") == "1"))
            .OrderBy(d => d.DevPath, StringComparer.Ordinal)];
    }

    /// <summary>A disk's SMART health and attributes, as text.</summary>
    public async Task<string> SmartAsync(string node, string disk, CancellationToken ct)
    {
        var data = await GetAsync(Query($"nodes/{E(node)}/disks/smart", ("disk", disk)), PveJsonContext.Default.PveDataJsonElement, ct).ConfigureAwait(false);
        var all = Flat(data);
        var text = new StringBuilder($"Health: {all.GetValueOrDefault("health", "unknown")}\n");
        if (all.GetValueOrDefault("text") is { Length: > 0 } raw) text.Append('\n').Append(raw.Trim());
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("attributes", out var attrs))
        {
            text.Append('\n').Append("ID   Attribute                     Value Worst Thresh Raw\n");
            foreach (var a in Items(attrs).Select(Flat))
                text.Append(CultureInfo.InvariantCulture, $"{a.GetValueOrDefault("id", ""),-4} {a.GetValueOrDefault("name", ""),-29} {a.GetValueOrDefault("value", ""),5} {a.GetValueOrDefault("worst", ""),5} {a.GetValueOrDefault("threshold", ""),6} {a.GetValueOrDefault("raw", "")}{(a.GetValueOrDefault("fail") is { Length: > 0 } f && f != "-" ? "  FAILING " + f : "")}\n");
        }
        return text.ToString().TrimEnd();
    }

    /// <summary>Wipes a disk's partition table and signatures; the task's UPID.</summary>
    public Task<string> WipeDiskAsync(string node, string disk, CancellationToken ct) => TaskAsync(HttpMethod.Put, $"nodes/{E(node)}/disks/wipedisk", [P("disk", disk)], ct);

    /// <summary>Writes an empty GPT to a disk; the task's UPID.</summary>
    public Task<string> InitGptAsync(string node, string disk, CancellationToken ct) => TaskAsync(HttpMethod.Post, $"nodes/{E(node)}/disks/initgpt", [P("disk", disk)], ct);

    /// <summary>
    /// Makes a ZFS pool, LVM volume group, LVM-thin pool or directory on free disks (<paramref name="kind"/> "zfs", "lvm", "lvmthin",
    /// "directory") and, with <paramref name="addStorage"/>, a storage of it; <paramref name="options"/> are the kind's own keys
    /// (raidlevel, devices, ashift, compression; device; filesystem). The task's UPID.
    /// </summary>
    public Task<string> CreateOnDisksAsync(string node, string kind, string name, IReadOnlyDictionary<string, string> options, bool addStorage, CancellationToken ct) =>
        TaskAsync(HttpMethod.Post, $"nodes/{E(node)}/disks/{kind}", [P("name", name), P("add_storage", addStorage), .. options], ct);
}

/// <summary>A read-through stream that reports the bytes read so far (an upload's progress), at most every 256 KiB.</summary>
sealed class CountingStream(Stream inner, IProgress<long> progress) : Stream
{
    long _read, _reported;

    public override bool CanRead => true;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Count(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    int Count(int n)
    {
        _read += n;
        if (n == 0 || _read - _reported >= 256 * 1024)
        {
            _reported = _read;
            progress.Report(_read);
        }
        return n;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
