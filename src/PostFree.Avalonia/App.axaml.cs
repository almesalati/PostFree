using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;

namespace PostFree.Desktop;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // Windows: WPF-UI's Segoe UI (FluentAvalonia would pick Segoe UI Variable); Linux: the bundled Inter; macOS: FluentAvalonia's system font.
        if (OperatingSystem.IsWindows()) Resources["ContentControlThemeFontFamily"] = new FontFamily("Segoe UI");
        else if (OperatingSystem.IsLinux()) Resources["ContentControlThemeFontFamily"] = new FontFamily("fonts:Inter#Inter");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            window.Opened += (_, _) => Perf.OnWindowShown();
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
