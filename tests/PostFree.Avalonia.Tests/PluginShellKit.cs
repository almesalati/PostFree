using System.Runtime.Loader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using PostFree.Core.Tests;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>A plugins folder holding real packages of the test plugin, with the app's static plugin state reset afterwards. For tests in the SmokeTests collection, which owns those statics.</summary>
internal sealed class PluginShellKit : IDisposable
{
    public const string Full = """
        {
          "commands": [
            { "id": "say", "title": "Tools/Kit/Say", "shortcut": "Ctrl+Alt+Shift+Y" },
            { "id": "boom", "title": "Tools/Kit/Boom" },
            { "id": "hang", "title": "Tools/Kit/Hang" },
            { "id": "open", "title": "Tools/Kit/Open" }
          ],
          "panes": [{ "id": "pane", "title": "Kit pane", "icon": "Box" }],
          "documents": [{ "id": "doc", "title": "Kit document" }],
          "optionsPages": [{ "id": "options", "title": "Kit options" }],
          "hostActions": [{ "id": "greet", "title": "Kit greeting" }]
        }
        """;

    public const string BadViews = """
        {
          "panes": [{ "id": "pane", "title": "Bad pane" }],
          "documents": [{ "id": "doc", "title": "Bad document" }, { "id": "late", "title": "Late failure" }],
          "optionsPages": [{ "id": "options", "title": "Bad options" }]
        }
        """;

    readonly PluginTestFolder _folder = new();
    readonly TimeSpan _budget = PluginService.HandlerBudget, _showAfter = PluginRunsViewModel.ShowAfter;

    public PluginShellKit() => Ui.NotifyOverride = (title, message, kind) => Notices.Add((title, message, kind));

    public List<(string Title, string Message, UiNotice Kind)> Notices { get; } = [];
    public string Root => _folder.Root;
    public string Folder => _folder.Path;

    public static string NewId() => "com.example.s" + Guid.NewGuid().ToString("N");

    public string Package(string id, string entryType = "ShellPlugin", string contributions = Full, string version = "1.0.0") =>
        PluginTestKit.RealPackage(Folder, PluginTestKit.Manifest(id: id, entryType: entryType, contributions: contributions, version: version));

    /// <summary>Installs real packages and starts as a new run of the app would.</summary>
    public async Task<PluginService> InstallAndStartAsync(string id, string entryType = "ShellPlugin", string contributions = Full)
    {
        var catalog = new Core.Plugins.PluginCatalog(Root);
        var result = await catalog.InstallAsync(Package(id, entryType, contributions));
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        return await StartAsync();
    }

    public async Task<PluginService> StartAsync(bool safeMode = false)
    {
        Reset();
        return PluginService.Current = await PluginService.StartAsync(Root, safeMode, PluginHostBridge.Instance);
    }

    public static bool Loaded(string id) => AssemblyLoadContext.All.Any(c => c.Name == "plugin:" + id);

    public static async Task<(MainViewModel Main, MainWindow Window)> OpenWindowAsync(string? workspace = null)
    {
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        PluginHostBridge.Instance.Main = main;
        var window = new MainWindow(main, settings) { Width = 1300, Height = 850 };
        window.Show();
        await Settle();
        if (workspace is not null) await main.OpenRecentCommand.ExecuteAsync(workspace);
        await Settle();
        return (main, window);
    }

    /// <summary>Closing is asynchronous (layout, session, workspace lock), and all of it must be done before a run's dispatcher ends.</summary>
    public static async Task CloseAsync(Window window)
    {
        window.Close();
        await Until(() => !window.IsVisible, "the window to close");
        await Settle(3);
    }

    public static async Task Settle(int rounds = 10)
    {
        for (var i = 0; i < rounds; i++)
        {
            await Sta.Idle(10);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(); // what a shown window's frames would do: layout, and with it first shows
        }
    }

    public static async Task Until(Func<bool> done, string what)
    {
        for (var i = 0; i < 300 && !done(); i++) await Settle(1);
        Assert.True(done(), "Timed out waiting for: " + what);
    }

    /// <summary>The layout outlives a window: toggling hides a pane an earlier test left showing.</summary>
    public static async Task ShowPaneAsync(MainViewModel main, Window window, string toolId, Func<Window, bool> shown)
    {
        for (var i = 0; i < 2 && !shown(window); i++)
        {
            main.TogglePanelCommand.Execute(toolId);
            await Settle(6);
        }
    }

    public static IEnumerable<string> Texts(Visual root) =>
        root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "");

    public void Reset()
    {
        PluginService.Current = null;
        PluginService.Ready = Task.CompletedTask;
        PluginService.HandlerBudget = _budget;
        PluginRunsViewModel.ShowAfter = _showAfter;
        PluginHostBridge.Instance.Main = null;
        AppShortcuts.SetPluginKeys([]);
        foreach (var action in HostActions.All.Where(a => a.Id.StartsWith(PluginService.ContributionPrefix, StringComparison.Ordinal)).ToList()) HostActions.Unregister(action.Id);
    }

    public void Dispose()
    {
        Reset();
        Ui.NotifyOverride = null;
        Ui.RestartOverride = null;
        _folder.Dispose();
    }
}
