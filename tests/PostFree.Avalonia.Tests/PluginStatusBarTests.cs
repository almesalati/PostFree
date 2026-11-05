using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Plugins' status bar items in the real shell.</summary>
[Collection(nameof(SmokeTests))]
public sealed class PluginStatusBarTests : IDisposable
{
    const string NoCommand = """{ "statusBarItems": [{ "id": "status", "title": "Kit status" }] }""";

    readonly PluginShellKit _kit = new();

    public void Dispose() => _kit.Dispose();

    static ShellStatusBar Bar(Visual window) => window.GetVisualDescendants().OfType<ShellStatusBar>().Single();

    static Button ItemButton(Visual window) => Bar(window).GetVisualDescendants().OfType<Button>().Single(b => Avalonia.Automation.AutomationProperties.GetName(b)?.Contains("Kit status", StringComparison.Ordinal) == true);

    [Fact]
    public Task With_no_plugins_the_bar_builds_nothing_for_them() => Sta.Run(async () =>
    {
        await _kit.StartAsync();
        var (main, window) = await PluginShellKit.OpenWindowAsync();

        Assert.Empty(main.PluginStatusItems);
        Assert.Empty(Bar(window).GetVisualDescendants().OfType<PluginStatusItemsView>());
        window.Close();
    });

    [Fact]
    public Task The_title_shows_from_the_manifest_with_no_plugin_code_running() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id, "ExtensionPointsPlugin", PluginShellKit.ExtensionPoints);
        var (_, window) = await PluginShellKit.OpenWindowAsync();

        await PluginShellKit.Until(() => PluginShellKit.Texts(Bar(window)).Contains("Kit status"), "the item");
        await PluginShellKit.Settle(5);

        Assert.False(PluginShellKit.Loaded(id));
        Assert.DoesNotContain(_kit.Notices, n => n.Message == "activated");
        window.Close();
    });

    [Fact]
    public Task A_click_runs_the_command_activating_once_and_the_handle_changes_the_text_from_any_thread() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id, "ExtensionPointsPlugin", PluginShellKit.ExtensionPoints);
        var (main, window) = await PluginShellKit.OpenWindowAsync();
        await PluginShellKit.Until(() => PluginShellKit.Texts(Bar(window)).Contains("Kit status"), "the item");

        ItemButton(window).Command!.Execute(null);
        await PluginShellKit.Until(() => PluginShellKit.Texts(Bar(window)).Contains("no request"), "the plugin's text");
        ItemButton(window).Command!.Execute(null);
        await PluginShellKit.Until(() => _kit.Notices.Count(n => n.Message.StartsWith("state ", StringComparison.Ordinal)) == 2, "the second click");
        Assert.Single(_kit.Notices, n => n.Message == "activated");

        main.Find("Tools/Kit/Reset").Command!.Execute(null); // null is the manifest's title again
        await PluginShellKit.Until(() => PluginShellKit.Texts(Bar(window)).Contains("Kit status"), "the title again");
        window.Close();
    });

    [Fact]
    public Task A_flood_of_text_ends_on_the_last_one_with_one_ui_job_at_a_time() => Sta.Run(async () =>
    {
        var service = await _kit.InstallAndStartAsync(PluginShellKit.NewId(), "ExtensionPointsPlugin", PluginShellKit.ExtensionPoints);
        var (main, window) = await PluginShellKit.OpenWindowAsync();

        main.Find("Tools/Kit/Flood").Command!.Execute(null);
        await PluginShellKit.Until(() => PluginShellKit.Texts(Bar(window)).Contains("count 100000"), "the last text");

        var long_ = new string('x', 5000);
        service.StatusBarItems[0].SetText(long_);
        await PluginShellKit.Until(() => service.StatusBarItems[0].Text.Length == 200, "the cap");
        window.Close();
    });

    [Fact]
    public Task With_no_command_a_click_is_the_plugins_first_use() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id, "StateModesPlugin", NoCommand);
        var (_, window) = await PluginShellKit.OpenWindowAsync();
        await PluginShellKit.Until(() => PluginShellKit.Texts(Bar(window)).Contains("Kit status"), "the item");
        Assert.False(PluginShellKit.Loaded(id));

        ItemButton(window).Command!.Execute(null);
        await PluginShellKit.Until(() => PluginShellKit.Loaded(id), "the plugin to load");
        window.Close();
    });

    [Fact]
    public Task A_plugin_that_fails_to_activate_leaves_the_title_and_says_why() => Sta.Run(async () =>
    {
        await _kit.InstallAndStartAsync(PluginShellKit.NewId(), "ThrowingPlugin", NoCommand);
        var (_, window) = await PluginShellKit.OpenWindowAsync();
        await PluginShellKit.Until(() => PluginShellKit.Texts(Bar(window)).Contains("Kit status"), "the item");

        ItemButton(window).Command!.Execute(null);
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n is { Kind: UiNotice.Error } && n.Message.Contains("activation exploded", StringComparison.Ordinal)), "the fault");

        Assert.Contains("Kit status", PluginShellKit.Texts(Bar(window)));
        Assert.True(window.IsVisible);
        window.Close();
    });

    [Fact]
    public async Task Safe_mode_shows_no_items()
    {
        await Sta.Run(async () =>
        {
            await new Core.Plugins.PluginCatalog(_kit.Root).InstallAsync(_kit.Package(PluginShellKit.NewId(), "ExtensionPointsPlugin", PluginShellKit.ExtensionPoints));
            await _kit.StartAsync(safeMode: true);
            var (main, window) = await PluginShellKit.OpenWindowAsync();
            Assert.Empty(main.PluginStatusItems);
            Assert.Empty(Bar(window).GetVisualDescendants().OfType<PluginStatusItemsView>());
            window.Close();
        });
    }
}
