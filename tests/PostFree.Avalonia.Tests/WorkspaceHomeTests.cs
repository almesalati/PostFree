using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

[CollectionDefinition(nameof(WorkspaceHomeTests), DisableParallelization = true)]
public sealed class WorkspaceHomeTestsCollection;

/// <summary>Workspace home: the collection list, its counts, choosing a collection, live updates, single instance, shown on open.</summary>
/// <remarks>Runs alone, as LeakTests: it sets the static AppSettings.Current, and its main windows share the UI thread with the
/// other tests' time budgets.</remarks>
[Collection(nameof(WorkspaceHomeTests))]
public sealed class WorkspaceHomeTests
{
    /// <summary>Collection c has c + 1 folders of 2 requests each; the first one has a description.</summary>
    static string Generate(int collections)
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-home-" + Guid.NewGuid().ToString("N"));
        var ws = WorkspaceStore.Create(root, "Home");
        var store = new WorkspaceStore(root);
        for (var c = 0; c < collections; c++)
        {
            var col = store.CreateCollection(ws, $"Collection {c}");
            if (c == 0)
            {
                col.Description = "The main API";
                store.Save(col);
            }
            for (var f = 0; f <= c; f++)
            {
                var folder = store.CreateFolder(col, $"Folder {f}");
                for (var r = 0; r < 2; r++) store.CreateRequest(folder, $"Request {f}-{r}");
            }
        }
        return root;
    }

    static async Task Settle(int frames = 3)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    static async Task<(MainWindow Window, MainViewModel Main, WorkspaceViewModel Ws)> Open(string root)
    {
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1400, Height = 900 };
        window.Show();
        await Settle();
        await main.OpenRecentCommand.ExecuteAsync(root);
        await Settle(6);
        return (window, main, main.Workspace!);
    }

    static void Close(Window window, string root)
    {
        window.Close();
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static List<ListBoxItem> Cards(Window window) =>
        [.. window.GetVisualDescendants().OfType<WorkspaceHomeView>().Single().GetVisualDescendants().OfType<ListBoxItem>()];

    [Fact]
    public Task Shows_on_open_and_lists_collections_with_counts() => Sta.Run(async () =>
    {
        var root = Generate(3);
        var (window, _, ws) = await Open(root);
        try
        {
            // No session: the home page instead of an empty document area.
            var home = Assert.IsType<WorkspaceHomeViewModel>(ws.SelectedTab);
            Assert.Single(ws.Tabs);
            Assert.Equal(["Collection 0", "Collection 1", "Collection 2"], home.Collections.Select(c => c.Name));
            Assert.Equal(["2 requests · 1 folder", "4 requests · 2 folders", "6 requests · 3 folders"], home.Collections.Select(c => c.Counts));
            Assert.Equal("The main API", home.Collections[0].Description);
            Assert.Equal("3 collections · 12 requests", home.Summary);
            Assert.True(home.Collections[0].IsActive); // the sidebar shows the first one

            var cards = Cards(window);
            Assert.Equal(3, cards.Count);
            Assert.All(cards, c => Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(c))));
            Assert.StartsWith("Collection 0, 2 requests", AutomationProperties.GetName(cards[0]));
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Click_selects_in_the_sidebar_and_enter_opens_settings() => Sta.Run(async () =>
    {
        var root = Generate(3);
        var (window, _, ws) = await Open(root);
        try
        {
            var home = (WorkspaceHomeViewModel)ws.SelectedTab!;
            var card = Cards(window)[2];
            var center = card.TranslatePoint(new Point(card.Bounds.Width / 2, card.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            await Settle();

            Assert.Same(ws.Workspace.Collections[2], ws.Sidebar.ActiveCollection!.Item);
            Assert.Same(home, ws.SelectedTab); // the home page stays
            Assert.True(home.Collections[2].IsActive);
            Assert.False(home.Collections[0].IsActive);

            // The card's padding counts too (the template's grid stops 12 px short of the card's edges).
            foreach (var at in (int[])[1, 2])
            {
                var corner = Cards(window)[at].TranslatePoint(new Point(4, 4), window)!.Value;
                window.MouseDown(corner, MouseButton.Left);
                window.MouseUp(corner, MouseButton.Left);
                await Settle();
                Assert.Same(ws.Workspace.Collections[at], ws.Sidebar.ActiveCollection!.Item);
            }

            // Arrow up moves the cursor only; Enter shows that collection and opens its settings.
            window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
            await Settle();
            Assert.Same(home.Collections[1], home.Current);
            Assert.Same(ws.Workspace.Collections[2], ws.Sidebar.ActiveCollection!.Item);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await Settle();
            Assert.Same(ws.Workspace.Collections[1], ws.Sidebar.ActiveCollection!.Item);
            Assert.Same(ws.Workspace.Collections[1], Assert.IsType<FolderTabViewModel>(ws.SelectedTab).Item);
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Boxes_wrap_and_work_as_the_list_does() => Sta.Run(async () =>
    {
        var root = Generate(6);
        var (window, _, ws) = await Open(root);
        try
        {
            var home = (WorkspaceHomeViewModel)ws.SelectedTab!;
            double[] Lefts() => [.. Cards(window).Select(c => c.Bounds.X).Distinct()];
            Assert.Single(Lefts());
            home.ShowBoxes = true;
            await Settle();
            Assert.True(AppSettings.Current!.CollectionsAsBoxes);
            Assert.Equal(6, Cards(window).Count);
            Assert.True(Lefts().Length > 1, "boxes sit side by side");

            var card = Cards(window)[2];
            var center = card.TranslatePoint(new Point(card.Bounds.Width / 2, card.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            await Settle();
            Assert.Same(ws.Workspace.Collections[2], ws.Sidebar.ActiveCollection!.Item);
            window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
            await Settle();
            Assert.Same(home.Collections[1], home.Current);

            home.ShowBoxes = false;
            await Settle();
            Assert.Single(Lefts());
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Right_click_shows_the_collection_and_opens_its_sidebar_menu() => Sta.Run(async () =>
    {
        var root = Generate(3);
        var (window, _, ws) = await Open(root);
        try
        {
            var card = Cards(window)[2];
            var center = card.TranslatePoint(new Point(card.Bounds.Width / 2, card.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Right);
            window.MouseUp(center, MouseButton.Right);
            await Settle();

            var node = ws.FindNode(ws.Workspace.Collections[2])!;
            Assert.Same(node, ws.Sidebar.ActiveCollection); // shown first, so Rename edits it in the sidebar's header
            var view = window.GetVisualDescendants().OfType<WorkspaceHomeView>().Single();
            Assert.True(view.TryFindResource("CollectionMenu", out var resource));
            var menu = Assert.IsType<ContextMenu>(resource);
            Assert.True(menu.IsOpen);
            Assert.Same(node, menu.DataContext);
            MenuItem Item(string header) => menu.Items.OfType<MenuItem>().Single(i => (string)i.Header! == header);
            Assert.Same(node.BeginRenameCommand, Item("Rename").Command);
            Assert.Same(node.DuplicateCommand, Item("Duplicate").Command);
            Assert.Same(node.DeleteCommand, Item("Delete").Command);

            Item("Rename").Command!.Execute(null);
            Assert.True(ws.Sidebar.IsRenamingActive);
            node.CancelRenameCommand.Execute(null);
            menu.Close();
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Updates_live_and_stays_a_single_tab() => Sta.Run(async () =>
    {
        var root = Generate(2);
        var (window, main, ws) = await Open(root);
        try
        {
            var home = (WorkspaceHomeViewModel)ws.SelectedTab!;
            var created = await ws.NewCollectionAsync();
            await Settle();
            Assert.Equal(3, home.Collections.Count);
            Assert.Equal("0 requests · 0 folders", home.Collections[2].Counts);

            var node = ws.FindNode(created!)!; // a new collection starts in rename mode, as the user would finish it
            node.EditName = "Payments";
            node.CommitRenameCommand.Execute(null);
            while (created!.Name != "Payments") await Task.Delay(10);
            await ws.NewRequestAsync(created!, RequestKind.Http);
            await Settle();
            Assert.Equal("Payments", home.Collections[2].Name);
            Assert.Equal("1 request · 0 folders", home.Collections[2].Counts);
            Assert.Equal("3 collections · 7 requests", home.Summary);
            Assert.Contains(Cards(window), c => AutomationProperties.GetName(c)!.StartsWith("Payments, 1 request"));

            await ws.DeleteCoreAsync(ws.Workspace.Collections[0]);
            await Settle();
            Assert.Equal(["Collection 1", "Payments"], home.Collections.Select(c => c.Name));

            // Menu / palette / shortcut entry and the sidebar button all reuse the one tab.
            main.Find("Workspace/Home").Command!.Execute(null);
            ws.OpenHome();
            Assert.Single(ws.Tabs.OfType<WorkspaceHomeViewModel>());
            Assert.Same(home, ws.SelectedTab);
        }
        finally { Close(window, root); }
    });

    /// <summary>Opening the home page on the UI perf workspace (2,000 requests): wall time to the rendered frame.</summary>
    [Fact(Explicit = true)]
    public Task Perf_open_home_on_the_perf_workspace() => Sta.Run(async () =>
    {
        var root = UiPerfTests.Generate(Path.Combine(Path.GetTempPath(), "pf-home-perf-" + Guid.NewGuid().ToString("N")));
        var (window, _, ws) = await Open(root);
        var stalls = new System.Collections.Concurrent.ConcurrentQueue<double>();
        Perf.StartWatchdog(Dispatcher.UIThread, stalls.Enqueue, 0, 2);
        try
        {
            var requests = ws.Workspace.AllItems().OfType<RequestItem>().ToList();
            ws.Open(requests[0]);
            await Settle(6);
            // The environments tab (a small document) is the reference for what any new document tab costs here.
            foreach (var (name, open) in new (string, Action)[] { ("workspace home", ws.OpenHome), ("environments (reference)", ws.OpenEnvironments), ("switch to a built tab (floor)", () => ws.SelectedTab = ws.Tabs[^1]) })
            {
                List<double> sync = [], wall = [], worst = [];
                for (var i = 0; i < 10; i++)
                {
                    if (name.StartsWith("switch")) { if (ws.Tabs.Count < 2) ws.Open(requests[1]); }
                    else if (ws.Tabs.FirstOrDefault(t => t is WorkspaceHomeViewModel or EnvironmentsTabViewModel) is { } open1) await ws.CloseTabAsync(open1);
                    ws.SelectedTab = ws.Tabs[0];
                    await Settle(6);
                    stalls.Clear();
                    var t = Stopwatch.GetTimestamp();
                    open();
                    sync.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                    await Settle(3);
                    wall.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                    worst.Add(stalls.IsEmpty ? 0 : stalls.Max());
                }
                sync.Sort();
                wall.Sort();
                worst.Sort();
                var line = $"UIPERF open {name,-26} (4 collections, 2,000 requests) view-model + dock p50 {sync[5]:0.0} ms; to 3rd rendered frame p50 {wall[5]:0.0} ms max {wall[^1]:0.0} ms; worst UI step p50 {worst[5]:0} max {worst[^1]:0} ms";
                TestContext.Current.TestOutputHelper?.WriteLine(line);
                Console.WriteLine(line);
            }
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Clicking_the_house_five_times_says_oops() => Sta.Run(async () =>
    {
        var root = Generate(1);
        var (window, _, ws) = await Open(root);
        var toasts = new List<string>();
        Ui.NotifyOverride = (title, _, _) => toasts.Add(title);
        try
        {
            ws.OpenHome();
            await Settle(6);
            var house = window.GetVisualDescendants().OfType<FluentIcons.Avalonia.SymbolIcon>().Single(i => i.Name == "House");
            var at = house.TranslatePoint(new Point(house.Bounds.Width / 2, house.Bounds.Height / 2), window)!.Value;
            for (var i = 0; i < 5; i++)
            {
                Assert.DoesNotContain("Oops", toasts);
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
            }
            Assert.Contains("Oops", toasts);
            Assert.Equal(FluentIcons.Common.Symbol.Heart, house.Symbol);
            await ws.FlushOnExit();
        }
        finally
        {
            Ui.NotifyOverride = null;
            Close(window, root);
        }
    });
}
