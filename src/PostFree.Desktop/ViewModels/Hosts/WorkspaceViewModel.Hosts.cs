namespace PostFree.Desktop.ViewModels;

/// <summary>The workspace's remote hosts (<see cref="HostsViewModel"/>): folders, hosts, SSH connections and tunnels.</summary>
public sealed partial class WorkspaceViewModel
{
    HostsViewModel? _hosts;

    public HostsViewModel Hosts => _hosts ??= new(this);

    /// <summary>Constructor: reads hosts/ on the pool.</summary>
    void StartHosts() => _ = Hosts.ReloadAsync();

    /// <summary>A remote change, delete (<paramref name="content"/> null) or move of a file under hosts/; false when it isn't one.</summary>
    bool ApplyRemoteHosts(string path, string? content, string? movedTo = null) =>
        Store.IsHostsPath(path) && Hosts.ApplyRemote(path, content, movedTo);

    /// <summary>Close: tunnels and SSH connections end (off the UI thread).</summary>
    Task CloseHosts() => _hosts?.CloseAsync() ?? Task.CompletedTask;
}
