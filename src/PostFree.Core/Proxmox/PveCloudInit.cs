using System.Globalization;
using System.Text.RegularExpressions;

namespace PostFree.Core.Proxmox;

/// <summary>A VM NIC's cloud-init address (<c>ipconfigN</c>): "dhcp", or an address with its prefix and gateway; IPv6 "dhcp", "auto" or static.</summary>
public sealed record PveIpConfig(string? Ip, string? Gateway = null, string? Ip6 = null, string? Gateway6 = null)
{
    public static PveIpConfig Dhcp { get; } = new("dhcp");

    /// <summary>An address field as cloud-init takes it: empty, "dhcp" (IPv6 "auto" too), or an address with its prefix of the right family.</summary>
    public static bool IsValid(string? text, bool v6)
    {
        var t = text?.Trim() ?? "";
        if (t.Length == 0 || t == "dhcp" || v6 && t == "auto") return true;
        // A host address with its prefix ("10.0.0.5/24"): IPNetwork.TryParse refuses host bits, so both halves are read here.
        var slash = t.IndexOf('/');
        return slash > 0 && IsValidGateway(t[..slash], v6)
            && int.TryParse(t.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var prefix) && prefix <= (v6 ? 128 : 32);
    }

    /// <summary>A gateway: empty or a plain address of the right family.</summary>
    public static bool IsValidGateway(string? text, bool v6) =>
        string.IsNullOrWhiteSpace(text) || System.Net.IPAddress.TryParse(text.Trim(), out var a)
        && a.AddressFamily == (v6 ? System.Net.Sockets.AddressFamily.InterNetworkV6 : System.Net.Sockets.AddressFamily.InterNetwork);

    /// <summary>"ip=10.0.0.5/24,gw=10.0.0.1,ip6=auto".</summary>
    public static PveIpConfig Parse(string? text)
    {
        string? ip = null, gw = null, ip6 = null, gw6 = null;
        foreach (var part in (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq < 0) continue;
            var value = part[(eq + 1)..];
            switch (part[..eq])
            {
                case "ip": ip = value; break;
                case "gw": gw = value; break;
                case "ip6": ip6 = value; break;
                case "gw6": gw6 = value; break;
            }
        }
        return new(ip, gw, ip6, gw6);
    }

    public override string ToString() => string.Join(',', new[] { ("ip", Ip), ("gw", Gateway), ("ip6", Ip6), ("gw6", Gateway6) }
        .Where(p => !string.IsNullOrWhiteSpace(p.Item2)).Select(p => $"{p.Item1}={p.Item2!.Trim()}"));
}

/// <summary>A VM's cloud-init settings as its config holds them; <see cref="Drive"/> is the cloud-init drive's key ("ide2"), null without one.</summary>
public sealed record PveCloudInitSettings(
    string? Drive, string? User, bool HasPassword, string SshKeys, IReadOnlyDictionary<int, PveIpConfig> IpConfigs, IReadOnlyList<int> Nics,
    string? Nameserver, string? SearchDomain, bool Upgrade, string? Type)
{
    public static PveCloudInitSettings From(IReadOnlyDictionary<string, string> all)
    {
        string? S(string key) => all.GetValueOrDefault(key) is { Length: > 0 } v ? v : null;
        Dictionary<int, PveIpConfig> ips = [];
        List<int> nics = [];
        foreach (var (key, value) in all)
        {
            if (Numbered(key, "ipconfig") is { } i) ips[i] = PveIpConfig.Parse(value);
            else if (Numbered(key, "net") is { } n) nics.Add(n);
        }
        nics.Sort();
        // Proxmox keeps the keys URL-encoded in the config.
        var keys = S("sshkeys") is { } enc ? Uri.UnescapeDataString(enc).Trim() : "";
        return new(PveCloudInit.DriveOf(all), S("ciuser"), S("cipassword") is not null, keys, ips, nics, S("nameserver"), S("searchdomain"),
            S("ciupgrade") != "0", S("citype"));
    }

    static int? Numbered(string key, string prefix) =>
        key.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(key.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
}

/// <summary>A change to a VM's cloud-init settings: null leaves a field as it is, "" (or a null IP config) removes it.</summary>
public sealed record PveCloudInitUpdate
{
    public string? User { get; init; }
    /// <summary>Sent to Proxmox (it keeps a hash), never saved here.</summary>
    public string? Password { get; init; }
    /// <summary>OpenSSH public keys, one per line.</summary>
    public string? SshKeys { get; init; }
    public IReadOnlyDictionary<int, PveIpConfig?>? IpConfigs { get; init; }
    /// <summary>DNS servers, separated by spaces.</summary>
    public string? Nameserver { get; init; }
    public string? SearchDomain { get; init; }
    /// <summary>Upgrade packages on the first boot (<c>ciupgrade</c>).</summary>
    public bool? Upgrade { get; init; }

    /// <summary>The config keys to set and to delete.</summary>
    public (Dictionary<string, string> Set, List<string> Delete) Form()
    {
        Dictionary<string, string> set = new(StringComparer.Ordinal);
        List<string> delete = [];
        void Put(string key, string? value)
        {
            if (value is null) return;
            if (value.Trim().Length == 0) delete.Add(key);
            else set[key] = value.Trim();
        }
        Put("ciuser", User);
        if (Password is { Length: > 0 }) set["cipassword"] = Password;
        else if (Password is "") delete.Add("cipassword");
        if (SshKeys is not null)
        {
            var lines = SshKeys.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            // Proxmox wants them URL-encoded (spaces as %20) as the parameter's value.
            Put("sshkeys", lines.Length == 0 ? "" : Uri.EscapeDataString(string.Join('\n', lines) + "\n"));
        }
        foreach (var (nic, ip) in IpConfigs ?? new Dictionary<int, PveIpConfig?>())
            Put($"ipconfig{nic}", ip?.ToString() ?? "");
        Put("nameserver", Nameserver);
        Put("searchdomain", SearchDomain);
        if (Upgrade is { } up) set["ciupgrade"] = up ? "1" : "0";
        return (set, delete);
    }
}

/// <summary>Quick deploy: a clone of a (cloud-init) template, sized, configured and started (<see cref="PveClient.DeployAsync"/>).</summary>
public sealed record PveDeploy(PveGuest Template, int VmId, string Name)
{
    public string? TargetNode { get; init; }
    /// <summary>A full clone copies the disks; a linked clone shares the template's.</summary>
    public bool Full { get; init; }
    /// <summary>Full clones: where the disks go (null: as the template's).</summary>
    public string? Storage { get; init; }
    public int? Cores { get; init; }
    public int? MemoryMiB { get; init; }
    /// <summary>The boot disk grows to this size when it is smaller.</summary>
    public int? DiskGiB { get; init; }
    public PveCloudInitUpdate? CloudInit { get; init; }
    public bool Start { get; init; }

    public PveGuest Guest => new(TargetNode ?? Template.Node, PveGuestKind.Qemu, VmId);
}

/// <summary>A cloud image to download and turn into a template (<see cref="PveClient.CreateCloudTemplateAsync"/>).</summary>
public sealed record PveCloudTemplate(string Node, int VmId, string Name, string Url, string ImportStorage, string DiskStorage)
{
    public int Cores { get; init; } = 2;
    public int MemoryMiB { get; init; } = 2048;
    /// <summary>The disk grows to this size when the image is smaller.</summary>
    public int? DiskGiB { get; init; }
    public string? Bridge { get; init; } = "vmbr0";
    public PveCloudInitUpdate? CloudInit { get; init; }

    /// <summary>The image's name on the import storage: the URL's file name, ".img" as ".qcow2".</summary>
    // NOTE: ".img" is taken as qcow2, as the Ubuntu and most cloud images are; a raw .img fails the import. The upgrade is reading the
    // image's first bytes (QFI\xfb) over a ranged GET before the download.
    public string FileName => PveCloudInit.ImportName(Url);
}

/// <summary>A well-known cloud image for <see cref="PveCloudTemplate"/>: its name, URL and the distribution's default user.</summary>
public sealed record PveCloudImage(string Name, string Url, string User);

/// <summary>Cloud-init helpers: the drive, the boot disk, sizes, the import file name and the image catalogue.</summary>
public static partial class PveCloudInit
{
    public static IReadOnlyList<PveCloudImage> Images { get; } =
    [
        new("Debian 13 (trixie)", "https://cloud.debian.org/images/cloud/trixie/latest/debian-13-genericcloud-amd64.qcow2", "debian"),
        new("Debian 12 (bookworm)", "https://cloud.debian.org/images/cloud/bookworm/latest/debian-12-genericcloud-amd64.qcow2", "debian"),
        new("Ubuntu 24.04 LTS (noble)", "https://cloud-images.ubuntu.com/noble/current/noble-server-cloudimg-amd64.img", "ubuntu"),
        new("Ubuntu 22.04 LTS (jammy)", "https://cloud-images.ubuntu.com/jammy/current/jammy-server-cloudimg-amd64.img", "ubuntu"),
        new("Rocky Linux 9", "https://dl.rockylinux.org/pub/rocky/9/images/x86_64/Rocky-9-GenericCloud-Base.latest.x86_64.qcow2", "rocky"),
        new("AlmaLinux 9", "https://repo.almalinux.org/almalinux/9/cloud/x86_64/images/AlmaLinux-9-GenericCloud-latest.x86_64.qcow2", "almalinux"),
    ];

    [GeneratedRegex(@"^((scsi|virtio|sata|ide)\d+|rootfs|mp\d+)$")]
    internal static partial Regex DiskKey();

    static bool IsCloudInit(string value) => value.Contains("cloudinit", StringComparison.Ordinal);

    /// <summary>The cloud-init drive's key ("ide2"), or null.</summary>
    public static string? DriveOf(IReadOnlyDictionary<string, string> all) =>
        all.Where(kv => DiskKey().IsMatch(kv.Key) && IsCloudInit(kv.Value)).Select(kv => kv.Key).Order(StringComparer.Ordinal).FirstOrDefault();

    /// <summary>A free slot for a cloud-init drive: ide2 (where Proxmox puts it), else another IDE, SATA or SCSI slot.</summary>
    public static string FreeDriveSlot(IReadOnlyDictionary<string, string> all) =>
        ((string[])["ide2", "ide0", "ide1", "ide3", .. Enumerable.Range(0, 6).Select(i => $"sata{i}"), .. Enumerable.Range(1, 30).Select(i => $"scsi{i}")])
        .First(k => !all.ContainsKey(k));

    /// <summary>The disks a resize can grow (not CD drives or the cloud-init drive), in key order.</summary>
    public static IReadOnlyList<string> Disks(IReadOnlyDictionary<string, string> all) =>
        [.. all.Where(kv => DiskKey().IsMatch(kv.Key) && !kv.Value.Contains("media=cdrom", StringComparison.Ordinal) && !IsCloudInit(kv.Value))
            .Select(kv => kv.Key).Order(StringComparer.Ordinal)];

    /// <summary>The disk the VM boots from: the first disk of "boot: order=…", else the legacy bootdisk, else the first disk.</summary>
    public static string? BootDisk(IReadOnlyDictionary<string, string> all)
    {
        var disks = Disks(all);
        if (all.GetValueOrDefault("boot") is { } boot && boot.Split(',').FirstOrDefault(p => p.StartsWith("order=", StringComparison.Ordinal)) is { } order)
            foreach (var key in order[6..].Split(';'))
                if (disks.Contains(key)) return key;
        return all.GetValueOrDefault("bootdisk") is { } legacy && disks.Contains(legacy) ? legacy : disks.FirstOrDefault();
    }

    /// <summary>A disk's size in GiB from its config value ("local-lvm:vm-100-disk-0,size=2252M"), or null.</summary>
    public static double? SizeGiB(string? diskValue)
    {
        var size = diskValue?.Split(',').FirstOrDefault(p => p.StartsWith("size=", StringComparison.Ordinal))?[5..];
        if (string.IsNullOrEmpty(size)) return null;
        var unit = char.ToUpperInvariant(size[^1]);
        var digits = char.IsDigit(unit) ? size : size[..^1];
        if (!double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return null;
        return unit switch { 'K' => n / (1024 * 1024), 'M' => n / 1024, 'G' => n, 'T' => n * 1024, _ => n / (1024d * 1024 * 1024) };
    }

    /// <summary>The import storage's file name for an image URL: its last segment, ".img" as ".qcow2"; only qcow2, raw and vmdk import.</summary>
    public static string ImportName(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException($"\"{url}\" isn't an http(s) address.");
        var name = Uri.UnescapeDataString(uri.Segments[^1]);
        if (name.EndsWith(".img", StringComparison.OrdinalIgnoreCase)) name = name[..^4] + ".qcow2";
        return name.EndsWith(".qcow2", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".raw", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase)
            ? name
            : throw new ArgumentException($"{name}: Proxmox imports qcow2, raw and vmdk images (an .img is taken as qcow2).");
    }
}

public sealed partial class PveClient
{
    // ---- Cloud-init ----

    /// <summary>Writes the cloud-init drive again from the current settings (Proxmox also does it at the next start).</summary>
    public async Task RegenerateCloudInitAsync(PveGuest guest, CancellationToken ct) =>
        await CallAsync(HttpMethod.Put, $"{guest.Path}/cloudinit", null, ct).ConfigureAwait(false);

    /// <summary>The generated cloud-init document: <paramref name="type"/> "user", "network" or "meta".</summary>
    public async Task<string> CloudInitDumpAsync(PveGuest guest, string type, CancellationToken ct) =>
        await CallAsync(HttpMethod.Get, $"{guest.Path}/cloudinit/dump?type={E(type)}", null, ct).ConfigureAwait(false) ?? "";

    /// <summary>Sets (or removes) cloud-init settings; <paramref name="digest"/> guards against a change since the config was read.</summary>
    public Task UpdateCloudInitAsync(PveGuest guest, PveCloudInitUpdate update, CancellationToken ct, string? digest = null)
    {
        var (set, delete) = update.Form();
        return UpdateConfigAsync(guest, new() { Other = set, Delete = delete, Digest = digest }, ct);
    }

    /// <summary>Has the storage the file? (<paramref name="volId"/> "local:import/debian.qcow2").</summary>
    async Task<bool> HasVolumeAsync(string node, string storage, string content, string volId, CancellationToken ct) =>
        (await ContentAsync(node, storage, content, ct).ConfigureAwait(false)).Any(v => v.VolId == volId);

    /// <summary>Proxmox downloads a file to a storage itself: <paramref name="content"/> "iso", "vztmpl" or "import"; the task's UPID.</summary>
    public Task<string> DownloadUrlAsync(string node, string storage, string url, string content, string fileName, CancellationToken ct,
        string? checksum = null, string? checksumAlgorithm = null, bool verifyCertificates = true)
    {
        List<KeyValuePair<string, string>> form = [P("url", url), P("content", content), P("filename", fileName), P("verify-certificates", verifyCertificates)];
        if (checksum is { Length: > 0 })
        {
            form.Add(P("checksum", checksum));
            form.Add(P("checksum-algorithm", checksumAlgorithm ?? "sha256"));
        }
        return TaskAsync(HttpMethod.Post, $"nodes/{E(node)}/storage/{E(storage)}/download-url", form, ct);
    }

    /// <summary>
    /// Runs a step and waits for its task: the UPID when it failed (the caller reports it with its log), else null. A step that
    /// finished at once (no UPID) worked.
    /// </summary>
    async Task<string?> FailedStepAsync(Task<string?> step, CancellationToken ct)
    {
        var upid = await step.ConfigureAwait(false);
        if (upid is not { Length: > 0 } || !upid.StartsWith("UPID:", StringComparison.Ordinal)) return null;
        return (await WaitForTaskAsync(upid, ct).ConfigureAwait(false)).Succeeded ? null : upid;
    }

    static async Task<string?> Upid(Task<string> task) => await task.ConfigureAwait(false);

    /// <summary>Grows <paramref name="guest"/>'s boot disk to <paramref name="gib"/> when it is smaller; the failed task's UPID, else null.</summary>
    async Task<string?> GrowBootDiskAsync(PveGuest guest, int gib, CancellationToken ct)
    {
        var config = await ConfigAsync(guest, ct).ConfigureAwait(false);
        if (PveCloudInit.BootDisk(config.All) is not { } disk || PveCloudInit.SizeGiB(config.All[disk]) >= gib) return null;
        return await FailedStepAsync(ResizeDiskAsync(guest, disk, $"{gib}G", ct), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Quick deploy: clones the template, sets cores, memory and cloud-init, grows the boot disk, starts it. Returns the UPID of the
    /// step that failed (the caller shows its log) or null when every step worked; <paramref name="progress"/> names each step.
    /// </summary>
    public async Task<string?> DeployAsync(PveDeploy d, IProgress<string>? progress, CancellationToken ct)
    {
        progress?.Report("Cloning…");
        if (await FailedStepAsync(Upid(CloneAsync(d.Template, d.VmId, d.Name, ct, d.Full, d.TargetNode, d.Storage)), ct).ConfigureAwait(false) is { } failed) return failed;
        var guest = d.Guest;
        progress?.Report("Configuring…");
        var (set, delete) = (d.CloudInit ?? new()).Form();
        if (d.Cores is { } cores) set["cores"] = cores.ToString(CultureInfo.InvariantCulture);
        if (d.MemoryMiB is { } mem) set["memory"] = mem.ToString(CultureInfo.InvariantCulture);
        if (set.Count > 0 || delete.Count > 0) await UpdateConfigAsync(guest, new() { Other = set, Delete = delete }, ct).ConfigureAwait(false);
        if (d.DiskGiB is { } gib)
        {
            progress?.Report("Resizing the disk…");
            if (await GrowBootDiskAsync(guest, gib, ct).ConfigureAwait(false) is { } f) return f;
        }
        if (!d.Start) return null;
        progress?.Report("Starting…");
        return await FailedStepAsync(Upid(PowerAsync(guest, PvePower.Start, ct)), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A template from a cloud image: Proxmox downloads it to the import storage (skipped when it is there), a VM imports it as its
    /// boot disk with a cloud-init drive, a serial console and the guest agent on, the disk grows, then it becomes a template. Returns
    /// the failed step's UPID or null; Proxmox VE 8.4 or later (the "import" content type on <see cref="PveCloudTemplate.ImportStorage"/>).
    /// </summary>
    public async Task<string?> CreateCloudTemplateAsync(PveCloudTemplate t, IProgress<string>? progress, CancellationToken ct)
    {
        var file = t.FileName;
        var volId = $"{t.ImportStorage}:import/{file}";
        if (!await HasVolumeAsync(t.Node, t.ImportStorage, "import", volId, ct).ConfigureAwait(false))
        {
            progress?.Report("Downloading the image…");
            if (await FailedStepAsync(Upid(DownloadUrlAsync(t.Node, t.ImportStorage, t.Url.Trim(), "import", file, ct)), ct).ConfigureAwait(false) is { } failed) return failed;
        }
        progress?.Report("Creating the VM…");
        List<KeyValuePair<string, string>> form =
        [
            P("vmid", t.VmId), P("name", t.Name), P("cores", t.Cores), P("memory", t.MemoryMiB), P("ostype", "l26"),
            P("scsihw", "virtio-scsi-single"), P("scsi0", $"{t.DiskStorage}:0,import-from={volId},discard=on"), P("ide2", $"{t.DiskStorage}:cloudinit"),
            P("boot", "order=scsi0"), P("serial0", "socket"), P("vga", "serial0"), P("agent", "enabled=1"),
        ];
        if (t.Bridge is { Length: > 0 } bridge) form.Add(P("net0", $"virtio,bridge={bridge}"));
        foreach (var (k, v) in (t.CloudInit ?? new()).Form().Set) form.Add(P(k, v));
        if (await FailedStepAsync(Upid(TaskAsync(HttpMethod.Post, $"nodes/{E(t.Node)}/qemu", form, ct)), ct).ConfigureAwait(false) is { } createFailed) return createFailed;
        var guest = new PveGuest(t.Node, PveGuestKind.Qemu, t.VmId);
        if (t.DiskGiB is { } gib)
        {
            progress?.Report("Resizing the disk…");
            if (await GrowBootDiskAsync(guest, gib, ct).ConfigureAwait(false) is { } f) return f;
        }
        progress?.Report("Converting to a template…");
        return await FailedStepAsync(ConvertToTemplateAsync(guest, ct), ct).ConfigureAwait(false);
    }
}

/// <summary>The local user's SSH public keys (~/.ssh/*.pub), for cloud-init's authorized keys.</summary>
public static class LocalSshKeys
{
    /// <summary>The keys, one per line ("" when there are none); read off the UI thread by the caller.</summary>
    public static string Read()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        try
        {
            if (!Directory.Exists(dir)) return "";
            return string.Join('\n', Directory.EnumerateFiles(dir, "*.pub").Order(StringComparer.Ordinal)
                .Select(f => File.ReadAllText(f).Trim()).Where(k => k.StartsWith("ssh-", StringComparison.Ordinal) || k.StartsWith("ecdsa-", StringComparison.Ordinal)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }
}
