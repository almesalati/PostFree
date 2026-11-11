using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Vnc;

namespace PostFree.Desktop.ViewModels;

/// <summary>Tools → VNC viewer…: an address and a password, then <see cref="WorkspaceViewModel.OpenVnc"/>.</summary>
public sealed partial class MainViewModel
{
    // NOTE: quick connect keeps nothing (no recent list, no saved password); add them to local state, as remote desktop does, when
    // VNC targets are used often outside of the consoles other panes open.
    [RelayCommand]
    async Task VncViewer()
    {
        if (Workspace is not { } ws) return;
        var form = new BrokerFormViewModel("VNC viewer", "Connect", "The screen opens in a tab. Nothing is saved: the password stays in memory until the tab closes.");
        form.Add(BrokerField.Text("Address", "", "host, host:5901, host:1 (display) or wss://host/websockify", mono: true));
        form.Add(BrokerField.Password("Password", "", "Empty when the server asks for none"));
        form.Validate = f => VncTarget.Parse(f.Value("Address")) is null ? "Type a host, host:port or a ws:// or wss:// URL." : null;
        if (await Ui.ShowDialogAsync(form) != true) return;
        var password = form.Value("Password");
        var target = VncTarget.Parse(form.Value("Address"), password.Length > 0 ? password : null)!;
        var name = target.ToString();
        ws.OpenVnc(name, _ => Task.FromResult(target), key: "vnc:" + name);
    }
}
