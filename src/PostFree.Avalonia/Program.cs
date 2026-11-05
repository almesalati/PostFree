using Avalonia;
using PostFree.Core.Scripting;

namespace PostFree.Desktop;

/// <summary>The repo's git-ignored artifacts folder while the app runs from a dev build: local data stays out of the OS's user folders.</summary>
static class DevPaths
{
    /// <summary>Null in a published build (compiled out, wherever it runs) and in a dev build copied outside the repo.</summary>
    public static readonly string? Artifacts = Find();

    static string? Find()
    {
#if POSTFREE_DEV
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "PostFree.slnx"))) return Path.Combine(dir.FullName, "artifacts");
#endif
        return null;
    }
}

static class Program
{
    /// <summary>App-level files (settings, layout, session, perf.log) live in ApplicationData/PostFree.Avalonia: the name predates the
    /// rename to PostFree and stays so existing settings carry over (the retired WPF app used ApplicationData/PostFree).</summary>
    public const string AppDataFolder = "PostFree.Avalonia";

    /// <summary>The app-level files' folder: POSTFREE_APPDATA (tests, side-by-side runs), else artifacts/appdata in a dev build, else the user's.</summary>
    public static readonly string AppDataPath = ResolveAppData(Environment.GetEnvironmentVariable("POSTFREE_APPDATA"), DevPaths.Artifacts);

    /// <summary>Where new local copies of server workspaces go by default.</summary>
    public static string WorkspacesPath => DevPaths.Artifacts is { } artifacts
        ? Path.Combine(artifacts, "workspaces")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "PostFree");

    // Scripts may not read the app's folder, wherever it is.
    static Program() => ScriptFiles.AppDataFolder = AppDataPath;

    internal static string ResolveAppData(string? custom, string? artifacts) => custom
        ?? (artifacts is null ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppDataFolder) : Path.Combine(artifacts, "appdata"));

    [STAThread]
    public static int Main(string[] args)
    {
        Perf.Init(args);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Also used by the XAML previewer.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont();
}
