using Avalonia;

namespace PostFree.Desktop;

static class Program
{
    /// <summary>App-level files (settings, layout, session, perf.log) live in ApplicationData/PostFree.Avalonia, apart from the WPF app's.</summary>
    public const string AppDataFolder = "PostFree.Avalonia";

    [STAThread]
    public static int Main(string[] args)
    {
        Perf.Init(args);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Also used by the XAML previewer.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont();
}
