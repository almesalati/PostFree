using Avalonia;

namespace PostFree.Desktop;

static class Program
{
    /// <summary>App-level files (settings, layout, session, perf.log) live in ApplicationData/PostFree.Avalonia: the name predates the
    /// rename to PostFree and stays so existing settings carry over (the retired WPF app used ApplicationData/PostFree).</summary>
    public const string AppDataFolder = "PostFree.Avalonia";

    /// <summary>The app-level files' folder; POSTFREE_APPDATA overrides it (tests, side-by-side runs) so they never touch the user's.</summary>
    public static readonly string AppDataPath = Environment.GetEnvironmentVariable("POSTFREE_APPDATA")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppDataFolder);

    [STAThread]
    public static int Main(string[] args)
    {
        Perf.Init(args);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Also used by the XAML previewer.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont();
}
