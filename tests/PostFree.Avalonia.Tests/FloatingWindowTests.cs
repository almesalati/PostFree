using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Dock.Avalonia.Controls;

namespace PostFree.Desktop.Tests;

public sealed class FloatingWindowTests
{
    // A floated dock (sidebar, console, a tab) lives in Dock's HostWindow, which none of our window classes set up: without Mica
    // it showed Avalonia's white fallback under dark-theme text.
    [Fact]
    public Task Floating_dock_window_paints_the_theme_background() => Sta.Run(async () =>
    {
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        var window = new HostWindow { Width = 200, Height = 200 };
        window.Show();
        await Sta.Idle();

        var expected = Assert.IsAssignableFrom<ISolidColorBrush>(
            window.FindResource(ThemeVariant.Dark, "SolidBackgroundFillColorBaseBrush")).Color;
        using var frame = window.CaptureRenderedFrame()!;
        using var pixels = frame.Lock();
        var pixel = System.Runtime.InteropServices.Marshal.ReadInt32(pixels.Address + pixels.RowBytes * 100 + 4 * 100);
        Assert.Equal(expected, Color.FromUInt32((uint)pixel));
        window.Close();
    });
}
