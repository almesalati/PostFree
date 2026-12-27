using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Server;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>A change in one part of the window shows in the others: tabs and the tree, history, monitors and their badge, the runner.</summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class UiSyncTests
{
    static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Sta.Idle(20);
        Assert.True(condition(), what);
    }

    static Task Run(Action<WorkspaceStore, Workspace> fill, Func<MainViewModel, WorkspaceViewModel, Window, Task> test) => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-sync-" + Guid.NewGuid().ToString("N"));
        Window? window = null;
        MainViewModel? main = null;
        try
        {
            fill(new WorkspaceStore(root), WorkspaceStore.Create(root, "Sync"));
            var settings = new AppSettings();
            AppSettings.Current = settings;
            main = new MainViewModel(settings, new ServerSession(settings));
            window = new MainWindow(main, settings) { Width = 1200, Height = 800 };
            window.Show();
            await main.OpenRecentCommand.ExecuteAsync(root);
            await test(main, main.Workspace!, window);
        }
        finally
        {
            if (main?.Workspace is { } ws) await ws.FlushOnExit();
            if (window is not null) await PluginShellKit.CloseAsync(window);
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    [Fact]
    public Task The_tree_follows_the_active_tab() => Run((store, ws) =>
    {
        var shop = store.CreateCollection(ws, "Shop");
        for (var i = 0; i < 60; i++) store.CreateRequest(shop, $"S{i:00}");
        store.CreateRequest(store.CreateFolder(shop, "Inner"), "Hidden");
        store.CreateRequest(store.CreateCollection(ws, "Bank"), "B0");
    }, async (_, ws, window) =>
    {
        TreeItem Item(string name) => ws.Workspace.AllItems().Single(i => i.Name == name);
        TreeNodeViewModel[] Selected() => [.. ws.Workspace.AllItems().Select(ws.FindNode).OfType<TreeNodeViewModel>().Where(n => n.IsSelected)];
        await Until(() => window.GetVisualDescendants().OfType<ListBox>().Any(l => l.Name == "Tree"), "the tree");
        var tree = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "Tree");
        string? Row() => (tree.SelectedItem as SidebarRow)?.Node.Name;

        ws.Open(Item("S01"));
        var first = ws.SelectedTab;
        await Until(() => Row() == "S01", "the first tab's row");
        ws.Open(Item("S59"));
        await Until(() => Row() == "S59" && tree.ContainerFromIndex(tree.SelectedIndex) is not null, "the last row, scrolled into view");
        Assert.False(tree.IsKeyboardFocusWithin);

        ws.Open(Item("B0")); // another collection: its row comes with the rebuilt list
        await Until(() => Row() == "B0", "the other collection's row");
        ws.SelectedTab = first;
        await Until(() => Row() == "S01", "back on the first tab");
        Assert.Equal("S01", Assert.Single(Selected()).Name);

        ws.Open(Item("Hidden")); // its folder is collapsed and stays so
        await Until(() => tree.SelectedIndex < 0, "no row");
        Assert.False(ws.FindNode(Item("Inner"))!.IsExpanded);
        Assert.Equal("Hidden", Assert.Single(Selected()).Name);
        ws.FindNode(Item("Inner"))!.IsExpanded = true;
        await Until(() => Row() == "Hidden", "the row once its folder opens");

        ws.Sidebar.FollowActiveTab = false;
        ws.SelectedTab = first;
        await Sta.Idle(100);
        Assert.Equal("Hidden", Row());
    });

    [Fact]
    public Task History_follows_its_requests() => Run((store, ws) =>
    {
        var shop = store.CreateCollection(ws, "Shop");
        foreach (var name in new[] { "Keep", "Drop" })
        {
            var id = store.CreateRequest(shop, name).Id;
            var dir = Directory.CreateDirectory(Path.Combine(store.Root, WorkspaceStore.LocalDir, "responses", id.ToString("N")));
            File.WriteAllText(Path.Combine(dir.FullName, DateTimeOffset.UtcNow.Ticks + ".json"), "{}");
        }
    }, async (_, ws, _) =>
    {
        await Until(() => ws.Sidebar.History.Count == 2, "the saved history");
        var keep = ws.Workspace.AllItems().OfType<RequestItem>().Single(r => r.Name == "Keep");
        keep.Method = "POST";
        ws.Store.Save(keep);
        ws.ItemSaved(keep, keep.Name, ws);
        Assert.Equal("POST", ws.Sidebar.History.Single(h => h.Id == keep.Id).Badge);

        var drop = ws.Workspace.AllItems().OfType<RequestItem>().Single(r => r.Name == "Drop");
        ws.ApplyRemoteDelete(Path.GetRelativePath(ws.Workspace.Root, drop.Path));
        Assert.Equal(keep.Id, Assert.Single(ws.Sidebar.History).Id);
    });

    [Fact]
    public Task The_runner_window_shows_the_environment_the_next_run_uses() => Run((store, ws) =>
    {
        store.CreateRequest(store.CreateCollection(ws, "Shop"), "List");
        store.CreateEnvironment(ws, "Dev");
    }, async (_, ws, _) =>
    {
        var shown = (Dictionary<object, Window>)typeof(Ui).GetField("Shown", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        CollectionRunnerViewModel.Open(ws, ws.Workspace.Collections.Single());
        var (_, window) = shown.Single(s => s.Key is CollectionRunnerViewModel);
        await Until(() => Texts().Contains("No environment"), "no environment at first");
        ws.SetActiveEnvironment(ws.Workspace.Environments.Single());
        await Until(() => Texts().Contains("Dev"), "the environment switched to");
        window.Close();

        IEnumerable<string?> Texts() => window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text);
    });

    [Fact]
    public Task Monitors_show_in_the_sidebar_and_the_badge() => Run((store, ws) =>
    {
        var monitor = store.CreateMonitor(ws, "Nightly", store.CreateCollection(ws, "Shop").Id);
        var failed = new MonitorRunDto(Guid.NewGuid(), Guid.Empty, monitor.Id, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(1), 2, 1, 1, 0, []);
        var dir = Directory.CreateDirectory(Path.Combine(store.Root, WorkspaceStore.LocalDir));
        File.WriteAllText(Path.Combine(dir.FullName, "monitor-runs.json"),
            JsonSerializer.Serialize(new Dictionary<Guid, List<MonitorRunDto>> { [monitor.Id] = [failed] }, WorkspaceStore.Json));
    }, async (main, ws, _) =>
    {
        await Until(() => main.FailingMonitors == 1 && ws.Sidebar.Monitors is [{ State: "failed" }], "the last session's failed run");
        var shop = ws.Workspace.Collections.Single();
        var monitor = ws.Workspace.Monitors.Single();

        ws.SaveMonitor(monitor, "Nightly", shop, null, 5, enabled: false);
        Assert.Equal("off", Assert.Single(ws.Sidebar.Monitors).State);
        Assert.Equal(0, main.FailingMonitors);
        ws.SaveMonitor(monitor, "Hourly", shop, null, 60, enabled: true);
        Assert.Equal("Hourly", Assert.Single(ws.Sidebar.Monitors).Name);
        Assert.Equal(1, main.FailingMonitors);

        ws.DeleteMonitor(monitor);
        Assert.Empty(ws.Sidebar.Monitors);
        Assert.Equal(0, main.FailingMonitors);
    });
}
