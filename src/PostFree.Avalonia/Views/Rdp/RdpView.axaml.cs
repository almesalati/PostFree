using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// A remote desktop tab. Creates the tab's session (Windows) the first time it is shown and hosts it. The session is a native window,
/// drawn over everything in its area: it is hidden whenever something of the app must show there (the tab isn't visible, a dialog
/// or the command palette is open, the session isn't connecting or connected), and shown and focused again after.
/// </summary>
// NOTE: in-window layers that aren't dialogs (the auto-hidden console's flyout, Dock's drop targets while dragging a tab) still
// draw under the session; hiding it for them needs the dock to report them.
public partial class RdpView : UserControl
{
    RdpTabViewModel? _tab;
    RdpSessionHost? _host;
    OverlayLayer? _overlay;
    MainViewModel? _main;

    public RdpView()
    {
        InitializeComponent();
        LayoutUpdated += (_, _) => UpdateHost();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_tab is not null) _tab.PropertyChanged -= OnTabChanged;
        _tab = DataContext as RdpTabViewModel;
        if (_tab is null || !OperatingSystem.IsWindows()) return;
        _tab.PropertyChanged += OnTabChanged;
        if (_tab.Session is RdpActiveX session) Show(session);
        else if (_tab.Session is null) _ = StartAsync(_tab);
    }

    /// <summary>The control is made on its own thread; the tab connects once it exists and the area has a size.</summary>
    async Task StartAsync(RdpTabViewModel tab)
    {
        if (!OperatingSystem.IsWindows()) return;
        RdpActiveX session;
        try { session = await RdpActiveX.CreateAsync(tab.OnConnected, tab.OnDisconnected, () => Actions.Focus()); }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or DllNotFoundException or EntryPointNotFoundException or InvalidCastException)
        {
            tab.OnDisconnected($"The Remote Desktop client couldn't start: {ex.Message}");
            return;
        }
        if (!tab.Attach(session))
        {
            session.Dispose(); // the tab closed meanwhile
            return;
        }
        if (_tab == tab) Show(session);
    }

    void Show(RdpActiveX session)
    {
        if (_host is not null) return;
        _host = new RdpSessionHost { Session = session, IsVisible = false };
        SessionArea.Children.Insert(0, _host);
        UpdateHost();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _overlay = OverlayLayer.GetOverlayLayer(this);
        _main = TopLevel.GetTopLevel(this)?.DataContext as MainViewModel;
        UpdateHost();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _overlay = null;
        _main = null;
    }

    void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RdpTabViewModel.State)) UpdateHost();
    }

    /// <summary>Runs after every layout pass of the window (a tab switch, a dialog or the palette opening all lay out): a few reads.</summary>
    void UpdateHost()
    {
        if (_host is null) return;
        var covered = _overlay?.Children.Any(c => c.IsVisible) == true || _main?.Palette.IsOpen == true;
        var show = _tab is { ShowsSession: true } && IsEffectivelyVisible && !covered;
        if (_host.IsVisible == show) return;
        _host.IsVisible = show;
        // Back in view: the keyboard goes to the session again.
        if (show && OperatingSystem.IsWindows()) _host.Session?.Focus();
    }
}
