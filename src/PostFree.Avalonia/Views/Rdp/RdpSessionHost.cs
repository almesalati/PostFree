using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace PostFree.Desktop.Views;

/// <summary>
/// Shows an <see cref="RdpActiveX"/> window in the tab. Avalonia asks for the native control when the host is attached to a window
/// (again after a float or a rebuilt view) and gives it back when detached: the session's window is moved in and back to its parking
/// window instead of being created and destroyed, so the connection survives. Reports the area's pixel size to the session.
/// </summary>
sealed class RdpSessionHost : NativeControlHost
{
    public RdpActiveX? Session { get; set; }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        if (!OperatingSystem.IsWindows() || Session is not { } session) return base.CreateNativeControlCore(parent);
        Win32.SetParent(session.Handle, parent.Handle);
        Dispatcher.UIThread.Post(ReportSize, DispatcherPriority.Background);
        return new PlatformHandle(session.Handle, "HWND");
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        if (OperatingSystem.IsWindows() && Session is { } session && control.Handle == session.Handle) session.Park();
        else base.DestroyNativeControlCore(control);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        // After Avalonia has moved the native window (it does so after layout): its client area is the size in device pixels, zoom included.
        Dispatcher.UIThread.Post(ReportSize, DispatcherPriority.Background);
    }

    void ReportSize()
    {
        if (!OperatingSystem.IsWindows() || Session is not { } session || TopLevel.GetTopLevel(this) is not { } top) return;
        if (Win32.GetClientRect(session.Handle, out var r)) session.Resize(r.Right - r.Left, r.Bottom - r.Top, top.RenderScaling);
    }
}
