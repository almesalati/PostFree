using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PostFree.Core.Storage;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>A collection's (and a folder's) page has its sidebar row's menu: the same entries, keys and commands, on its node.</summary>
[Collection(nameof(SmokeTests))] // the shell's statics
public sealed class FolderMenuTests
{
    static ContextMenu MenuOf(FolderView page, string key)
    {
        Assert.True(page.TryFindResource(key, out var menu));
        return Assert.IsType<ContextMenu>(menu);
    }

    static string[] Headers(ContextMenu menu) => [.. menu.Items.OfType<MenuItem>().Select(i => (string)i.Header!)];

    [Fact]
    public Task The_collection_page_opens_the_sidebar_collection_menu_on_its_node() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-foldermenu-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Menus");
            var store = new WorkspaceStore(root);
            store.CreateFolder(store.CreateCollection(created, "Shop"), "Orders");
            var (main, window) = await PluginShellKit.OpenWindowAsync(root);
            var ws = main.Workspace!;
            ViewModels.TreeNodeViewModel Node(string name) => ws.FindNode(ws.Workspace.AllItems().Single(i => i.Name == name))!;
            var node = Node("Shop");
            var sidebar = window.GetVisualDescendants().OfType<SidebarView>().Single();
            Assert.True(sidebar.TryFindResource("CollectionMenu", out var sidebarMenu));

            node.OpenCommand.Execute(null);
            FolderView? page = null;
            await PluginShellKit.Until(() => (page = window.GetVisualDescendants().OfType<FolderView>().FirstOrDefault(v => v.IsEffectivelyVisible)) is not null, "the collection page");

            // The More button: the collection's menu under it, on the collection's node.
            page!.MoreButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PluginShellKit.Settle(3);
            var menu = MenuOf(page, "CollectionMenu");
            Assert.True(menu.IsOpen);
            Assert.NotSame(sidebarMenu, menu);
            Assert.Same(node, menu.DataContext);
            Assert.Equal(Headers((ContextMenu)sidebarMenu!), Headers(menu));
            Assert.Contains("Run collection…", Headers(menu));
            MenuItem Item(string header) => menu.Items.OfType<MenuItem>().Single(i => (string)i.Header! == header);
            Assert.Same(node.OpenCommand, Item("Open settings").Command);
            Assert.Same(node.RunCommand, Item("Run collection…").Command);
            Assert.Same(node.BeginRenameCommand, Item("Rename").Command);
            Assert.Same(node.DuplicateCommand, Item("Duplicate").Command);
            Assert.Same(node.DeleteCommand, Item("Delete").Command);
            Assert.NotNull(Item("Rename").InputGesture);
            Assert.Equal(((ContextMenu)sidebarMenu!).Items.OfType<MenuItem>().Select(i => i.InputGesture?.ToString()), menu.Items.OfType<MenuItem>().Select(i => i.InputGesture?.ToString()));
            menu.Close();

            // The context-menu key (no pointer) in the header: the same menu.
            page.Header.RaiseEvent(new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = page.Header });
            await PluginShellKit.Settle(3);
            Assert.True(menu.IsOpen);
            menu.Close();

            // A folder's page: the folder menu.
            Node("Orders").OpenCommand.Execute(null);
            await PluginShellKit.Until(() => (page = window.GetVisualDescendants().OfType<FolderView>().FirstOrDefault(v => v.IsEffectivelyVisible && v.DataContext is ViewModels.FolderTabViewModel { IsCollection: false })) is not null, "the folder page");
            page!.MoreButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PluginShellKit.Settle(3);
            var folderMenu = MenuOf(page, "FolderMenu");
            Assert.True(folderMenu.IsOpen);
            Assert.Same(Node("Orders"), folderMenu.DataContext);
            Assert.Contains("Run folder…", Headers(folderMenu));
            folderMenu.Close();
            await ws.FlushOnExit();
            await PluginShellKit.CloseAsync(window);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });
}
