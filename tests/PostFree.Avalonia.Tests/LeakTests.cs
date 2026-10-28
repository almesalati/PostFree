using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Git;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Closed tabs (each kind, with their views), tool windows and command palette results are collected after full GCs.</summary>
[CollectionDefinition(nameof(LeakTests), DisableParallelization = true)]
public sealed class LeakTestsCollection;

/// <remarks>Runs alone: it sets the static AppSettings.Current, other tests' focus changes would interleave on the shared UI thread,
/// and its load would skew their time budgets.</remarks>
[Collection(nameof(LeakTests))]
public sealed class LeakTests
{
    readonly List<WeakReference> _refs = [];

    void Track(object? o)
    {
        if (o is not null) _refs.Add(new(o));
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

    static string Generate(string root)
    {
        var ws = WorkspaceStore.Create(root, "Leaks");
        var store = new WorkspaceStore(root);
        var env = store.CreateEnvironment(ws, "Dev");
        env.Variables = [new() { Key = "baseUrl", Value = "http://127.0.0.1:1" }];
        store.Save(env);
        var col = store.CreateCollection(ws, "Collection");
        var folder = store.CreateFolder(col, "Folder");
        foreach (var kind in Enum.GetValues<RequestKind>())
            for (var i = 0; i < 3; i++)
            {
                var r = store.CreateRequest(folder, $"{kind} {i}", kind);
                r.Url = "{{baseUrl}}/x/" + i;
                store.Save(r);
            }
        var author = new GitAuthor("Leak", "leak@example.com");
        GitSync.Init(root, author).CommitAll("initial", author);
        return root;
    }

    [Fact]
    public Task Closed_tabs_windows_and_palette_results_are_collected() => Sta.Run(async () =>
    {
        var root = Generate(Path.Combine(Path.GetTempPath(), "pf-leaks-" + Guid.NewGuid().ToString("N")));
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var vm = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(vm, settings) { Width = 1400, Height = 900 };
        window.Show();
        await Settle();
        await vm.OpenRecentCommand.ExecuteAsync(root);
        var ws = vm.Workspace!;
        while (ws.Git is null) await Task.Delay(20);
        ws.SelectedEnvironment = ws.EnvironmentOptions[^1];
        var requests = ws.Workspace.AllItems().OfType<RequestItem>().ToList();
        ws.Open(requests[0]); // stays open: closing the others leaves a live neighbour
        await Settle();

        await CloseTabs(window, ws, requests.Skip(1));
        await CloseTabs(window, ws, [ws.Workspace.Collections[0], .. ws.Workspace.AllItems().OfType<Folder>().Where(f => f.Parent is not null)]);
        await CloseTabs(window, ws, null);
        await CloseTabs(window, ws, null, ws.OpenHome); // shown on open (no session): the existing tab
        await Palette(window, vm);
        await Windows(window, vm, ws, requests[1]); // last: nothing focuses after the final window and tab close

        for (var i = 0; i < 3; i++)
        {
            await Task.Delay(200); // debounce timers (variable highlight 150 ms) let go of what they queued
            await Settle(2);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        var alive = _refs.Where(r => r.IsAlive).Select(r => r.Target?.GetType().Name).GroupBy(n => n).Select(g => $"{g.Key} x{g.Count()}").ToList();
        window.Close();
        await Settle();
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Assert.True(alive.Count == 0, $"{_refs.Count(r => r.IsAlive)} of {_refs.Count} closed items still alive: {string.Join(", ", alive)}");
    });

    /// <summary>
    /// Tabs that fall out of the built window (DockShell keeps 8 views) lose their views while staying open: the views are collected.
    /// The open tab's rows used to hold their grids (and with them the whole view) through their change events.
    /// </summary>
    [Fact]
    public Task Evicted_tab_views_are_collected() => Sta.Run(async () =>
    {
        var root = Generate(Path.Combine(Path.GetTempPath(), "pf-leaks-" + Guid.NewGuid().ToString("N")));
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var vm = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(vm, settings) { Width = 1400, Height = 900 };
        window.Show();
        await Settle();
        await vm.OpenRecentCommand.ExecuteAsync(root);
        var ws = vm.Workspace!;
        var requests = ws.Workspace.AllItems().OfType<RequestItem>().ToList(); // 12: the first 4 shown are evicted by the last 4
        var grids = 0;
        foreach (var (request, i) in requests.Select((r, i) => (r, i)))
        {
            ws.Open(request);
            await Settle(6);
            if (i >= 4) continue;
            foreach (var view in window.GetVisualDescendants().OfType<DocumentChrome>().Where(v => v.DataContext == ws.SelectedTab))
            {
                Track(view);
                grids += view.GetVisualDescendants().OfType<KeyValueGrid>().Count();
            }
        }
        for (var i = 0; i < 3; i++)
        {
            await Task.Delay(200);
            await Settle(2);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        var alive = _refs.Count(r => r.IsAlive);
        window.Close();
        await Settle();
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Assert.True(_refs.Count == 4 && grids >= 4, $"tracked {_refs.Count} views with {grids} grids");
        Assert.True(alive == 0, $"{alive} of {_refs.Count} evicted views still alive");
    });

    /// <summary>Opens each item (else <paramref name="open"/>, environments by default) in a tab, renders it, touches its sub-tabs, then closes it.</summary>
    async Task CloseTabs(Window window, WorkspaceViewModel ws, IEnumerable<TreeItem>? items, Action? open = null)
    {
        foreach (var item in items?.ToList() ?? [null!])
        {
            if (item is null) (open ?? ws.OpenEnvironments)();
            else ws.Open(item);
            await Settle();
            var tab = ws.SelectedTab!;
            for (var sub = 0; sub < 4; sub++)
            {
                tab.SubTab = sub;
                await Settle();
            }
            Track(tab);
            foreach (var view in window.GetVisualDescendants().OfType<UserControl>().Where(v => v.DataContext == tab)) Track(view);
            await ws.CloseTabAsync(tab);
            await Settle();
            Assert.True(ws.SelectedTab is null || ws.Tabs.Contains(ws.SelectedTab), "the selection moves off a closed tab");
        }
    }

    static Dictionary<object, Window> Shown =>
        (Dictionary<object, Window>)typeof(Ui).GetField("Shown", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    async Task Windows(Window main, MainViewModel vm, WorkspaceViewModel ws, RequestItem request)
    {
        Ui.ShowDialogOverride = async w =>
        {
            w.Show();
            await Settle();
            w.GetVisualDescendants().OfType<InputElement>().FirstOrDefault(c => c.Focusable && c.IsEffectivelyVisible)?.Focus();  // the user clicked in it
            await Settle();
            Track(w);
            Track(w.DataContext);
            w.Close();
            return null;
        };
        try
        {
            ws.Open(request);
            await Settle();
            main.GetVisualDescendants().OfType<UrlBox>().First(b => b.IsEffectivelyVisible).Focus(); // the user was typing a URL
            await Settle();
            var source = new PullRequestTests.FakeSource { Owned = ["main"] };
            Func<Task>[] opens =
            [
                () => { var prs = new PullRequestsViewModel(source); Ui.Show(prs, prs.Dispose); return Task.CompletedTask; },
                () => { vm.ShowWorkspaceHistoryCommand.Execute(null); return Task.CompletedTask; },
                () => vm.ItemHistoryCommand.ExecuteAsync(null),
                () => { ws.ShowUncommittedChanges(); return Task.CompletedTask; },
                () => { ws.ShowBlame(request); return Task.CompletedTask; },
                () => vm.OpenCookiesCommand.ExecuteAsync(null),
                () => { CollectionRunnerViewModel.Open(ws, ws.Workspace.Collections[0]); return Task.CompletedTask; },
                () => { vm.Find(MainViewModel.PreferencesPath).Command!.Execute(null); return Task.CompletedTask; },
            ];
            foreach (var open in opens)
            {
                var before = Shown.Values.ToHashSet();
                await open();
                await Settle(6);
                foreach (var (model, w) in Shown.Where(p => !before.Contains(p.Value)).ToList())
                {
                    w.GetVisualDescendants().OfType<InputElement>().FirstOrDefault(c => c.Focusable && c.IsEffectivelyVisible)?.Focus(); // the user clicked in it
                    await Settle();
                    Track(w);
                    if (model is not PreferencesViewModel) Track(model); // MainViewModel keeps its Preferences view-model
                    w.Close();
                }
                await Settle();
            }
            Track(ws.SelectedTab);
            await ws.CloseTabAsync(ws.SelectedTab!);
            await Settle();
        }
        finally { Ui.ShowDialogOverride = null; }
    }

    async Task Palette(Window window, MainViewModel vm)
    {
        foreach (var (mode, query) in new[] { (PaletteMode.Requests, "http"), (PaletteMode.Commands, "pref") })
        {
            vm.Palette.Open(mode);
            vm.Palette.Query = query;
            await Settle();
            foreach (var item in vm.Palette.Items) Track(item);
            vm.Palette.IsOpen = false;
            await Settle();
        }
        // Replaces the tracked results; a full list reuses every pooled row (a recycled ListBoxItem keeps its last item).
        vm.Palette.Open(PaletteMode.Commands);
        await Settle();
        vm.Palette.IsOpen = false;
        await Settle();
    }
}
