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
}
