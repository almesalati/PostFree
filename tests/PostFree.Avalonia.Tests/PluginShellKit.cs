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

    /// <summary>The test plugin's ExtensionPointsPlugin: app state, a status bar item, request menu entries and response viewers.</summary>
    public const string ExtensionPoints = """
        {
          "commands": [
            { "id": "refresh", "title": "Tools/Kit/Refresh" },
            { "id": "reset", "title": "Tools/Kit/Reset" },
            { "id": "flood", "title": "Tools/Kit/Flood" },
            { "id": "subscribe", "title": "Tools/Kit/Subscribe" },
            { "id": "unsubscribe", "title": "Tools/Kit/Unsubscribe" }
          ],
          "statusBarItems": [{ "id": "status", "title": "Kit status", "icon": "Box", "command": "refresh" }],
          "requestMenuItems": [{ "id": "inspect", "title": "Inspect request", "icon": "Search" }, { "id": "boom", "title": "Broken entry" }],
          "responseViewers": [
            { "id": "summary", "title": "Byte summary", "icon": "DataHistogram", "contentTypes": ["application/x-foo", "image/*"] },
            { "id": "broken", "title": "Broken view", "contentTypes": ["application/x-foo"] }
          ]
        }
        """;

    /// <summary>A workspace with one saved request and an active environment, every kind of secret set where it really lives.</summary>
    public string NewWorkspace(string request = "Saved request", string url = "{{base}}/items?key={{token}}")
    {
        var root = Path.Combine(Folder, "ws-" + Guid.NewGuid().ToString("N"));
        var workspace = Core.Storage.WorkspaceStore.Create(root, "Plugin tests");
        var store = new Core.Storage.WorkspaceStore(root);
        var collection = store.CreateCollection(workspace, "Collection");
        collection.Variables.Add(new() { Key = "token", Value = SecretValue });
        store.Save(collection);
        var item = store.CreateRequest(collection, request);
        item.Method = "POST";
        item.Url = url;
        item.Headers = [new() { Key = "Authorization", Value = "Bearer " + SecretValue }];
        item.Body.Mode = Core.Model.BodyMode.Json;
        item.Body.Raw = "{\"body\":\"" + SecretValue + "\"}";
        store.Save(item);
        var environment = store.CreateEnvironment(workspace, "Staging");
        environment.Variables.Add(new() { Key = "base", Value = "https://" + SecretValue + ".example.com", Secret = true });
        store.Save(environment);
        return root;
    }

    public const string SecretValue = "s3cret-value-never-shown";

    /// <summary>The workspace's request open in its tab, with its environment active.</summary>
    public static (WorkspaceViewModel Workspace, RequestTabViewModel Tab) OpenRequest(MainViewModel main)
    {
        var workspace = main.Workspace!;
        workspace.SelectedEnvironment = workspace.EnvironmentOptions.First(e => e.Name == "Staging");
        workspace.Open(workspace.Workspace.AllItems().OfType<Core.Model.RequestItem>().Single());
        return (workspace, Assert.IsType<RequestTabViewModel>(workspace.SelectedTab));
    }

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
