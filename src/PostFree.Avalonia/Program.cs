using Avalonia;
using PostFree.Core.Scripting;
using PostFree.Desktop.ViewModels;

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
    /// <summary>App-level files (settings, layout, session, perf.log) live in ApplicationData/PostFree.</summary>
    public const string AppDataFolder = "PostFree";
    /// <summary>The folder's name up to 0.8.0; <see cref="UserAppData"/> renames it.</summary>
    internal const string OldAppDataFolder = "PostFree.Avalonia";

    /// <summary>The app-level files' folder: POSTFREE_APPDATA (tests, side-by-side runs), else artifacts/appdata in a dev build, else the user's.</summary>
    public static readonly string AppDataPath = ResolveAppData(Environment.GetEnvironmentVariable("POSTFREE_APPDATA"), DevPaths.Artifacts);

    /// <summary>Where new local copies of server workspaces go by default.</summary>
    public static string WorkspacesPath => DevPaths.Artifacts is { } artifacts
        ? Path.Combine(artifacts, "workspaces")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "PostFree");

    // Scripts may not read the app's folder, wherever it is.
    static Program() => ScriptFiles.AppDataFolder = AppDataPath;

    internal static string ResolveAppData(string? custom, string? artifacts, string? applicationData = null) => custom
        ?? (artifacts is null ? UserAppData(applicationData ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)) : Path.Combine(artifacts, "appdata"));

    /// <summary>The user's folder, renamed from its old name on the first start after an update.</summary>
    // NOTE: when both folders exist the new one is used and the old one is left alone; merge them if someone ever needs both.
    static string UserAppData(string applicationData)
    {
        var current = Path.Combine(applicationData, AppDataFolder);
        var old = Path.Combine(applicationData, OldAppDataFolder);
        if (Directory.Exists(current) || !Directory.Exists(old)) return current;
        try { Directory.Move(old, current); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use (an older version is running): keep the settings where they are and try again at the next start.
            // Gone: another start has just renamed it.
            if (Directory.Exists(old) && !Directory.Exists(current)) return old;
        }
        return current;
    }

    /// <summary>The window is closing to restart the app (Extensions); set back if the user cancels the close.</summary>
    internal static bool RestartRequested { get; set; }

    [STAThread]
    public static int Main(string[] args)
    {
        Perf.Init(args);
        var exitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        if (RestartRequested) StartAgain(args);
        return exitCode;
    }

    /// <summary>The same run again, out of safe mode. It waits for this process to go, because a loaded plugin's DLLs block its uninstall.</summary>
    static void StartAgain(string[] args)
    {
        if (Environment.ProcessPath is not { } path) return;
        var start = new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = false };
        // Started as `dotnet PostFree.dll`, the host needs the dll again; the apphost and a single-file publish do not.
        if (Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
        foreach (var arg in RestartArguments(args, Environment.ProcessId)) start.ArgumentList.Add(arg);
        System.Diagnostics.Process.Start(start)?.Dispose();
    }

    internal static IEnumerable<string> RestartArguments(IEnumerable<string> args, int processId) =>
        args.Where(a => !a.Equals(PluginService.SafeModeFlag, StringComparison.OrdinalIgnoreCase) && !a.StartsWith(PluginService.RestartedFromFlag, StringComparison.Ordinal))
            .Append(PluginService.RestartedFromFlag + processId);

    // Also used by the XAML previewer.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont();
}
