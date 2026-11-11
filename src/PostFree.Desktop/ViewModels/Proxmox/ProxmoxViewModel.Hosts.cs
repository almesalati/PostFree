using System.IO;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Proxmox;
using PostFree.Core.Ssh;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// Guests as hosts: Add to Hosts (a guest, or the selection's) and Sync all guests (a connection) create or update a host per guest in
/// the connection's hosts folder (made the first time). A synced host is found again by <see cref="HostModel.Source"/>; hosts made by
/// hand are never changed or deleted, and a synced host the user moved stays where it is.
/// </summary>
public sealed partial class ProxmoxViewModel
{
    /// <summary>The <see cref="HostModel.Source"/> of a guest's host: <c>pve:&lt;connection id&gt;:&lt;vmid&gt;</c>.</summary>
    public static string Marker(PveSession s, int vmId) => $"pve:{s.Connection.Id:N}:{vmId}";

    [RelayCommand]
    async Task AddToHosts(PveRow? row)
    {
        if (row is null) return;
        foreach (var group in Batch(row).Where(r => r is { IsGuest: true, IsTemplate: false, Session: not null }).GroupBy(r => r.Session!))
        {
            var guests = group.Select(r => r.Resource!).ToList();
            var found = await SyncHostsAsync(group.Key, guests);
            Ui.Notify("Added to Hosts", $"{guests.Count} guest(s) of {group.Key.Connection.Name}; {found} with an address.", UiNotice.Success);
        }
    }

    [RelayCommand]
    async Task SyncAllGuests(PveRow? row)
    {
        if (row?.Session is not { IsLoaded: true } s) return;
        var guests = s.Guests.Where(g => !g.IsTemplate).ToList();
        var found = await SyncHostsAsync(s, guests);
        Ui.Notify("Guests synced to Hosts", $"{guests.Count} guest(s) of {s.Connection.Name}; {found} with an address.", UiNotice.Success);
    }

    /// <summary>
    /// Creates or updates the hosts of <paramref name="guests"/>: name, address (when Proxmox knows one: the guest agent or the
    /// container), labels <c>pve</c> and <c>node:&lt;node&gt;</c>, the OS, remote desktop for Windows. One write, one commit. Returns how
    /// many guests had an address.
    /// </summary>
    public async Task<int> SyncHostsAsync(PveSession s, IReadOnlyList<PveResource> guests)
    {
        if (guests.Count == 0) return 0;
        PveClient client;
        try { client = Client(s); }
        catch (ArgumentException ex)
        {
            _ = Ui.AlertAsync("Hosts", ex.Message);
            return 0;
        }
        var infos = await Task.Run(() => GuestInfosAsync(client, guests));
        var hosts = Owner.Hosts;
        await hosts.WhenIdle;
        var tree = hosts.Tree;
        var conn = s.Connection;
        var folder = conn.HostsFolderId is { } fid ? tree.AllGroups().FirstOrDefault(g => g.Id == fid) : null;
        var newFolder = folder is null ? new HostGroup { Name = $"Proxmox {conn.Name}", Seq = tree.Root.Groups.Select(g => g.Seq).DefaultIfEmpty(-1).Max() + 1 } : null;
        var prefix = $"pve:{conn.Id:N}:";
        var existing = tree.AllHosts().Where(h => h.Source?.StartsWith(prefix, StringComparison.Ordinal) == true).GroupBy(h => h.Source!).ToDictionary(g => g.Key, g => g.First());
        var seq = (folder?.Hosts ?? []).Select(h => h.Seq).DefaultIfEmpty(-1).Max() + 1;
        var store = Owner.Store;
        var topDir = hosts.DirOf(null);
        await hosts.WriteAsync(() => store.WriteBatched(() =>
        {
            string dir;
            if (newFolder is not null)
            {
                store.Save(newFolder, topDir);
                dir = newFolder.Path;
            }
            else dir = folder!.Path;
            foreach (var info in infos)
            {
                var marker = Marker(s, info.Guest.VmId!.Value);
                var known = existing.GetValueOrDefault(marker);
                var host = known is null ? new HostModel { Source = marker, Seq = seq++, Address = "" } : HostsViewModel.Clone(known);
                Apply(host, info);
                store.Save(host, known is null ? dir : Path.GetDirectoryName(known.Path)!);
            }
        }), guests.Count == 1 ? $"Sync Proxmox guest {guests[0].Name} to hosts" : $"Sync {guests.Count} Proxmox guests to hosts");
        if (newFolder is not null)
        {
            var copy = Clone(conn);
            copy.HostsFolderId = newFolder.Id;
            await SaveAsync(copy);
        }
        return infos.Count(i => i.Address is not null);
    }

    /// <summary>A guest's OS and address for its host.</summary>
    sealed record GuestInfo(PveResource Guest, HostOs? Os, string? Address);

    /// <summary>On the pool: each guest's config (its OS type) and, for running ones, its address; eight at a time.</summary>
    static async Task<List<GuestInfo>> GuestInfosAsync(PveClient client, IReadOnlyList<PveResource> guests)
    {
        using var limit = new SemaphoreSlim(8);
        var tasks = guests.Select(async g =>
        {
            await limit.WaitAsync().ConfigureAwait(false);
            try
            {
                HostOs? os = null;
                string? address = null;
                try { os = (await client.ConfigAsync(g.Guest, CancellationToken.None).ConfigureAwait(false)).Os; }
                catch (Exception ex) when (IsNetworkError(ex)) { }
                if (g.Status == "running")
                    try { address = (await client.GuestAddressAsync(g.Guest, CancellationToken.None).ConfigureAwait(false))?.ToString(); }
                    catch (Exception ex) when (IsNetworkError(ex)) { }
                return new GuestInfo(g, os, address);
            }
            finally { limit.Release(); }
        });
        return [.. await Task.WhenAll(tasks).ConfigureAwait(false)];
    }

    static void Apply(HostModel host, GuestInfo info)
    {
        var g = info.Guest;
        host.Name = string.IsNullOrEmpty(g.Name) ? $"{g.VmId}" : g.Name;
        if (info.Address is { } address) host.Address = address;
        else if (host.Address.Length == 0) host.Address = host.Name; // until Proxmox sees an address: the name, for DNS
        host.Labels = [.. host.Labels.Where(l => l != "pve" && !l.StartsWith("node:", StringComparison.Ordinal)), "pve", $"node:{g.Node}"];
        if (info.Os is { } os) host.Os = os;
        if (host.Os == HostOs.Windows)
        {
            host.Protocols.Rdp ??= new RdpSettings();
            if (host.Path.Length == 0) host.Protocols.Ssh = false; // a new Windows host: remote desktop only
        }
        host.Description ??= $"Proxmox {(g.Type == "lxc" ? "container" : "virtual machine")} {g.VmId}";
    }
}
