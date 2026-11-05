using PostFree.Core.Plugins;

namespace PostFree.Desktop.ViewModels;

/// <summary>
/// The app's plugins for this run: the catalog, what startup found, and the runtime that activates them on first use. Created once at app
/// start, off the UI thread; null (<see cref="Current"/>) until then and in tests that don't set one. Feature code reads it through
/// <see cref="Current"/>, so with no plugins it costs a null or empty check. docs/plugin-system.md has the lifecycle and the trust model.
/// </summary>
public sealed partial class PluginService
{
    PluginService(PluginCatalog catalog, PluginStartupReport startup, PluginRuntime runtime) => (Catalog, Startup, Runtime) = (catalog, startup, runtime);

    public static PluginService? Current { get; internal set; }

    public PluginCatalog Catalog { get; }

    public PluginStartupReport Startup { get; }

    public PluginRuntime Runtime { get; }

    /// <summary>The plugins whose contributions apply in this run: enabled ones, none in safe mode.</summary>
    public IEnumerable<PluginEntry> Active => Startup.SafeMode ? [] : Startup.Entries.Where(e => e is { State: PluginState.Enabled, Manifest: not null });

    /// <summary>Applies pending installs and uninstalls, handles crash markers and scans manifests. Loads no plugin code.</summary>
    /// <param name="root">The plugins folder under the app's data folder.</param>
    /// <param name="safeMode">--no-plugins: plugins are listed but none activates.</param>
    /// <param name="bridge">How plugins reach the app.</param>
    /// <param name="developmentFolders">--plugin-dev: build folders to load for this run only. Only <see cref="BeginStartup"/> passes these, and only from the command line.</param>
    /// <param name="ct">Cancels the scan.</param>
    public static async Task<PluginService> StartAsync(string root, bool safeMode, IPluginHostBridge bridge, IReadOnlyList<string>? developmentFolders = null, CancellationToken ct = default)
    {
        var catalog = new PluginCatalog(root);
        var startup = await catalog.StartupAsync(safeMode, ct);
        var developmentRoot = PluginDevelopment.RootFor(root);
        PluginDevelopment.CleanUp(developmentRoot);
        if (developmentFolders is { Count: > 0 })
        {
            startup = safeMode
                ? startup with { Problems = [.. startup.Problems, $"{DevelopmentFlag} was ignored, because {SafeModeFlag} wins."] }
                : PluginDevelopment.Apply(startup, await PluginDevelopment.LoadAsync(developmentRoot, developmentFolders, ct: ct));
        }
        return new(catalog, startup, new PluginRuntime(catalog, startup, bridge));
    }
}
