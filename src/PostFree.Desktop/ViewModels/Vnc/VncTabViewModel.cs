using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Vnc;

namespace PostFree.Desktop.ViewModels;

public enum VncState { Connecting, Connected, AuthFailed, Disconnected }

/// <summary>
/// A VNC console tab (<see cref="WorkspaceViewModel.OpenVnc"/>): a <see cref="VncClient"/> to the target its factory returns, asked
/// again on every connect so single-use tickets (Proxmox's vncproxy) are always fresh. A dropped connection or a refused password
/// shows in the tab with Reconnect, never as a dialog. Not saved and not restored with the session.
/// </summary>
public sealed partial class VncTabViewModel : TabViewModel
{
    readonly Func<CancellationToken, Task<VncTarget>> _target;
    CancellationTokenSource? _connecting;
    VncClient? _attempt; // the client of the latest connect, before and after it is Client
    string? _clipboard; // the text last exchanged, so it isn't sent back
    bool _closed;

    public VncTabViewModel(WorkspaceViewModel owner, string name, Func<CancellationToken, Task<VncTarget>> target, string? key = null) : base(owner)
    {
        (Name, Key, Title, _target) = (name, key, name, target);
        Status = $"Connecting to {name}…";
        ScaleToFit = true;
    }

    public string Name { get; }

    /// <summary>What the caller identifies the console by (a VM): <see cref="WorkspaceViewModel.OpenVnc"/> selects the open tab with it.</summary>
    public string? Key { get; }

    /// <summary>The live connection the view draws and sends input to; null while connecting or after it ended.</summary>
    [ObservableProperty] public partial VncClient? Client { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected), nameof(IsConnecting), nameof(ShowsOverlay), nameof(CanReconnect))]
    public partial VncState State { get; private set; }

    [ObservableProperty] public partial string Status { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }

    /// <summary>Fit the screen to the tab (keeps the aspect), or show it 1:1 with scroll bars.</summary>
    [ObservableProperty] public partial bool ScaleToFit { get; set; }

    /// <summary>Text copied on either side reaches the other (off by default).</summary>
    [ObservableProperty] public partial bool ShareClipboard { get; set; }

    public bool IsConnected => State == VncState.Connected;
    public bool IsConnecting => State == VncState.Connecting;
    public bool ShowsOverlay => State != VncState.Connected;
    public bool CanReconnect => State is VncState.AuthFailed or VncState.Disconnected;

    /// <summary>Connects (again): a fresh target from the factory, a new client; the previous one is closed first.</summary>
    [RelayCommand]
    public async Task Reconnect()
    {
        if (_closed) return;
        _connecting?.Cancel();
        Drop();
        var cts = _connecting = new CancellationTokenSource();
        (State, Error, Status) = (VncState.Connecting, null, $"Connecting to {Name}…");
        var client = _attempt = new VncClient();
        client.Disconnected += e => Ui.Post(() =>
        {
            if (_attempt != client) return;
            Drop();
            (State, Error, Status) = (VncState.Disconnected, e.Message, "Disconnected");
        });
        client.ClipboardReceived += text => Ui.Post(() =>
        {
            if (!ShareClipboard || _attempt != client) return;
            _clipboard = text;
            _ = Ui.CopyTextAsync(text);
        });
        try
        {
            var target = await _target(cts.Token);
            await client.ConnectAsync(target, cts.Token);
        }
        catch (Exception) when (cts.IsCancellationRequested || _attempt != client)
        {
            client.Dispose(); // replaced or the tab closed
            return;
        }
        catch (VncAuthenticationException e)
        {
            Drop();
            (State, Error, Status) = (VncState.AuthFailed, e.Message, "Sign-in failed");
            return;
        }
        catch (Exception e)
        {
            Drop();
            (State, Error, Status) = (VncState.Disconnected, e.Message, "Couldn't connect");
            return;
        }
        Client = client;
        (State, Status) = (VncState.Connected, $"Connected to {Name}");
        await SyncClipboardAsync();
    }

    [RelayCommand] void SendCtrlAltDel() => Client?.SendCtrlAltDel();

    /// <summary>The view got the keyboard (or sharing was turned on): new local clipboard text goes to the remote clipboard.</summary>
    public async Task SyncClipboardAsync()
    {
        if (!ShareClipboard || Client is not { } client) return;
        if (await Ui.GetClipboardTextAsync() is not { Length: > 0 } text || text == _clipboard || Client != client) return;
        _clipboard = text;
        client.SendClipboard(text);
    }

    partial void OnShareClipboardChanged(bool value)
    {
        if (value) _ = SyncClipboardAsync();
    }

    void Drop()
    {
        _attempt?.Dispose();
        _attempt = null;
        Client = null;
    }

    public override void OnClosed()
    {
        _closed = true;
        _connecting?.Cancel();
        Drop();
        base.OnClosed();
    }

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Title;
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => throw new NotSupportedException();
}
