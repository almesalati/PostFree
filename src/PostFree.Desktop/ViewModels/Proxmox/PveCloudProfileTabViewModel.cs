using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Proxmox;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>A file the profile writes, as the builder edits it.</summary>
public sealed partial class PveCloudFileRow : ObservableObject
{
    [ObservableProperty] public partial string Path { get; set; } = "";
    [ObservableProperty] public partial string Content { get; set; } = "";
    [ObservableProperty] public partial string Permissions { get; set; } = "0644";
    [ObservableProperty] public partial string Owner { get; set; } = "";
}

/// <summary>
/// The cloud-init builder: one profile's settings as plain fields (user, keys, packages, guest agent, SSH, files, commands, reboot,
/// extra YAML) with the cloud-config it makes beside them, live. Ctrl+S saves the profile (a workspace file); Apply to VM writes it
/// to a VM (<see cref="ProxmoxViewModel.ApplyProfileAsync"/>).
/// </summary>
// NOTE: a teammate's change to the open profile (sync) isn't loaded into the tab; reopening it shows it. The upgrade is a
// WorkspaceChanged for profiles from ProxmoxViewModel's reload, which the tab takes as Reload / conflict like item tabs.
public sealed partial class PveCloudProfileTabViewModel : TabViewModel
{
    static readonly HashSet<string> ModelProperties =
    [
        nameof(ProfileName), nameof(Timezone), nameof(Locale), nameof(User), nameof(Sudo), nameof(Shell), nameof(Groups), nameof(SshKeys),
        nameof(PackageUpdate), nameof(PackageUpgrade), nameof(Packages), nameof(GuestAgent), nameof(SshPasswordAuth), nameof(DisableRoot),
        nameof(RunCmd), nameof(Reboot), nameof(Extra),
    ];

    bool _previewQueued;

    public PveCloudProfileTabViewModel(WorkspaceViewModel owner, PveCloudProfile profile) : base(owner)
    {
        ProfileId = profile.Id;
        Files.CollectionChanged += (_, e) =>
        {
            foreach (PveCloudFileRow row in e.NewItems ?? Array.Empty<PveCloudFileRow>()) row.PropertyChanged += (_, _) => Edited();
            Edited();
        };
        LoadFields(profile);
        Title = profile.Name;
        UpdatePreview();
    }

    public Guid ProfileId { get; }
    ProxmoxViewModel Proxmox => Owner.Proxmox;
    PveCloudProfile? Saved => Proxmox.Profile(ProfileId);

    [ObservableProperty] public partial string ProfileName { get; set; } = "";
    [ObservableProperty] public partial string Timezone { get; set; } = "";
    [ObservableProperty] public partial string Locale { get; set; } = "";
    [ObservableProperty] public partial string User { get; set; } = "";
    [ObservableProperty] public partial bool Sudo { get; set; }
    [ObservableProperty] public partial string Shell { get; set; } = "";
    [ObservableProperty] public partial string Groups { get; set; } = "";
    /// <summary>One per line.</summary>
    [ObservableProperty] public partial string SshKeys { get; set; } = "";
    [ObservableProperty] public partial bool PackageUpdate { get; set; }
    [ObservableProperty] public partial bool PackageUpgrade { get; set; }
    /// <summary>Separated by spaces, commas or lines.</summary>
    [ObservableProperty] public partial string Packages { get; set; } = "";
    [ObservableProperty] public partial bool GuestAgent { get; set; }
    [ObservableProperty] public partial bool SshPasswordAuth { get; set; }
    [ObservableProperty] public partial bool DisableRoot { get; set; }
    public ObservableCollection<PveCloudFileRow> Files { get; } = [];
    /// <summary>One command per line.</summary>
    [ObservableProperty] public partial string RunCmd { get; set; } = "";
    [ObservableProperty] public partial bool Reboot { get; set; }
    [ObservableProperty] public partial string Extra { get; set; } = "";

    [ObservableProperty] public partial string Preview { get; private set; } = "";
    [ObservableProperty] public partial string? PreviewError { get; private set; }

    public IReadOnlyList<string> Timezones { get; } = ["", "UTC", "Europe/London", "Europe/Berlin", "Europe/Paris", "Africa/Tripoli", "Africa/Cairo", "Asia/Dubai", "Asia/Kolkata",
        "Asia/Singapore", "Asia/Tokyo", "Australia/Sydney", "America/New_York", "America/Chicago", "America/Denver", "America/Los_Angeles", "America/Sao_Paulo"];

    protected override bool IsModelProperty(string? name) => name is not null && ModelProperties.Contains(name);

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (IsModelProperty(e.PropertyName)) QueuePreview();
        if (e.PropertyName == nameof(ProfileName) && ProfileName.Trim().Length > 0) Title = ProfileName.Trim();
    }

    void Edited()
    {
        MarkDirty();
        QueuePreview();
    }

    /// <summary>The preview follows the typing once per burst (a background post), not per keystroke.</summary>
    void QueuePreview()
    {
        if (_previewQueued) return;
        _previewQueued = true;
        Ui.Post(() =>
        {
            _previewQueued = false;
            UpdatePreview();
        }, UiPriority.Background);
    }

    void UpdatePreview() => (Preview, PreviewError) = PveCloudConfig.Yaml((PveCloudProfile)SnapshotModel());

    static List<string> Lines(string text) => [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    static string? Blank(string text) => text.Trim() is { Length: > 0 } t ? t : null;

    protected override object SnapshotModel()
    {
        var saved = Saved; // a blank name keeps the saved one
        return new PveCloudProfile
        {
            Id = ProfileId, Name = Blank(ProfileName) ?? saved?.Name ?? "Profile", Timezone = Blank(Timezone), Locale = Blank(Locale), User = Blank(User), Sudo = Sudo, Shell = Blank(Shell),
            Groups = Blank(Groups), SshKeys = Lines(SshKeys), PackageUpdate = PackageUpdate, PackageUpgrade = PackageUpgrade,
            Packages = [.. Packages.Split([' ', ',', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries)], GuestAgent = GuestAgent,
            SshPasswordAuth = SshPasswordAuth, DisableRoot = DisableRoot,
            Files = [.. Files.Select(f => new PveCloudFile { Path = f.Path.Trim(), Content = f.Content, Permissions = Blank(f.Permissions), Owner = Blank(f.Owner) })],
            RunCmd = Lines(RunCmd), Reboot = Reboot, Extra = Blank(Extra), Seq = saved?.Seq ?? 0, Path = saved?.Path ?? "",
        };
    }

    protected override void Fill(object source)
    {
        var p = (PveCloudProfile)source;
        (ProfileName, Timezone, Locale, User, Sudo, Shell, Groups) = (p.Name, p.Timezone ?? "", p.Locale ?? "", p.User ?? "", p.Sudo, p.Shell ?? "", p.Groups ?? "");
        (SshKeys, PackageUpdate, PackageUpgrade, Packages, GuestAgent) = (string.Join('\n', p.SshKeys), p.PackageUpdate, p.PackageUpgrade, string.Join(' ', p.Packages), p.GuestAgent);
        (SshPasswordAuth, DisableRoot, RunCmd, Reboot, Extra) = (p.SshPasswordAuth, p.DisableRoot, string.Join('\n', p.RunCmd), p.Reboot, p.Extra ?? "");
        Files.Clear();
        foreach (var f in p.Files) Files.Add(new() { Path = f.Path, Content = f.Content, Permissions = f.Permissions ?? "", Owner = f.Owner ?? "" });
    }

    protected override object ParseDraft(string json) => JsonSerializer.Deserialize<PveCloudProfile>(json, WorkspaceStore.Json)!;

    protected override void SaveCore() => _ = SaveAsync();

    async Task<bool> SaveAsync() // true: written
    {
        await Proxmox.SaveProfileAsync((PveCloudProfile)SnapshotModel());
        return true;
    }

    [RelayCommand]
    void AddFile() => Files.Add(new() { Path = "/etc/", Content = "" });

    [RelayCommand]
    void RemoveFile(PveCloudFileRow? row)
    {
        if (row is not null) Files.Remove(row);
    }

    /// <summary>Adds this computer's SSH public keys (~/.ssh/*.pub) that aren't there yet.</summary>
    [RelayCommand]
    async Task AddMyKeys()
    {
        var mine = Lines(await Task.Run(LocalSshKeys.Read));
        var have = Lines(SshKeys);
        var add = mine.Where(k => !have.Contains(k)).ToList();
        if (add.Count == 0)
        {
            _ = Ui.AlertAsync("Add my keys", mine.Count == 0 ? "No public key in ~/.ssh (*.pub)." : "Your keys are there already.");
            return;
        }
        SshKeys = string.Join('\n', have.Concat(add));
    }

    [RelayCommand]
    Task CopyPreview() => Ui.CopyTextAsync(Preview);

    /// <summary>Saves (when changed), then applies the profile to a VM.</summary>
    [RelayCommand]
    async Task ApplyToVm()
    {
        if (PreviewError is { } error)
        {
            _ = Ui.AlertAsync("Apply to VM", error);
            return;
        }
        if (IsDirty)
        {
            if (!await SaveAsync()) return;
            IsDirty = false;
        }
        if (Saved is { } p) await Proxmox.ApplyProfileToAnyAsync(p);
    }

    [RelayCommand]
    async Task DeleteProfile()
    {
        if (Saved is not { } p) return;
        if (await Proxmox.DeleteProfileAsync(p)) Owner.Tabs.Remove(this);
    }
}
