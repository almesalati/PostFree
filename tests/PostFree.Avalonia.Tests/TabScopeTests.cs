using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Only this collection's tabs: the tab strip follows the sidebar's collection. And: a history entry's request goes back in the editor.</summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class TabScopeTests
{
    static Task Run(Func<MainViewModel, WorkspaceViewModel, Window, Task> test) => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-scope-" + Guid.NewGuid().ToString("N"));
        Window? window = null;
        MainViewModel? main = null;
        try
        {
            var (store, created) = (new WorkspaceStore(root), WorkspaceStore.Create(root, "Scope"));
            foreach (var name in (string[])["Shop", "Bank", "Empty"])
            {
                var c = store.CreateCollection(created, name);
                if (name != "Empty") for (var i = 0; i < 3; i++) store.CreateRequest(c, $"{name[0]}{i}");
            }
            var settings = new AppSettings { FilePath = root + ".settings.json" };
            AppSettings.Current = settings;
            main = new MainViewModel(settings, new ServerSession(settings));
            window = new MainWindow(main, settings) { Width = 1200, Height = 800 };
            window.Show();
            await main.OpenRecentCommand.ExecuteAsync(root);
            await Sta.Idle(100);
            await test(main, main.Workspace!, window);
        }
        finally
        {
            if (main?.Workspace is { } ws) await ws.FlushOnExit();
            if (window is not null) await PluginShellKit.CloseAsync(window);
            try { File.Delete(root + ".settings.json"); Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    static T Item<T>(WorkspaceViewModel ws, string name) where T : TreeItem => ws.Workspace.AllItems().OfType<T>().Single(i => i.Name == name);

    [Fact]
    public Task The_strip_shows_the_sidebar_collections_tabs() => Run(async (main, ws, window) =>
    {
        var shell = window.GetVisualDescendants().OfType<DockShell>().Single();
        string Strip() => string.Join(" ", ((Dock.Model.Core.IDock)shell.DockFactory.FindDockable(shell.DockRoot!, d => d.Id == DockShell.DocumentsId)!).VisibleDockables!.Select(d => d.Title));
        async Task Shows(string strip, string? selected)
        {
            await Sta.Idle(50);
            Assert.Equal((strip, selected), (Strip(), ws.SelectedTab?.Title));
        }
        foreach (var name in (string[])["S0", "S1", "S2", "B0", "B1"]) ws.Open(Item<RequestItem>(ws, name));
        await Shows("Home S0 S1 S2 B0 B1", "B1");

        ws.Sidebar.ScopeTabs = true;
        await Shows("Home B0 B1", "B1");
        Assert.Equal(6, ws.Tabs.Count); // hidden, not closed

        // Picking the collection: its last used tab; opening an item elsewhere switches the collection, even if the sidebar needn't follow.
        ws.Open(Item<RequestItem>(ws, "S1"));
        await Shows("Home S0 S1 S2", "S1");
        ws.Sidebar.SelectCollection(Item<Folder>(ws, "Bank"));
        await Shows("Home B0 B1", "B1");
        ws.Sidebar.FollowActiveTab = false;
        ws.Open(Item<RequestItem>(ws, "S2"));
        await Shows("Home S0 S1 S2", "S2");
        Assert.Equal("Shop", ws.Sidebar.ActiveCollection!.Name);

        // Stepping and closing stay in the strip.
        main.StepTabCommand.Execute(1);
        await Shows("Home S0 S1 S2", "Home");
        main.GoToTabCommand.Execute(9);
        await Shows("Home S0 S1 S2", "S2");
        await ws.CloseTabAsync(ws.SelectedTab!);
        await Shows("Home S0 S1", "S1");

        // Nothing of its own open: a tab of no collection, or none at all.
        ws.Sidebar.SelectCollection(Item<Folder>(ws, "Empty"));
        await Shows("Home", "Home");
        await ws.CloseTabAsync(ws.SelectedTab!);
        await Shows("", null);
        ws.Sidebar.SelectCollection(null);
        await Shows("S0 S1 B0 B1", null);

        ws.Sidebar.SelectCollection(Item<Folder>(ws, "Bank"));
        await main.CloseAllTabsCommand.ExecuteAsync(null);
        Assert.Equal(["S0", "S1"], ws.Tabs.Select(t => t.Title));
        ws.Sidebar.ScopeTabs = false;
        await Shows("S0 S1", null);
    });

    [Fact]
    public Task A_past_responses_request_goes_back_in_the_editor() => Run(async (_, ws, _) =>
    {
        var item = Item<RequestItem>(ws, "S0");
        ws.Open(item);
        var tab = (RequestTabViewModel)ws.SelectedTab!;
        async Task Send(string url, string body)
        {
            (tab.Method, tab.Url, tab.BodyMode, tab.BodyRaw) = ("POST", url, BodyMode.Json, body);
            var request = tab.BuildRequest();
            var data = new ResponseData(200, "OK", [], "{}"u8.ToArray(), TimeSpan.Zero, "application/json") { SentMethod = "POST", SentBody = body, SentHeaders = [] };
            var response = new ResponseViewModel(data, null, [], []);
            response.Attach(ws.Workspace.Root, item.Id);
            tab.Response = response;
            response.OnSent(request, url, new RunResult(request, data, [], [], null), []);
            for (var i = 0; i < 200 && response.History.Count == 0; i++) await Sta.Idle(10);
        }
        await Send("http://x/{{one}}?a=1", """{"n":1}""");
        tab.Save();
        await Send("http://x/two", """{"n":2}""");
        tab.Save();
        tab.Description = "kept";
        tab.Save();

        var pane = tab.Response!;
        Assert.Equal(2, pane.History.Count);
        await pane.ViewEntryCommand.ExecuteAsync(pane.History[1]);
        Assert.True(pane.Shown.HasRequest);
        Assert.Equal("POST http://x/{{one}}?a=1", pane.Shown.RequestLine);

        await tab.RestoreRequestCommand.ExecuteAsync(null); // the entry being viewed
        Assert.Equal(("http://x/{{one}}?a=1", """{"n":1}""", "kept"), (tab.Url, tab.BodyRaw, tab.Description));
        Assert.Equal("a", Assert.Single(tab.Params).Key);
        Assert.True(tab.IsDirty);
        Assert.Equal("http://x/two", item.Url); // only the editor

        tab.Reload();
        await tab.RestoreRequestCommand.ExecuteAsync(pane.History[0]);
        Assert.False(tab.IsDirty); // the same as the saved one
    });
}
