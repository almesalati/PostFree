using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop;

public partial class App : Application
{
    // Read on the pool while App.axaml's resources load.
    readonly Task<AppSettings> _settings = Task.Run(AppSettings.Load);

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // Windows: WPF-UI's Segoe UI (FluentAvalonia would pick Segoe UI Variable); Linux: the bundled Inter; macOS: FluentAvalonia's system font.
        if (OperatingSystem.IsWindows()) Resources["ContentControlThemeFontFamily"] = new FontFamily("Segoe UI");
        else if (OperatingSystem.IsLinux()) Resources["ContentControlThemeFontFamily"] = new FontFamily("fonts:Inter#Inter");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // NOTE: dev-only gallery: --theme-gallery [folder] shows every style class (and with a folder saves screenshots and exits).
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { Args: { } args } gallery && Array.IndexOf(args, "--theme-gallery") is var g and >= 0)
            gallery.MainWindow = new Themes.ThemeGallery(args.ElementAtOrDefault(g + 1));
        else if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) StartAsync(desktop);
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Settings (read on the pool), then theme and density before any element exists to re-style, then the view-model and the window.
    /// The window builds the rest of the shell and opens the last workspace after its first frame.
    /// </summary>
    // async void: a startup failure surfaces as an unhandled exception (and in the --perf log) instead of a silent no-window.
    async void StartAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var settings = await _settings;
        AppSettings.Current = settings;
        Ui.ApplyTheme(settings.Theme);
        if (settings.Density != Density.Compact) Ui.SetDensity(settings.Density);
        var window = new MainWindow(new MainViewModel(settings, new ServerSession(settings)), settings);
        window.Opened += (_, _) => Perf.OnWindowShown();
        desktop.MainWindow = window;
        window.Show();
    }
}
