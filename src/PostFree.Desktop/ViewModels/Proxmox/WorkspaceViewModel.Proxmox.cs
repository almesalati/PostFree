using System.Globalization;

namespace PostFree.Desktop.ViewModels;

/// <summary>The workspace's Proxmox VE connections (<see cref="ProxmoxViewModel"/>) and their details tabs.</summary>
public sealed partial class WorkspaceViewModel
{
    ProxmoxViewModel? _proxmox;

    public ProxmoxViewModel Proxmox => _proxmox ??= new(this);

    /// <summary>Constructor: reads proxmox/ on the pool.</summary>
    void StartProxmox() => _ = Proxmox.ReloadAsync();

    /// <summary>A remote change, delete (<paramref name="content"/> null) or move of a file under proxmox/; false when it isn't one.</summary>
    bool ApplyRemoteProxmox(string path, string? content, string? movedTo = null) => Store.IsProxmoxPath(path) && Proxmox.ApplyRemote(path, content, movedTo);

    // Details tabs: the connection by id, the guest's id or the node in the draft, and the title, which is only known again after a poll.
    static SessionTab? CaptureProxmoxTab(TabViewModel tab)
    {
        (string Kind, string Target)? saved = tab switch
        {
            PveGuestTabViewModel g => ("pve-guest", g.VmId.ToString(CultureInfo.InvariantCulture)),
            PveNodeTabViewModel n => ("pve-node", n.Node),
            PveClusterTabViewModel => ("pve-cluster", ""),
            PveTopologyTabViewModel => ("pve-map", ""),
            PbsTabViewModel => ("pve-backup", ""),
            _ => null,
        };
        return saved is { } s ? new(s.Kind, null, ((PveTabBase)tab).ConnectionId, tab.SubTab, $"{s.Target}{Unit}{tab.Title}", null, null, null) : null;
    }

    /// <summary>A details tab on its saved section; it reads its connection once shown (<see cref="PveTabBase"/> waits for the connections).</summary>
    TabViewModel? RestoreProxmoxTab(SessionTab saved)
    {
        if (saved.ParentId is not { } id || saved.Draft?.Split(Unit) is not [var target, var title]) return null;
        PveTabBase? tab = saved.Kind switch
        {
            "pve-guest" when int.TryParse(target, CultureInfo.InvariantCulture, out var vmId) => new PveGuestTabViewModel(this, id, vmId),
            "pve-node" => new PveNodeTabViewModel(this, id, target),
            "pve-cluster" => new PveClusterTabViewModel(this, id),
            "pve-map" => new PveTopologyTabViewModel(this, id),
            "pve-backup" => new PbsTabViewModel(this, id),
            _ => null,
        };
        if (tab is not null) (tab.Title, tab.SubTab) = (title, saved.SubTab);
        return tab;
    }
}
