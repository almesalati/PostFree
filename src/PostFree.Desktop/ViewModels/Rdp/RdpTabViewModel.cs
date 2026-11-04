using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Rdp;

namespace PostFree.Desktop.ViewModels;

public enum RdpState { Idle, Connecting, Connected, Disconnected }

/// <summary>
/// The embedded Remote Desktop client behind an <see cref="RdpTabViewModel"/> (on Windows the ActiveX control, created by the tab's
/// view). Owned by the tab: it outlives the view (tab switches, floating, a view rebuilt) and is disposed when the tab closes.
/// </summary>
public interface IRdpSession : IDisposable
{
    /// <summary>Connects (or reconnects); the password goes to the client now and is not kept by it.</summary>
    void Connect(RdpSettings settings, string? password);
    void Disconnect();
    void SendCtrlAltDel();
    void EnterFullScreen();
}

/// <summary>
/// A remote desktop session tab (Windows: the session is drawn in the tab). Not saved and not restored with the session; the
/// password stays in memory for Reconnect only, until the tab closes.
/// </summary>
public sealed partial class RdpTabViewModel : TabViewModel
{
    string? _password;

    public RdpTabViewModel(WorkspaceViewModel owner, RdpSettings settings, string? password) : base(owner)
    {
        Settings = settings;
        _password = password;
        Title = settings.Name;
        Status = "Starting…";
    }

    public RdpSettings Settings { get; }
    public IRdpSession? Session { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected), nameof(IsBusy), nameof(ShowsSession), nameof(CanConnect))]
    public partial RdpState State { get; private set; }

    [ObservableProperty] public partial string Status { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }

    public bool IsConnected => State == RdpState.Connected;
    public bool IsBusy => State == RdpState.Connecting;
    /// <summary>The client's window shows (connecting: its own prompts and progress; connected: the desktop); otherwise the tab's status card.</summary>
    public bool ShowsSession => State is RdpState.Connecting or RdpState.Connected;
    public bool CanConnect => State is RdpState.Idle or RdpState.Disconnected;

    /// <summary>The view made the client: connects. False when the tab has closed meanwhile (or has one): the caller disposes it.</summary>
    public bool Attach(IRdpSession session)
    {
        if (Session is not null || _closed) return false;
        Session = session;
        Connect();
        return true;
    }

    bool _closed;

    [RelayCommand]
    void Connect()
    {
        if (Session is null || !CanConnect) return;
        Error = null;
        State = RdpState.Connecting;
        Status = $"Connecting to {Settings.Address}…";
        try { Session.Connect(Settings, _password); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException)
        {
            OnDisconnected($"Couldn't start the connection: {ex.Message}");
        }
    }

    [RelayCommand] void Disconnect() => Session?.Disconnect();
    [RelayCommand] void SendCtrlAltDel() => Session?.SendCtrlAltDel();
    [RelayCommand] void FullScreen() => Session?.EnterFullScreen();

    /// <summary>The session reached the remote desktop (sign-in screen or desktop).</summary>
    public void OnConnected()
    {
        State = RdpState.Connected;
        Status = $"Connected to {Settings.Address}";
    }

    /// <summary>The session ended; <paramref name="error"/> says why when it wasn't the user's doing.</summary>
    public void OnDisconnected(string? error)
    {
        State = RdpState.Disconnected;
        Error = error;
        Status = error is null ? "Disconnected" : "Connection failed";
    }

    /// <summary>The tab closed (UI thread): what the session needed ends with it (a saved host's SSH tunnel).</summary>
    public event Action? Closed;

    public override void OnClosed()
    {
        _closed = true;
        Session?.Dispose();
        Session = null;
        _password = null;
        Closed?.Invoke();
        Closed = null;
        base.OnClosed();
    }

    protected override bool IsModelProperty(string? name) => false;
    protected override object SnapshotModel() => Title;
    protected override void SaveCore() { }
    protected override void Fill(object source) { }
    protected override object ParseDraft(string json) => throw new NotSupportedException();
}
