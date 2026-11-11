using System.Text;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Proxmox;
using PostFree.Core.Ssh;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// The cloud-init builder's profiles (workspace files under proxmox/cloud-init/, shared through git): new, open in the builder tab,
/// save, delete, and apply to a VM. Applying writes the profile's cloud-config as a snippet on the VM's node (over the node's SSH
/// host: the API can't write snippets), points the VM's custom user-data (<c>cicustom</c>) at it, and adds a cloud-init drive when
/// it has none.
/// </summary>
public sealed partial class ProxmoxViewModel
{
    /// <summary>The profiles at the last read of proxmox/.</summary>
    public IReadOnlyList<PveCloudProfile> Profiles => List.Profiles;

    public PveCloudProfile? Profile(Guid id) => List.Profiles.FirstOrDefault(p => p.Id == id);

    /// <summary>A new profile (your SSH keys, the guest agent, package updates), saved, then open in the builder.</summary>
    [RelayCommand]
    async Task NewCloudProfile()
    {
        var name = "New profile";
        for (var i = 2; Profiles.Any(p => p.Name == name); i++) name = $"New profile {i}";
        var keys = await Task.Run(LocalSshKeys.Read);
        var profile = new PveCloudProfile { Name = name, SshKeys = [.. keys.Split('\n', StringSplitOptions.RemoveEmptyEntries)] };
        await SaveProfileAsync(profile);
        OpenCloudProfile(Profile(profile.Id));
    }

    /// <summary>The builder tab of a profile (one per profile).</summary>
    [RelayCommand]
    public void OpenCloudProfile(PveCloudProfile? profile)
    {
        if (profile is null) return;
        var tab = Owner.Tabs.OfType<PveCloudProfileTabViewModel>().FirstOrDefault(t => t.ProfileId == profile.Id);
        if (tab is null) Owner.Tabs.Add(tab = new PveCloudProfileTabViewModel(Owner, profile));
        Owner.SelectedTab = tab;
    }

    internal Task SaveProfileAsync(PveCloudProfile profile) =>
        Track(Locked(() => Task.Run(() => Owner.Store.Save(profile)), $"Save cloud-init profile {profile.Name}"));

    internal async Task<bool> DeleteProfileAsync(PveCloudProfile profile)
    {
        if (!await Ui.ConfirmAsync("Delete profile", $"Delete the cloud-init profile \"{profile.Name}\"? VMs it was applied to keep their snippet.", "Delete", danger: true)) return false;
        var path = profile.Path;
        await Track(Locked(() => Task.Run(() => Owner.Store.DeleteProxmox(path)), $"Delete cloud-init profile {profile.Name}"));
        return true;
    }

    /// <summary>Every VM and VM template of the connections read so far: "homelab / web (100)".</summary>
    internal IReadOnlyList<(string Label, PveSession Session, PveRow Row)> Vms() =>
        [.. _sessions.Values.SelectMany(s => s.GuestRows.Values.Where(r => r.Resource?.Type == "qemu").Select(r => ($"{s.Connection.Name} / {r.Name} ({r.VmId})", s, r)))
            .OrderBy(x => x.Item1, StringComparer.Ordinal)];

    /// <summary>Apply to VM… from the builder: pick the VM, then <see cref="ApplyProfileAsync"/>.</summary>
    internal async Task ApplyProfileToAnyAsync(PveCloudProfile profile)
    {
        var vms = Vms();
        if (vms.Count == 0)
        {
            _ = Ui.AlertAsync("Apply profile", "No virtual machine yet: connect to a Proxmox connection in the Proxmox VE pane first.");
            return;
        }
        var form = new BrokerFormViewModel($"Apply {profile.Name}", "Next") { BrokerField.Choice("Virtual machine", [.. vms.Select(v => v.Label)]) };
        if (await Ui.ShowDialogAsync(form) != true) return;
        var (_, s, row) = vms.First(v => v.Label == form.Value("Virtual machine"));
        await ApplyProfileAsync(profile, s, row);
    }

    /// <summary>
    /// Applies <paramref name="profile"/> to a VM: its cloud-config is written to a snippets storage of the VM's node (through the
    /// node's SSH host; <c>pvesm path</c> says where), the VM's <c>cicustom</c> user-data points at it, a cloud-init drive is added
    /// when it has none (on its boot disk's storage), and the drive is written again.
    /// </summary>
    public async Task<bool> ApplyProfileAsync(PveCloudProfile profile, PveSession s, PveRow row)
    {
        if (row is not { IsGuest: true, Resource: { Type: "qemu", Node: { } node } }) return false;
        var (yaml, error) = PveCloudConfig.Yaml(profile);
        if (error is not null)
        {
            _ = Ui.AlertAsync("Apply profile", $"{profile.Name}: {error}");
            return false;
        }
        if (NodeHost(s, node) is not { } host)
        {
            if (await Ui.ConfirmAsync("No SSH host for this node", $"Proxmox's API can't write snippet files, so the profile goes to {node} over SSH. Pick the node's SSH host (root) in the connection's settings.", "Edit connection…"))
                await Edit(_rows.GetValueOrDefault($"c:{s.Connection.Id}"));
            return false;
        }
        string[] storages;
        PveGuestConfig config;
        SshTarget target;
        try
        {
            var client = Client(s);
            storages = [.. (await client.StoragesAsync(node, CancellationToken.None, "snippets")).Where(x => x.Active != 0).Select(x => x.Storage)];
            config = await client.ConfigAsync(row.Guest, CancellationToken.None);
            target = Owner.Hosts.Target(host);
        }
        catch (Exception ex) when (ex is ArgumentException || IsNetworkError(ex))
        {
            _ = Ui.AlertAsync("Apply profile", ex.Message);
            return false;
        }
        if (storages.Length == 0)
        {
            _ = Ui.AlertAsync("Apply profile", $"No storage of {node} holds snippets. Add the Snippets content to one (its connection's Datacenter tab > Storage > Edit, Content: add snippets), then apply again.");
            return false;
        }
        var drive = PveCloudInit.DriveOf(config.All);
        var form = new BrokerFormViewModel($"Apply {profile.Name} to {row.Name}", "Apply",
            $"Writes {profile.SnippetName} on {node} over SSH ({host.Name}) and makes it {row.Name}'s user-data. Proxmox's own cloud-init user, password and SSH keys then don't apply; its network settings still do. Most images run cloud-init on their first boot only."
            + (drive is null ? " The VM has no cloud-init drive: one is added." : ""))
        {
            BrokerField.Choice("Snippets storage", storages),
        };
        if (await Ui.ShowDialogAsync(form) != true) return false;
        var volume = $"{form.Value("Snippets storage")}:snippets/{profile.SnippetName}";
        var data = Encoding.UTF8.GetBytes(yaml);
        var connections = Owner.Hosts.Connections;
        var ok = await RunTaskAsync(s, row, "Applying profile…", $"Apply {profile.Name} to {row.Name}", async (client, ct) =>
        {
            var where = await connections.RunAsync(target, $"p=$(pvesm path '{volume}') && mkdir -p \"$(dirname \"$p\")\" && printf %s \"$p\"", ct);
            if (!where.Succeeded || where.Output.Trim() is not { Length: > 0 } path)
                throw new InvalidOperationException($"pvesm path on {node} failed: {(where.Error.Trim() is { Length: > 0 } e ? e : $"exit {where.ExitCode}")}. The node's SSH user needs root.");
            using (var files = new SftpRemoteFiles(await connections.OpenSftpAsync(target, ct)))
                await RemoteText.WriteAtomicAsync(files, path.Trim(), data, Convert.ToInt32("644", 8), ct);
            Dictionary<string, string> set = new() { ["cicustom"] = PveCloudConfig.WithUser(config.All.GetValueOrDefault("cicustom"), volume)! };
            if (drive is null && PveCloudInit.BootDisk(config.All) is { } boot && config.All[boot].Split(':')[0] is { Length: > 0 } diskStorage)
                set[PveCloudInit.FreeDriveSlot(config.All)] = $"{diskStorage}:cloudinit";
            await client.UpdateConfigAsync(row.Guest, new() { Other = set, Digest = config.Digest }, ct);
            if (drive is not null) await client.RegenerateCloudInitAsync(row.Guest, ct);
            return null;
        });
        if (ok) Ui.Notify("Profile applied", $"{profile.Name} is {row.Name}'s user-data ({volume}).", UiNotice.Success);
        return ok;
    }

    /// <summary>Takes the custom user-data off a VM (Proxmox's own cloud-init settings apply again); the snippet file stays.</summary>
    public async Task<bool> DetachProfileAsync(PveSession s, PveRow row, PveGuestConfig config)
    {
        if (PveCloudConfig.UserOf(config.All.GetValueOrDefault("cicustom")) is not { } volume) return false;
        if (!await Ui.ConfirmAsync("Detach profile", $"Stop using {volume} as {row.Name}'s user-data? Proxmox's own cloud-init settings apply again; the snippet file stays.", "Detach")) return false;
        var rest = PveCloudConfig.WithUser(config.All.GetValueOrDefault("cicustom"), null);
        return await RunTaskAsync(s, row, "Detaching…", $"Detach profile from {row.Name}", async (client, ct) =>
        {
            await client.UpdateConfigAsync(row.Guest, rest is null ? new() { Delete = ["cicustom"], Digest = config.Digest } : new() { Other = new Dictionary<string, string> { ["cicustom"] = rest }, Digest = config.Digest }, ct);
            return null;
        });
    }
}
