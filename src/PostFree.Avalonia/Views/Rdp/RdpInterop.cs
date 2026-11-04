using System.Runtime.InteropServices;

namespace PostFree.Desktop.Views;

// The Remote Desktop ActiveX control (mstscax.dll, MsRdpClient*NotSafeForScripting), reached through the runtime's built-in COM
// interop: late-bound IDispatch interfaces declare only the members used, by DISPID (stable across control versions); the one
// vtable interface (IMsRdpClientNonScriptable5) declares every slot up to the last one used. Ids are from the control's type library.
// The app isn't trimmed, so built-in COM (BuiltInComInteropSupport) stays on in the single-file publish.

[ComImport, Guid("7ED92C39-EB38-4927-A70A-708AC5A59321"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
interface IMsRdpClient10
{
    [DispId(1)] string Server { set; get; }
    [DispId(2)] string Domain { set; get; }
    [DispId(3)] string UserName { set; get; }
    [DispId(6)] short Connected { get; }
    [DispId(12)] int DesktopWidth { set; get; }
    [DispId(13)] int DesktopHeight { set; get; }
    [DispId(19)] string FullScreenTitle { set; }
    [DispId(30)] void Connect();
    [DispId(31)] void Disconnect();
    [DispId(100)] int ColorDepth { set; get; }
    [DispId(103)] int ExtendedDisconnectReason { get; }
    [DispId(104)] bool FullScreen { set; get; }
    [DispId(503)] string GetErrorDescription(uint disconnectReason, uint extendedDisconnectReason);
    /// <summary>IMsRdpClientAdvancedSettings8.</summary>
    [DispId(701)] object AdvancedSettings9 { get; }
    /// <summary>IMsRdpClientTransportSettings4.</summary>
    [DispId(800)] object TransportSettings4 { get; }
    [DispId(802)] void UpdateSessionDisplaySettings(uint desktopWidth, uint desktopHeight, uint physicalWidth, uint physicalHeight, uint orientation,
        uint desktopScaleFactor, uint deviceScaleFactor);
}

[ComImport, Guid("89ACB528-2557-4D16-8625-226A30E97E9A"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
interface IMsRdpClientAdvancedSettings8
{
    [DispId(17)] bool EnableCredSspSupport { set; get; }
    [DispId(108)] int RDPPort { set; get; }
    [DispId(111)] int EnableWindowsKey { set; get; }
    [DispId(184)] bool SmartSizing { set; get; }
    [DispId(186)] string ClearTextPassword { set; }
    [DispId(189)] bool GrabFocusOnConnect { set; get; }
    [DispId(191)] bool RedirectDrives { set; get; }
    [DispId(192)] bool RedirectPrinters { set; get; }
    [DispId(200)] int PerformanceFlags { set; get; }
    [DispId(206)] bool EnableAutoReconnect { set; get; }
    [DispId(212)] uint AuthenticationLevel { set; get; }
    [DispId(213)] bool RedirectClipboard { set; get; }
    [DispId(215)] uint AudioRedirectionMode { set; get; }
    [DispId(227)] bool ConnectToAdministerServer { set; get; }
    [DispId(235)] uint NetworkConnectionType { set; get; }
    [DispId(236)] bool BandwidthDetection { set; get; }
}

[ComImport, Guid("011C3236-4D81-4515-9143-067AB630D299"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
interface IMsRdpClientTransportSettings4
{
    [DispId(210)] string GatewayHostname { set; get; }
    [DispId(211)] uint GatewayUsageMethod { set; get; }
    [DispId(212)] uint GatewayProfileUsageMethod { set; get; }
    [DispId(213)] uint GatewayCredsSource { set; get; }
}

/// <summary>Vtable interface: slots 3-64 in type-library order; the unused ones are placeholders that are never called.</summary>
[ComImport, Guid("4F6996D5-D7B1-412C-B0FF-063718566907"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMsRdpClientNonScriptable5
{
    void _03(); void _04(); void _05(); void _06(); void _07(); void _08(); void _09(); void _10(); void _11(); void _12(); void _13();
    /// <summary>Slot 14: scan codes with their key-up flags (VARIANT_BOOL), sent to the session as typed.</summary>
    void SendKeys(int numKeys, [MarshalAs(UnmanagedType.LPArray)] short[] keyUp, [MarshalAs(UnmanagedType.LPArray)] int[] keyData);
    void _15(); void _16(); void _17(); void _18();
    /// <summary>Slot 19.</summary>
    void put_PromptForCredentials(short value);
    void _20(); void _21(); void _22(); void _23(); void _24(); void _25(); void _26(); void _27(); void _28(); void _29(); void _30(); void _31();
    void _32(); void _33(); void _34(); void _35(); void _36(); void _37(); void _38(); void _39(); void _40(); void _41(); void _42(); void _43();
    void _44(); void _45(); void _46(); void _47(); void _48(); void _49(); void _50(); void _51(); void _52();
    /// <summary>Slot 53.</summary>
    void put_UseMultimon(short value);
    void _54(); void _55(); void _56(); void _57(); void _58(); void _59(); void _60(); void _61(); void _62();
    /// <summary>Slot 63.</summary>
    void put_AllowPromptingForCredentials(short value);
}

[ComImport, Guid("302D8188-0052-4807-806A-362B628F9AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMsRdpExtendedSettings
{
    void put_Property([MarshalAs(UnmanagedType.BStr)] string name, ref object value);
}

/// <summary>The control's events (dispinterface IMsTscAxEvents): only those handled; the others answer "unknown member", which the control ignores.</summary>
[ComImport, Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IMsTscAxEvents
{
    [DispId(2)] void OnConnected();
    [DispId(3)] void OnLoginComplete();
    [DispId(4)] void OnDisconnected(int discReason);
    [DispId(10)] void OnFatalError(int errorCode);
    [DispId(23)] void OnFocusReleased(int direction);
}

static class Win32
{
    public const int WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_CLIPCHILDREN = 0x02000000, WS_CLIPSIBLINGS = 0x04000000, WS_POPUP = unchecked((int)0x80000000);

    [DllImport("atl.dll")]
    public static extern bool AtlAxWinInit();

    [DllImport("atl.dll")]
    public static extern int AtlAxGetControl(nint hwnd, out nint unknown);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint CreateWindowExW(int exStyle, string className, string? windowName, int style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyWindow(nint hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern nint SetParent(nint child, nint parent);

    [DllImport("user32.dll")]
    public static extern nint SetFocus(nint hwnd);

    [DllImport("user32.dll")]
    public static extern bool GetClientRect(nint hwnd, out Rect rect);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    public static extern int GetMessageW(out Msg msg, nint hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    public static extern bool TranslateMessage(ref Msg msg);

    [DllImport("user32.dll")]
    public static extern nint DispatchMessageW(ref Msg msg);

    [DllImport("user32.dll")]
    public static extern bool PostThreadMessageW(uint thread, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    public static extern void PostQuitMessage(int exitCode);

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Msg
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam, LParam;
        public uint Time;
        public int X, Y;
    }
}
