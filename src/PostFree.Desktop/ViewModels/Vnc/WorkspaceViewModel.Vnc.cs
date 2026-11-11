using PostFree.Core.Vnc;

namespace PostFree.Desktop.ViewModels;

/// <summary>VNC consoles: any number of tabs, each with its own connection.</summary>
public sealed partial class WorkspaceViewModel
{
    /// <summary>
    /// Opens, selects and connects a VNC tab titled <paramref name="name"/>. <paramref name="target"/> is called on the UI thread at
    /// every connect and reconnect (it may await, e.g. to ask an API for a fresh one-time ticket); what it throws shows in the tab.
    /// With a <paramref name="key"/> (a VM's id), the open tab with the same key is selected instead, and reconnects if it has ended.
    /// </summary>
    public VncTabViewModel OpenVnc(string name, Func<CancellationToken, Task<VncTarget>> target, string? key = null)
    {
        if (key is not null && Tabs.OfType<VncTabViewModel>().FirstOrDefault(t => t.Key == key) is { } open)
        {
            SelectedTab = open;
            if (open.CanReconnect) _ = open.Reconnect();
            return open;
        }
        var tab = new VncTabViewModel(this, name, target, key);
        Tabs.Add(tab);
        SelectedTab = tab;
        _ = tab.Reconnect();
        return tab;
    }
}
