using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using PostFree.Core.Rdp;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// The Windows session of an <see cref="RdpTabViewModel"/>: the Microsoft Remote Desktop ActiveX control (mstscax.dll, the newest
/// MsRdpClient this Windows has) in an ATL host window (atl.dll's AtlAxWin, part of Windows). Each session has its own STA thread
/// with a message loop that owns the control and its windows: creating the control and its first Connect cost ~250 ms of
/// synchronous work, which never lands on the UI thread. The UI thread only re-parents and moves the window (<see cref="RdpSessionHost"/>);
/// everything else is posted to the session thread, and the control's events come back on the caller's context.
/// While no tab view shows it, the window sits in a hidden parking window, so tab switches, floating and view rebuilds keep the session.
/// The control's own dialogs (certificate, credentials) are used.
/// </summary>
[SupportedOSPlatform("windows")]
sealed class RdpActiveX : IRdpSession
{
    /// <summary>MsRdpClient12/11/10/9NotSafeForScripting, newest first: the first this Windows has is used.</summary>
    static readonly string[] Classes =
    [
        "{3F859AA3-C2D4-4FAA-B0E4-FD0C9C4E5E3A}", "{1DF7C823-B2D4-4B54-975A-F2AC5D7CF8B8}", "{A0C63C30-F08D-4AB4-907C-34905D770C7D}", "{8B918B82-7985-4C24-89DF-C33AD2BBFBCD}",
    ];

    const uint WmRun = 0x8000 + 0x52; // WM_APP + n: run the queued work

    readonly ConcurrentQueue<Action> _work = new();
    readonly SynchronizationContext? _context;
    readonly Timer _resize;
    uint _thread;
    nint _parking;
    IMsRdpClient10 _rdp = null!;
    IConnectionPoint? _events;
    int _cookie;
    // Session thread only.
    (RdpSettings Settings, string? Password)? _pending;
    RdpSettings? _settings;
    bool _connected, _smartSizing;
    // Written on the UI thread, read on the session thread.
    volatile int _width, _height, _scale = 100;
    volatile bool _disposed;

    RdpActiveX(SynchronizationContext? context) => (_context, _resize) = (context, new Timer(_ => Run(ApplySize)));

    /// <summary>Starts a session thread and creates the control on it. Events run on the calling thread's context (the UI thread).</summary>
    public static Task<RdpActiveX> CreateAsync(Action? connected, Action<string?>? disconnected, Action? focusReleased)
    {
        var session = new RdpActiveX(SynchronizationContext.Current) { Connected = connected, Disconnected = disconnected, FocusReleased = focusReleased };
        var ready = new TaskCompletionSource<RdpActiveX>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => session.Loop(ready)) { IsBackground = true, Name = "Remote desktop session" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }

    /// <summary>The ATL host window holding the control (owned by the session thread).</summary>
    public nint Handle { get; private set; }

    public Action? Connected { get; private init; }
    /// <summary>The session ended: why, or null when the user (or the remote side, normally) ended it.</summary>
    public Action<string?>? Disconnected { get; private init; }
    /// <summary>The session gave the keyboard back (Ctrl+Alt+Left/Right): the view focuses its toolbar.</summary>
    public Action? FocusReleased { get; private init; }

    void Loop(TaskCompletionSource<RdpActiveX> ready)
    {
        var t = Perf.Now;
        try
        {
            _thread = Win32.GetCurrentThreadId();
            if (!Win32.AtlAxWinInit()) throw new InvalidOperationException("The ActiveX host (atl.dll) couldn't start.");
            _parking = Win32.CreateWindowExW(0, "Static", "PostFree remote desktop", Win32.WS_POPUP, 0, 0, 0, 0, 0, 0, 0, 0);
            foreach (var clsid in Classes)
            {
                var hwnd = Win32.CreateWindowExW(0, "AtlAxWin", clsid, Win32.WS_CHILD | Win32.WS_VISIBLE | Win32.WS_CLIPCHILDREN | Win32.WS_CLIPSIBLINGS,
                    0, 0, 800, 600, _parking, 0, 0, 0);
                if (hwnd == 0) continue;
                if (Win32.AtlAxGetControl(hwnd, out var unknown) >= 0 && unknown != 0)
                {
                    var control = Marshal.GetObjectForIUnknown(unknown);
                    Marshal.Release(unknown);
                    if (control is IMsRdpClient10 rdp)
                    {
                        (Handle, _rdp) = (hwnd, rdp);
                        break;
                    }
                    Marshal.ReleaseComObject(control);
                }
                Win32.DestroyWindow(hwnd);
            }
            if (Handle == 0) throw new InvalidOperationException("The Remote Desktop client control (mstscax.dll) isn't available on this Windows.");
            var iid = typeof(IMsTscAxEvents).GUID;
            ((IConnectionPointContainer)_rdp).FindConnectionPoint(ref iid, out _events);
            _events!.Advise(new Events(this), out _cookie);
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or DllNotFoundException or EntryPointNotFoundException or InvalidCastException)
        {
            if (_parking != 0) Win32.DestroyWindow(_parking);
            ready.SetException(ex);
            return;
        }
        Perf.Log("rdp control created (session thread)", t);
        ready.SetResult(this);
        while (Win32.GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            if (msg.Hwnd == 0 && msg.Message == WmRun)
            {
                while (_work.TryDequeue(out var work))
                    try { work(); }
                    catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException or InvalidOperationException)
                    {
                        _connected = false;
                        var message = ex.Message;
                        Raise(() => Disconnected?.Invoke($"The Remote Desktop client refused the request: {message}"));
                    }
                continue;
            }
            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessageW(ref msg);
        }
    }

    /// <summary>Runs <paramref name="work"/> on the session thread (in order); failures end the session with their message.</summary>
    void Run(Action work)
    {
        _work.Enqueue(work);
        Win32.PostThreadMessageW(_thread, WmRun, 0, 0);
    }

    void Raise(Action action)
    {
        if (_context is null) action();
        else _context.Post(_ => action(), null);
    }

    /// <summary>Back into the hidden parking window (no view shows it). UI thread.</summary>
    public void Park()
    {
        if (!_disposed) Win32.SetParent(Handle, _parking);
    }

    public void Focus() => Run(() =>
    {
        if (_connected) Win32.SetFocus(Handle);
    });

    /// <summary>The tab's area in device pixels and its scale (1.5 = 150 %): connects a pending session, resizes a fitted one (debounced). UI thread.</summary>
    public void Resize(int width, int height, double scaling)
    {
        if (width < 1 || height < 1) return;
        (_width, _height, _scale) = (width, height, ScaleFactor(scaling));
        Run(() =>
        {
            if (_pending is not null) StartConnect();
            else if (_connected && _settings is { Display: RdpDisplay.FitToTab }) _resize.Change(400, Timeout.Infinite);
        });
    }

    public void Connect(RdpSettings settings, string? password) => Run(() =>
    {
        _pending = (settings, password);
        if (_width > 0) StartConnect();
    });

    void StartConnect()
    {
        if (_pending is not var (s, password)) return;
        _pending = null;
        var t = Perf.Now;
        _settings = s;
        _rdp.Server = s.Host;
        _rdp.UserName = s.User ?? "";
        _rdp.Domain = s.Domain ?? "";
        var (w, h) = s.Display == RdpDisplay.Fixed ? (s.Width, s.Height) : (Even(_width), Even(_height));
        _rdp.DesktopWidth = w;
        _rdp.DesktopHeight = h;
        _rdp.ColorDepth = s.ColorDepth;
        _rdp.FullScreenTitle = s.Name;
        var a = (IMsRdpClientAdvancedSettings8)_rdp.AdvancedSettings9;
        a.RDPPort = s.Port;
        a.EnableCredSspSupport = s.Nla;
        a.AuthenticationLevel = 2; // warn (the control's dialog) when the server's identity can't be verified
        a.SmartSizing = _smartSizing = s.Display == RdpDisplay.Fixed;
        a.RedirectClipboard = s.Clipboard;
        a.RedirectDrives = s.Drives;
        a.RedirectPrinters = s.Printers;
        a.AudioRedirectionMode = (uint)s.Audio;
        a.ConnectToAdministerServer = s.Admin;
        a.PerformanceFlags = s.PerformanceFlags;
        a.NetworkConnectionType = (uint)s.ConnectionType;
        a.BandwidthDetection = s.Performance == RdpPerformance.Auto;
        a.EnableAutoReconnect = true;
        a.GrabFocusOnConnect = true;
        a.EnableWindowsKey = 1;
        // Only now, right before Connect; the control doesn't hand it back.
        if (!string.IsNullOrEmpty(password)) a.ClearTextPassword = password;
        var transport = (IMsRdpClientTransportSettings4)_rdp.TransportSettings4;
        var gateway = s.Gateway != RdpGateway.None && !string.IsNullOrWhiteSpace(s.GatewayHost);
        transport.GatewayHostname = gateway ? s.GatewayHost! : "";
        transport.GatewayUsageMethod = gateway ? s.Gateway == RdpGateway.Always ? 1u : 2u : 0u;
        transport.GatewayProfileUsageMethod = 1;
        transport.GatewayCredsSource = 4; // ask, or reuse the session's credentials
        var extra = (IMsRdpClientNonScriptable5)_rdp;
        extra.put_UseMultimon(s.MultiMonitor && s.Display == RdpDisplay.FullScreen ? (short)-1 : (short)0);
        // No password: the control asks (its Windows Security prompt) instead of failing the sign-in.
        extra.put_AllowPromptingForCredentials(string.IsNullOrEmpty(password) ? (short)-1 : (short)0);
        object desktopScale = (uint)_scale, deviceScale = 100u;
        var ext = (IMsRdpExtendedSettings)_rdp;
        ext.put_Property("DesktopScaleFactor", ref desktopScale);
        ext.put_Property("DeviceScaleFactor", ref deviceScale);
        _rdp.FullScreen = s.Display == RdpDisplay.FullScreen;
        _rdp.Connect();
        Perf.Log("rdp connect (session thread)", t);
    }

    /// <summary>The tab was resized: the remote desktop takes the new size (Windows 8.1 / Server 2012 R2 and later), else it is scaled.</summary>
    void ApplySize()
    {
        if (!_connected || _disposed || _smartSizing) return;
        try { _rdp.UpdateSessionDisplaySettings((uint)Even(_width), (uint)Math.Clamp(_height, 200, 8192), 0, 0, 0, (uint)_scale, 100); }
        catch (COMException)
        {
            // An older server, or a session that can't resize: scale the desktop into the tab instead.
            ((IMsRdpClientAdvancedSettings8)_rdp.AdvancedSettings9).SmartSizing = _smartSizing = true;
        }
    }

    public void Disconnect() => Run(() =>
    {
        if (_rdp.Connected != 0) _rdp.Disconnect();
    });

    public void SendCtrlAltDel() => Run(() =>
    {
        if (!_connected) return;
        Win32.SetFocus(Handle);
        // Ctrl, Alt, Del down, then up (scan codes): the remote computer gets the secure attention sequence.
        ((IMsRdpClientNonScriptable5)_rdp).SendKeys(6, [0, 0, 0, -1, -1, -1], [0x1D, 0x38, 0x53, 0x53, 0x38, 0x1D]);
    });

    public void EnterFullScreen() => Run(() =>
    {
        if (_connected) _rdp.FullScreen = true;
    });

    /// <summary>The control's own state: 0 disconnected, 1 connected, 2 connecting (tests).</summary>
    internal Task<short> StateAsync()
    {
        var result = new TaskCompletionSource<short>(TaskCreationOptions.RunContinuationsAsynchronously);
        Run(() => result.SetResult(_rdp.Connected));
        return result.Task;
    }

    /// <summary>UI thread: the window leaves the tab now; the control is disconnected and destroyed on its thread, which then ends.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        Park();
        _disposed = true;
        _resize.Dispose();
        Run(() =>
        {
            try
            {
                if (_rdp.Connected != 0) _rdp.Disconnect();
                _events?.Unadvise(_cookie);
            }
            catch (COMException) { /* the control is going anyway */ }
            if (_events is not null) Marshal.ReleaseComObject(_events);
            Marshal.ReleaseComObject(_rdp);
            Win32.DestroyWindow(Handle); // the ATL host releases the control with its window
            Win32.DestroyWindow(_parking);
            Win32.PostQuitMessage(0);
        });
    }

    static int Even(int pixels) => Math.Clamp(pixels & ~1, 200, 8192);

    /// <summary>The nearest scale the remote desktop accepts (100-500 %).</summary>
    static int ScaleFactor(double scaling)
    {
        int[] allowed = [100, 125, 150, 175, 200, 250, 300, 400, 500];
        var percent = scaling * 100;
        return allowed.MinBy(a => Math.Abs(a - percent));
    }

    void OnConnected()
    {
        _connected = true;
        Raise(() => Connected?.Invoke());
        if (_settings is { Display: RdpDisplay.FitToTab } && (Even(_width) != _rdp.DesktopWidth || Math.Clamp(_height, 200, 8192) != _rdp.DesktopHeight))
            _resize.Change(400, Timeout.Infinite);
    }

    void OnDisconnected(int reason)
    {
        _connected = false;
        if (_disposed) return;
        string? error = null;
        if (!RdpDisconnect.IsNormal(reason))
        {
            string? described = null;
            try { described = _rdp.GetErrorDescription((uint)reason, (uint)_rdp.ExtendedDisconnectReason); }
            catch (COMException) { }
            error = string.IsNullOrWhiteSpace(described) ? RdpDisconnect.Describe(reason) : $"{described.Trim()} (code {reason})";
        }
        Raise(() => Disconnected?.Invoke(error));
    }

    void OnFatalError(int code)
    {
        _connected = false;
        if (!_disposed) Raise(() => Disconnected?.Invoke($"The Remote Desktop client stopped on an internal error (code {code})."));
    }

    /// <summary>The control's event sink (a COM-callable wrapper the runtime builds; the control calls it on the session thread).</summary>
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class Events : IMsTscAxEvents
    {
        readonly RdpActiveX _owner;

        internal Events(RdpActiveX owner) => _owner = owner;

        public void OnConnected() => _owner.OnConnected();
        public void OnLoginComplete() { }
        public void OnDisconnected(int discReason) => _owner.OnDisconnected(discReason);
        public void OnFatalError(int errorCode) => _owner.OnFatalError(errorCode);
        public void OnFocusReleased(int direction) => _owner.Raise(() => _owner.FocusReleased?.Invoke());
    }
}
