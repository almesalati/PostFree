using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop;

public partial class App : Application
{
    // Read on the pool while App.axaml's resources load.
    readonly Task<AppSettings> _settings = Task.Run(AppSettings.Load);

    // Avalonia copies TransparencyBackgroundFallback into the window template only when the transparency level changes, so a
    // theme switch at runtime kept the old theme's base colour behind every window without Mica (Linux, Windows 10, headless).
    static App() => TopLevel.TransparencyBackgroundFallbackProperty.Changed.AddClassHandler<TopLevel>((top, _) =>
    {
        if (top.ActualTransparencyLevel == WindowTransparencyLevel.None
            && top.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "PART_TransparencyFallback") is { } fallback)
            fallback.Background = top.TransparencyBackgroundFallback;
    });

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
            // NOTE: dev-only gallery: --theme-gallery [folder] shows every style class (and with a folder saves screenshots and exits).
            if (Array.IndexOf(desktop.Args ?? [], "--theme-gallery") is var g and >= 0)
                desktop.MainWindow = new Themes.ThemeGallery(desktop.Args!.ElementAtOrDefault(g + 1));
            else StartAsync(desktop);
        }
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
        Ui.ApplyPreferences(settings.Preferences);
        var window = new MainWindow(new MainViewModel(settings, new ServerSession(settings)), settings);
        window.Opened += (_, _) => Perf.OnWindowShown();
        desktop.MainWindow = window;
        window.Show();
    }
}
