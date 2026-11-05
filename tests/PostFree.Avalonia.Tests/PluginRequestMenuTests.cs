using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Plugins' entries in a request's right-click menu, opened as the sidebar opens it.</summary>
[Collection(nameof(SmokeTests))]
public sealed class PluginRequestMenuTests : IDisposable
{
    readonly PluginShellKit _kit = new();

    public void Dispose() => _kit.Dispose();

    static async Task<ContextMenu> OpenMenuOn(Window window, string rowName)
    {
        var sidebar = window.GetVisualDescendants().OfType<SidebarView>().Single();
        ListBoxItem? row = null;
        await PluginShellKit.Until(() => (row = sidebar.Tree.GetRealizedContainers().OfType<ListBoxItem>().FirstOrDefault(r => (r.DataContext as SidebarRow)?.Node.Name == rowName)) is not null, "the row " + rowName);
        row!.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = row });
        await PluginShellKit.Settle(2);
        var key = row.DataContext is SidebarRow { Node.IsRequest: true } ? "RequestMenu" : row.DataContext is SidebarRow { Node.IsCollection: true } ? "CollectionMenu" : "FolderMenu";
        Assert.True(sidebar.Resources.TryGetResource(key, null, out var resource));
        var menu = Assert.IsType<ContextMenu>(resource);
        Assert.True(menu.IsOpen);
        return menu;
    }

    static string Text(MenuItem item) => item.Header as string ?? (item.Header as TextBlock)?.Text ?? "";

    static MenuItem? Group(ContextMenu menu) => menu.Items.OfType<MenuItem>().FirstOrDefault(i => Text(i) == "Test plugin");

    [Fact]
    public Task The_entries_are_under_the_plugins_name_with_nothing_activated_and_a_choice_gets_only_the_requests_info() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id, "ExtensionPointsPlugin", PluginShellKit.ExtensionPoints);
        var (main, window) = await PluginShellKit.OpenWindowAsync(_kit.NewWorkspace());
        main.Workspace!.Sidebar.ExpandAllCommand.Execute(null);

        var menu = await OpenMenuOn(window, "Saved request");
        var group = Assert.IsType<MenuItem>(Group(menu));
        Assert.IsType<Separator>(menu.Items[menu.ItemCount - 2]);
        Assert.Equal(["Inspect request", "Broken entry"], group.Items.OfType<MenuItem>().Select(Text));
        Assert.False(PluginShellKit.Loaded(id));
        Assert.DoesNotContain(_kit.Notices, n => n.Message == "activated");

        group.Items.OfType<MenuItem>().First().Command!.Execute(null);
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n.Message.StartsWith("menu ", StringComparison.Ordinal)), "the handler");
        var seen = _kit.Notices.Single(n => n.Message.StartsWith("menu ", StringComparison.Ordinal)).Message;
        Assert.Equal("menu Saved request|POST|{{base}}/items?key={{token}}|pool=True", seen);
        Assert.Single(_kit.Notices, n => n.Message == "activated");
        menu.Close();
        window.Close();
    });

    [Fact]
    public Task Opening_again_adds_nothing_twice_and_other_menus_have_no_entries() => Sta.Run(async () =>
    {
        await _kit.InstallAndStartAsync(PluginShellKit.NewId(), "ExtensionPointsPlugin", PluginShellKit.ExtensionPoints);
        var (main, window) = await PluginShellKit.OpenWindowAsync(_kit.NewWorkspace());
        main.Workspace!.Sidebar.ExpandAllCommand.Execute(null);

        var menu = await OpenMenuOn(window, "Saved request");
        var count = menu.ItemCount;
        menu.Close();
        menu = await OpenMenuOn(window, "Saved request");
        Assert.Equal(count, menu.ItemCount);
        menu.Close();

        var sidebar = window.GetVisualDescendants().OfType<SidebarView>().Single();
        Assert.True(sidebar.Resources.TryGetResource("CollectionMenu", null, out var other));
        Assert.Null(Group((ContextMenu)other!));
        window.Close();
    });

    [Fact]
    public Task A_throwing_entry_is_a_message_and_the_shell_carries_on() => Sta.Run(async () =>
    {
        await _kit.InstallAndStartAsync(PluginShellKit.NewId(), "ExtensionPointsPlugin", PluginShellKit.ExtensionPoints);
        var (main, window) = await PluginShellKit.OpenWindowAsync(_kit.NewWorkspace());
        main.Workspace!.Sidebar.ExpandAllCommand.Execute(null);

        var menu = await OpenMenuOn(window, "Saved request");
        Group(menu)!.Items.OfType<MenuItem>().Last().Command!.Execute(null);
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n is { Kind: UiNotice.Error } && n.Message.Contains("menu entry exploded", StringComparison.Ordinal)), "the failure message");

        Assert.True(window.IsVisible);
        menu.Close();
        window.Close();
    });

    [Fact]
    public Task With_no_plugin_the_menu_is_as_it_was() => Sta.Run(async () =>
    {
        await _kit.StartAsync();
        var (main, window) = await PluginShellKit.OpenWindowAsync(_kit.NewWorkspace());
        main.Workspace!.Sidebar.ExpandAllCommand.Execute(null);

        var menu = await OpenMenuOn(window, "Saved request");

        Assert.Equal("Response history…", Text(menu.Items.OfType<MenuItem>().Last()));
        Assert.IsType<MenuItem>(menu.Items[menu.ItemCount - 1]);
        menu.Close();
        window.Close();
    });
}
