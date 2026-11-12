using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Brokers;
using PostFree.Core.Proxmox;

namespace PostFree.Desktop.ViewModels;

/// <summary>A volume of the selected storage: an ISO, a container template, an image to import, a backup, a disk or a snippet.</summary>
public sealed record PveVolumeRow(PveVolume Volume)
{
    public string Name => Volume.FileName;
    public string Content => Volume.Content ?? "";
    public string Size => Volume.Size is { } b ? RabbitTables.Size(b) : "";
    public string When => Volume.CTime is { } t ? DateTimeOffset.FromUnixTimeSeconds(t).ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "";
    public string Detail => string.Join(" · ", new[] { Volume.VmId is > 0 ? $"guest {Volume.VmId}" : null, Volume.Format, Volume.Protected == 1 ? "protected" : null, Volume.Notes?.Trim() }
        .Where(x => !string.IsNullOrEmpty(x)));
    public bool IsBackup => Volume.Content == "backup";
}

/// <summary>A physical disk of the node.</summary>
public sealed record PveDiskRow(PveDisk Disk)
{
    public string Name => Disk.DevPath;
    public string Model => $"{Disk.Model} {Disk.Serial}".Trim();
    public string Size => Disk.Size is { } b ? RabbitTables.Size(b) : "";
    public string Usage => Disk.IsFree ? "free" : Disk.Used!;
    public string Detail => string.Join(" · ", new[] { Disk.Type, Disk.Health is { } h ? $"SMART {h}" : null, Disk.Wearout is { Length: > 0 } w && w != "N/A" ? $"wearout {w}%" : null, Disk.Gpt ? "GPT" : null }
        .Where(x => !string.IsNullOrEmpty(x)));
    public bool IsFailing => Disk.Health is { } h && h != "PASSED" && h != "OK" && h != "UNKNOWN";
}

/// <summary>
/// The node tab's Storage section (each storage's usage; the selected one's content: upload, download from a URL, the container
/// template catalogue, notes and protection, delete) and Disks section (SMART, wipe, GPT; a ZFS pool, LVM, LVM-thin or directory
/// on free disks, as a storage too).
/// </summary>
public sealed partial class PveNodeTabViewModel
{
    public const string AllContent = "All";
    bool _contentStale = true, _disksStale = true;

    [ObservableProperty] public partial PveStorageRow? SelectedStorage { get; set; }
    [ObservableProperty] public partial IReadOnlyList<PveVolumeRow> Volumes { get; private set; } = [];
    [ObservableProperty] public partial PveVolumeRow? SelectedVolume { get; set; }
    [ObservableProperty] public partial IReadOnlyList<string> ContentKinds { get; private set; } = [AllContent];
    [ObservableProperty] public partial string ContentKind { get; set; } = AllContent;
    [ObservableProperty] public partial IReadOnlyList<PveDiskRow> Disks { get; private set; } = [];
    [ObservableProperty] public partial PveDiskRow? SelectedDisk { get; set; }
    /// <summary>A long action's progress (an upload's bytes), shown in the toolbar.</summary>
    [ObservableProperty] public partial string? Progress { get; private set; }

    partial void OnSelectedStorageChanged(PveStorageRow? value)
    {
        ContentKinds = value is null ? [AllContent] : [AllContent, .. (value.Storage.Content ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)];
        if (!ContentKinds.Contains(ContentKind)) ContentKind = AllContent;
        (Volumes, _contentStale) = ([], true);
        Soon();
    }

    partial void OnContentKindChanged(string value)
    {
        _contentStale = true;
        Soon();
    }

    async Task RefreshStorageAsync(PveClient client, bool all)
    {
        if (all || _contentStale || Storages.Count == 0)
        {
            var keep = SelectedStorage?.Name;
            Storages = [.. (await client.StoragesAsync(Node, CancellationToken.None)).OrderBy(x => x.Storage, StringComparer.Ordinal).Select(x => new PveStorageRow(x))];
            SelectedStorage = Storages.FirstOrDefault(r => r.Name == keep); // rows are records: an unchanged storage stays selected, its content as it is
        }
        if (SelectedStorage is not { } st || !(all || _contentStale)) return;
        _contentStale = false;
        var keepVolume = SelectedVolume?.Volume.VolId;
        Volumes = st.Storage.Active == 0 ? [] : [.. (await client.ContentAsync(Node, st.Name, ContentKind == AllContent ? null : ContentKind, CancellationToken.None))
            .OrderBy(v => v.Content, StringComparer.Ordinal).ThenByDescending(v => v.CTime).ThenBy(v => v.VolId, StringComparer.Ordinal).Select(v => new PveVolumeRow(v))];
        SelectedVolume = Volumes.FirstOrDefault(v => v.Volume.VolId == keepVolume);
    }

    async Task RefreshDisksAsync(PveClient client, bool all)
    {
        if (!(all || _disksStale || Disks.Count == 0)) return;
        _disksStale = false;
        var keep = SelectedDisk?.Name;
        Disks = [.. (await client.DisksAsync(Node, CancellationToken.None)).Select(d => new PveDiskRow(d))];
        SelectedDisk = Disks.FirstOrDefault(d => d.Name == keep);
    }

    PveStorageRow? StorageFor(string content) =>
        SelectedStorage is { } s && s.Storage.Holds(content) ? s : Storages.FirstOrDefault(x => x.Storage.Holds(content) && x.Storage.Active != 0);

    // ---- Content ----

    static readonly string[] Uploadable = ["iso", "vztmpl", "import"];

    static string ContentFor(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".iso" or ".img" => "iso",
        ".qcow2" or ".raw" or ".vmdk" or ".ova" => "import",
        _ => "vztmpl",
    };

    CancellationTokenSource? _upload;

    /// <summary>An upload runs: Cancel upload shows.</summary>
    [ObservableProperty] public partial bool IsUploading { get; private set; }

    /// <summary>Stops the running upload (Proxmox drops what arrived).</summary>
    [RelayCommand]
    void CancelUpload() => _upload?.Cancel();

    /// <summary>Upload an ISO, container template or disk image from this computer to the selected storage, with its progress; Cancel upload stops it.</summary>
    [RelayCommand]
    async Task Upload()
    {
        if (SelectedStorage is not { } st) return;
        var kinds = Uploadable.Where(st.Storage.Holds).ToArray();
        if (kinds.Length == 0)
        {
            _ = Ui.AlertAsync("Upload", $"{st.Name} holds no ISO images, container templates or images to import. Pick another storage, or add the content type in the Datacenter tab.");
            return;
        }
        if (await Ui.PickOpenFileAsync($"Upload to {st.Name}", "Images and templates|*.iso;*.img;*.tar.gz;*.tar.xz;*.tar.zst;*.qcow2;*.raw;*.vmdk;*.ova|All files|*.*") is not { } file) return;
        var guess = ContentFor(file);
        var form = new BrokerFormViewModel($"Upload {Path.GetFileName(file)}", "Upload", $"To {st.Name} on {Node}; Proxmox checks and moves it into place when it has arrived.")
        {
            BrokerField.Choice("Content", kinds, kinds.Contains(guess) ? guess : kinds[0], "iso: an installer; vztmpl: a container template; import: a disk image to import"),
            BrokerField.Text("SHA-256", "", "Optional: Proxmox verifies the file with it", mono: true),
        };
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (content, checksum) = (form.Value("Content"), form.Value("SHA-256").Trim());
        var total = new FileInfo(file).Length;
        var progress = new Progress<long>(sent => Progress = $"Uploading {Path.GetFileName(file)}: {RabbitTables.Size(sent)} of {RabbitTables.Size(total)} ({(total > 0 ? 100 * sent / total : 0)}%)");
        _contentStale = true;
        using var upload = _upload = new CancellationTokenSource();
        IsUploading = true;
        try
        {
            await RunAsync(null, "", $"Upload {Path.GetFileName(file)}", async (client, ct) =>
            {
                using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, upload.Token);
                string upid;
                try { upid = await client.UploadAsync(Node, st.Name, content, file, progress, both.Token, checksum); }
                catch (OperationCanceledException) when (upload.IsCancellationRequested)
                {
                    Ui.Notify("Upload cancelled", $"{Path.GetFileName(file)} wasn't uploaded to {st.Name}.", UiNotice.Info);
                    return null;
                }
                IsUploading = false; // the file is there: Proxmox's own task can't be cancelled from here
                Progress = $"Proxmox is checking {Path.GetFileName(file)}…";
                return upid;
            });
        }
        finally
        {
            (Progress, IsUploading, _upload) = (null, false, null);
        }
    }

    /// <summary>Proxmox downloads an ISO, container template or disk image to the selected storage itself.</summary>
    [RelayCommand]
    async Task DownloadUrl()
    {
        if (SelectedStorage is not { } st) return;
        var kinds = Uploadable.Where(st.Storage.Holds).ToArray();
        if (kinds.Length == 0)
        {
            _ = Ui.AlertAsync("Download from URL", $"{st.Name} holds no ISO images, container templates or images to import.");
            return;
        }
        var form = new BrokerFormViewModel($"Download to {st.Name}", "Download", "Proxmox fetches the file itself: nothing goes through this computer.")
        {
            BrokerField.Text("URL", "", "https://…/debian-13-netinst.iso", mono: true),
            BrokerField.Text("File name", "", "debian-13-netinst.iso", "Filled from the URL"),
            BrokerField.Choice("Content", kinds),
            BrokerField.Text("Checksum", "", "Optional", mono: true),
            BrokerField.Choice("Checksum algorithm", ["sha256", "sha512", "sha1", "md5"]),
            BrokerField.Check("Verify the server's certificate", true),
        };
        var lastName = "";
        form.Changed = f =>
        {
            if (!Uri.TryCreate(f.Value("URL").Trim(), UriKind.Absolute, out var uri) || f.Value("File name") != lastName) return;
            var name = Uri.UnescapeDataString(uri.Segments[^1]);
            if (name == "/") return;
            if (f.Value("Content") == "import" && name.EndsWith(".img", StringComparison.OrdinalIgnoreCase)) name = name[..^4] + ".qcow2";
            f["File name"].Value = lastName = name;
            if (kinds.Contains(ContentFor(name)) && f.Value("Content") != ContentFor(name)) f["Content"].Value = ContentFor(name);
        };
        form.Validate = f => !Uri.TryCreate(f.Value("URL").Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") ? "An http(s) URL."
            : f.Value("File name").Trim().Length == 0 ? "A file name." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (url, name, content) = (form.Value("URL").Trim(), form.Value("File name").Trim(), form.Value("Content"));
        var (sum, algorithm, verify) = (form.Value("Checksum").Trim(), form.Value("Checksum algorithm"), form.Checked("Verify the server's certificate"));
        _contentStale = true;
        Progress = $"Proxmox is downloading {name}…";
        try { await RunAsync(null, "", $"Download {name}", (client, ct) => client.DownloadUrlAsync(Node, st.Name, url, content, name, ct, sum, algorithm, verify)!); }
        finally { Progress = null; }
    }

    /// <summary>The container template catalogue: pick one, Proxmox downloads it to a storage that holds templates.</summary>
    [RelayCommand]
    async Task ContainerTemplates()
    {
        if (Session is not { } s) return;
        var storages = Storages.Where(x => x.Storage.Holds("vztmpl") && x.Storage.Active != 0).Select(x => x.Name).ToArray();
        if (storages.Length == 0)
        {
            _ = Ui.AlertAsync("Container templates", $"No storage of {Node} holds container templates (content vztmpl).");
            return;
        }
        PveAplTemplate[] catalogue;
        try { catalogue = await Proxmox.Client(s).AplInfoAsync(Node, CancellationToken.None); }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex))
        {
            _ = Ui.AlertAsync("Container templates", ex.Message);
            return;
        }
        if (catalogue.Length == 0)
        {
            _ = Ui.AlertAsync("Container templates", $"{Node} has no catalogue yet: run pveam update in its shell.");
            return;
        }
        var names = catalogue.Select(t => t.Template).ToArray();
        var form = new BrokerFormViewModel($"Container templates for {Node}", "Download", $"{catalogue.Length} templates in Proxmox's catalogue (pveam).")
        {
            BrokerField.Choice("Template", names, names.FirstOrDefault(n => n.StartsWith("debian-", StringComparison.Ordinal)), Describe(catalogue[0])),
            BrokerField.Choice("Storage", storages, StorageFor("vztmpl")?.Name),
        };
        form.Changed = f => f["Template"].Help = catalogue.FirstOrDefault(t => t.Template == f.Value("Template")) is { } t ? Describe(t) : null;
        form["Template"].Help = catalogue.FirstOrDefault(t => t.Template == form.Value("Template")) is { } first ? Describe(first) : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (template, storage) = (form.Value("Template"), form.Value("Storage"));
        _contentStale = true;
        await RunAsync(null, "", $"Download {template}", (client, ct) => client.DownloadTemplateAsync(Node, storage, template, ct)!);
    }

    static string Describe(PveAplTemplate t) => $"{t.Headline} ({t.Section}, {t.Os} {t.Version})".Replace("()", "", StringComparison.Ordinal);

    [RelayCommand]
    async Task EditVolume(PveVolumeRow? volume)
    {
        if ((volume ?? SelectedVolume) is not { IsBackup: true } v) return;
        var form = new BrokerFormViewModel($"Backup {v.Name}", "Save")
        {
            BrokerField.Multiline("Notes", v.Volume.Notes ?? ""),
            BrokerField.Check("Protected", v.Volume.Protected == 1, "A protected backup isn't pruned or deleted"),
        };
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (notes, protect) = (form.Value("Notes"), form.Checked("Protected"));
        _contentStale = true;
        await RunAsync(null, "", $"Backup {v.Name}", async (client, ct) =>
        {
            await client.UpdateVolumeAsync(Node, v.Volume.VolId, ct, notes == (v.Volume.Notes ?? "") ? null : notes, protect == (v.Volume.Protected == 1) ? null : protect);
            return null;
        });
    }

    [RelayCommand]
    async Task DeleteVolume(PveVolumeRow? volume)
    {
        if ((volume ?? SelectedVolume) is not { } v) return;
        if (v.Volume.Protected == 1)
        {
            _ = Ui.AlertAsync("Delete", $"{v.Name} is protected: edit it and remove the protection first.");
            return;
        }
        var guest = v.Volume.VmId is > 0 && v.Content is "images" or "rootdir" ? $" It is a disk of guest {v.Volume.VmId}: delete it there unless it is left over." : "";
        if (!await Ui.ConfirmAsync("Delete", $"Delete {v.Name} from {SelectedStorage?.Name}? This can't be undone.{guest}", "Delete", danger: true)) return;
        _contentStale = true;
        await RunAsync(null, "", $"Delete {v.Name}", (client, ct) => client.DeleteVolumeAsync(Node, v.Volume.VolId, ct));
    }

    // ---- Disks ----

    [RelayCommand]
    async Task Smart(PveDiskRow? disk)
    {
        if ((disk ?? SelectedDisk) is not { } d || Session is not { } s) return;
        try { await Ui.AlertAsync($"SMART of {d.Name}", await Proxmox.Client(s).SmartAsync(Node, d.Name, CancellationToken.None)); }
        catch (Exception ex) when (ex is ArgumentException || ProxmoxViewModel.IsNetworkError(ex)) { _ = Ui.AlertAsync("SMART", ex.Message); }
    }

    [RelayCommand]
    async Task WipeDisk(PveDiskRow? disk)
    {
        if ((disk ?? SelectedDisk) is not { } d) return;
        var form = new BrokerFormViewModel($"Wipe {d.Name}", "Wipe",
            $"Erases the partition table and file system signatures of {d.Name} ({d.Model}, {d.Size}, {d.Usage}) on {Node}. Everything on it is lost.")
        {
            BrokerField.Text("Type the disk to confirm", "", d.Name),
        };
        form.Validate = f => f.Value("Type the disk to confirm").Trim() == d.Name ? null : $"Type {d.Name} to wipe it.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        _disksStale = true;
        await RunAsync(null, "", $"Wipe {d.Name}", (client, ct) => client.WipeDiskAsync(Node, d.Name, ct)!);
    }

    [RelayCommand]
    async Task InitGpt(PveDiskRow? disk)
    {
        if ((disk ?? SelectedDisk) is not { Disk.IsFree: true } d) return;
        if (!await Ui.ConfirmAsync("Initialize with GPT", $"Write an empty GPT partition table to {d.Name}?", "Initialize")) return;
        _disksStale = true;
        await RunAsync(null, "", $"GPT on {d.Name}", (client, ct) => client.InitGptAsync(Node, d.Name, ct)!);
    }

    IReadOnlyList<string> FreeDisks => [.. Disks.Where(d => d.Disk.IsFree).Select(d => d.Name)];

    bool NoFreeDisk(string what)
    {
        if (FreeDisks.Count > 0) return false;
        _ = Ui.AlertAsync(what, $"{Node} has no free disk: wipe one first (Disks > Wipe).");
        return true;
    }

    static readonly string[] RaidLevels = ["single", "mirror", "raid10", "raidz", "raidz2", "raidz3"];

    [RelayCommand]
    async Task CreateZfs()
    {
        if (NoFreeDisk("New ZFS pool")) return;
        var form = new BrokerFormViewModel($"New ZFS pool on {Node}", "Create", "Pick the disks; they are erased.")
        {
            BrokerField.Text("Name", "tank"),
            BrokerField.Choice("RAID level", RaidLevels, FreeDisks.Count >= 2 ? "mirror" : "single", "mirror: 2+ disks; raid10: 4+; raidz: 3+; raidz2: 4+; raidz3: 5+"),
        };
        foreach (var disk in Disks.Where(d => d.Disk.IsFree)) form.Add(BrokerField.Check($"{disk.Name} · {disk.Model} · {disk.Size}", false));
        form.Add(BrokerField.Choice("Compression", ["on", "lz4", "zstd", "off"]));
        form.Add(BrokerField.Text("ashift", "12", help: "12 for 4K-sector disks (most)"));
        form.Add(BrokerField.Check("Add as storage", true));
        IReadOnlyList<string> Picked(BrokerFormViewModel f) => [.. Disks.Where(d => d.Disk.IsFree && f.Checked($"{d.Name} · {d.Model} · {d.Size}")).Select(d => d.Name)];
        form.Validate = f => !PoolName().IsMatch(f.Value("Name").Trim()) ? "A name of letters, digits, - and _, starting with a letter."
            : Picked(f).Count == 0 ? "Pick at least one disk."
            : f.Value("RAID level") switch { "mirror" => 2, "raid10" or "raidz2" => 4, "raidz" => 3, "raidz3" => 5, _ => 1 } is var min && Picked(f).Count < min ? $"{f.Value("RAID level")} needs at least {min} disks."
            : int.TryParse(f.Value("ashift"), out var a) && a is >= 9 and <= 16 ? null : "ashift: 9 to 16.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        var name = form.Value("Name").Trim();
        Dictionary<string, string> options = new()
        {
            ["raidlevel"] = form.Value("RAID level"), ["devices"] = string.Join(',', Picked(form)), ["compression"] = form.Value("Compression"), ["ashift"] = form.Value("ashift").Trim(),
        };
        await CreateOnDisksAsync("zfs", name, options, form.Checked("Add as storage"));
    }

    /// <summary>LVM, LVM-thin or a directory (ext4 / xfs) on one free disk.</summary>
    [RelayCommand]
    async Task CreateVolume(string? kind)
    {
        var what = kind switch { "lvm" => "LVM volume group", "lvmthin" => "LVM-thin pool", _ => "directory" };
        if (kind is null || NoFreeDisk($"New {what}")) return;
        var form = new BrokerFormViewModel($"New {what} on {Node}", "Create", "The disk is erased.")
        {
            BrokerField.Text("Name", kind == "directory" ? "data" : "vmdata"),
            BrokerField.Choice("Disk", FreeDisks),
        };
        if (kind == "directory") form.Add(BrokerField.Choice("File system", ["ext4", "xfs"]));
        form.Add(BrokerField.Check("Add as storage", true));
        form.Validate = f => PoolName().IsMatch(f.Value("Name").Trim()) ? null : "A name of letters, digits, - and _, starting with a letter.";
        if (await Ui.ShowDialogAsync(form) != true) return;
        Dictionary<string, string> options = new() { ["device"] = form.Value("Disk") };
        if (kind == "directory") options["filesystem"] = form.Value("File system");
        await CreateOnDisksAsync(kind, form.Value("Name").Trim(), options, form.Checked("Add as storage"));
    }

    async Task CreateOnDisksAsync(string kind, string name, Dictionary<string, string> options, bool addStorage)
    {
        _disksStale = _contentStale = true;
        await RunAsync(null, "", $"Create {name}", (client, ct) => client.CreateOnDisksAsync(Node, kind, name, options, addStorage, ct)!);
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z][A-Za-z0-9_-]{0,63}$")]
    private static partial System.Text.RegularExpressions.Regex PoolName();
}
