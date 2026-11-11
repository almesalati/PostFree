using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>A VNC console tab: keeps the keyboard on the screen, scroll bars only at actual size, clipboard sync on focus, screenshots.</summary>
public partial class VncTabView : UserControl
{
    VncTabViewModel? _tab;

    public VncTabView()
    {
        InitializeComponent();
        Screen.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() => Screen.Focus(), DispatcherPriority.Loaded);
        Screen.GotFocus += (_, _) => _ = _tab?.SyncClipboardAsync();
        CopyScreenshotItem.Click += async (_, _) =>
        {
            if (Snapshot() is { } shot && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetBitmapAsync(shot);
        };
        SaveScreenshotItem.Click += async (_, _) =>
        {
            if (Snapshot() is not { } shot) return;
            if (await Ui.PickSaveFileAsync("Save screenshot", $"{_tab?.Name.Replace(':', '-') ?? "screen"}.png", "PNG image (*.png)|*.png") is not { } path) return;
            await Task.Run(() => shot.Save(path, PngBitmapEncoderOptions.Default)); // encoding a large PNG takes longer than a UI step
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_tab is not null) _tab.PropertyChanged -= OnTabChanged;
        _tab = DataContext as VncTabViewModel;
        if (_tab is null) return;
        _tab.PropertyChanged += OnTabChanged;
        ApplyScale();
    }

    void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VncTabViewModel.ScaleToFit)) ApplyScale();
        else if (e.PropertyName == nameof(VncTabViewModel.State) && _tab?.IsConnected == true && IsEffectivelyVisible) Screen.Focus();
    }

    void ApplyScale()
    {
        var bars = _tab?.ScaleToFit != false ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        Scroller.HorizontalScrollBarVisibility = Scroller.VerticalScrollBarVisibility = bars;
    }

    /// <summary>A copy of the current picture (a frame copy is a few milliseconds; the copy can be encoded off the UI thread).</summary>
    Bitmap? Snapshot()
    {
        if (Screen.Bitmap is not { } bitmap) return null;
        using var pixels = bitmap.Lock();
        return new Bitmap(PixelFormats.Bgra8888, AlphaFormat.Opaque, pixels.Address, bitmap.PixelSize, new Vector(96, 96), pixels.RowBytes);
    }
}
