using System.IO;
using System.Text.Json;
using PostFree.Core.Rdp;
using PostFree.Core.Storage;

namespace PostFree.Desktop.ViewModels;

/// <summary>Remote desktop: the entry point (<see cref="OpenRemoteDesktopAsync"/>), recent targets and saved passwords (local state only).</summary>
public sealed partial class WorkspaceViewModel
{
    /// <summary>Local-state scope of the remote desktop entries: "recent" (targets, no passwords) and "password:&lt;key&gt;" (secrets).</summary>
    static readonly Guid RdpScope = new("8f0c6c3e-2a51-4d7e-9b1f-5f1d0e7a3d01");
    const int MaxRecentRdp = 10;

    /// <summary>
    /// Opens a remote desktop session: on Windows a session tab (the open one for the same target, if it is still connected), on
    /// macOS and Linux the installed client (an alert says when there is none or it failed). <paramref name="password"/> is used for
    /// this session only; <see cref="SaveRdpPassword"/> keeps one. The target joins the recent list unless <paramref name="remember"/>
    /// is false (a saved host's session through a tunnel: its address is the tunnel's).
    /// </summary>
    public async Task<RdpTabViewModel?> OpenRemoteDesktopAsync(RdpSettings settings, string? password, bool remember = true)
    {
        if (settings.Validate() is { } invalid)
        {
            await Ui.AlertAsync("Remote desktop", invalid);
            return null;
        }
        if (remember) RememberRdp(settings);
        if (OperatingSystem.IsWindows())
        {
            var tab = Tabs.OfType<RdpTabViewModel>().FirstOrDefault(t => t.Settings.Key == settings.Key);
            if (tab is { CanConnect: true })
            {
                Tabs.Remove(tab); // a finished session: the new options and password replace it
                tab = null;
            }
            if (tab is null) Tabs.Add(tab = new RdpTabViewModel(this, settings, password));
            SelectedTab = tab;
            return tab;
        }
        var error = await RdpLauncher.LaunchAsync(settings, password, Path.Combine(Store.LocalPath, "temp", "rdp"));
        if (error is not null) await Ui.AlertAsync("Remote desktop", error);
        return null;
    }

    /// <summary>Recent targets, most recent first.</summary>
    public IReadOnlyList<RdpSettings> RecentRdp()
    {
        if (!State.CurrentValues(RdpScope).TryGetValue("recent", out var json)) return [];
        try { return JsonSerializer.Deserialize<List<RdpSettings>>(json, WorkspaceStore.Json) ?? []; }
        catch (JsonException) { return []; }
    }

    void RememberRdp(RdpSettings settings)
    {
        List<RdpSettings> recent = [settings, .. RecentRdp().Where(r => r.Key != settings.Key).Take(MaxRecentRdp - 1)];
        State.Set(RdpScope, "recent", JsonSerializer.Serialize(recent, WorkspaceStore.Json));
        SaveState();
    }

    /// <summary>The password saved for the target, or null.</summary>
    public string? RdpPassword(RdpSettings settings) => State.CurrentValues(RdpScope).GetValueOrDefault("password:" + settings.Key);

    /// <summary>Keeps (or, with null / empty, forgets) the target's password in local state, protected by the OS keyring.</summary>
    public void SaveRdpPassword(RdpSettings settings, string? password)
    {
        if (string.IsNullOrEmpty(password)) State.Remove(RdpScope, "password:" + settings.Key);
        else State.Set(RdpScope, "password:" + settings.Key, password, secret: true);
        SaveState();
    }
}
