using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The Remote hosts pane's and table's UI-thread steps with thousands of hosts, the pane shown, skipped by default. Run in Release:
/// dotnet test --project tests/PostFree.Avalonia.Tests -c Release -- --explicit only --filter-class *HostsPerfTests
/// </summary>
[Collection(nameof(HostsTests))] // sets the static AppSettings.Current, shows main windows
public sealed class HostsPerfTests
{
    static readonly int Count = int.TryParse(Environment.GetEnvironmentVariable("PF_HOSTS"), out var n) ? n : 3000;
    static readonly MethodInfo Apply = typeof(HostsViewModel).GetMethod("Apply", BindingFlags.Instance | BindingFlags.NonPublic)!;
    static readonly MethodInfo Flatten = typeof(HostsViewModel).GetMethod("Flatten", BindingFlags.Instance | BindingFlags.NonPublic)!;
    static readonly MethodInfo SetReach = typeof(HostsViewModel).GetMethod("SetReach", BindingFlags.Instance | BindingFlags.NonPublic)!;

    static async Task Settle()
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    sealed class Timer
    {
        public List<string> Report { get; } = [];

        /// <summary>The call alone: what runs after it (posted steps, layout) goes untimed.</summary>
        public void Time(string what, Action step) => Measure(what, step, whole: false);

        /// <summary>The call, every job it posted and the layout and render that follow: the most the UI thread does for it.</summary>
        public void Whole(string what, Action step) => Measure(what, step, whole: true);

        void Measure(string what, Action step, bool whole)
        {
            var times = new List<double>();
            for (var i = 0; i < 5; i++)
            {
                var t = Stopwatch.GetTimestamp();
                step();
                if (!whole) times.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                if (whole) times.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
            }
            times.Sort();
            Report.Add($"{what}: median {times[2]:0.0} ms, worst {times[^1]:0.0} ms");
        }

        /// <summary>The steps the UI thread takes one by one, which is what the 50 ms limit is about: the call, the jobs it posted, the layout pass, the render.</summary>
        public void Steps(string what, Control root, Action step)
        {
            var (call, posted, layout, render) = (new List<double>(), new List<double>(), new List<double>(), new List<double>());
            for (var i = 0; i < 5; i++)
            {
                var t = Stopwatch.GetTimestamp();
                step();
                call.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                t = Stopwatch.GetTimestamp();
                Dispatcher.UIThread.RunJobs(DispatcherPriority.Normal);
                posted.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                t = Stopwatch.GetTimestamp();
                root.UpdateLayout();
                layout.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                t = Stopwatch.GetTimestamp();
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                render.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
            }
            static string Mid(List<double> times)
            {
                times.Sort();
                return $"{times[2]:0.0}/{times[^1]:0.0}";
            }
            Report.Add($"{what}: call {Mid(call)}, posted {Mid(posted)}, layout {Mid(layout)}, render {Mid(render)} (median/worst ms)");
        }
    }

    /// <summary>A shown main window with the pane on <see cref="Count"/> hosts; the report goes to the console and artifacts/, the rest is cleaned up.</summary>
    static async Task Run(string reportName, Func<MainWindow, HostsViewModel, Timer, Task> steps)
    {
        var scratch = DevPaths.Artifacts ?? Path.GetTempPath();
        foreach (var left in Directory.GetDirectories(scratch, "pf-hostperf-*")) DeleteTree(left);
        var root = Path.Combine(scratch, "pf-hostperf-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Perf");
        var store = new WorkspaceStore(root);
        string[] labels = ["web", "db", "cache", "edge", "gpu", "batch"], envs = ["prod", "staging", "dev"];
        var groups = Enumerable.Range(0, 30).Select(i => new HostGroup { Name = $"Rack {i:00}", Seq = i }).ToList();
        foreach (var g in groups) store.Save(g, store.HostsPath);
        store.WriteBatched(() =>
        {
            for (var i = 0; i < Count; i++)
                store.Save(new HostModel
                {
                    Name = $"node-{i:0000}", Address = $"10.{i / 65536}.{i / 256 % 256}.{i % 256}", User = "deploy", Seq = i,
                    Labels = [labels[i % labels.Length], labels[i % 5]], Environment = envs[i % envs.Length],
                }, groups[i % groups.Count].Path);
        });

        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1400, Height = 900 };
        window.Show();
        await Settle();
        try
        {
            await main.OpenRecentCommand.ExecuteAsync(root);
            var hosts = main.Workspace!.Hosts;
            await hosts.WhenIdle;
            bool Shown() => window.GetVisualDescendants().OfType<HostsPaneView>().Any(v => v.IsEffectivelyVisible);
            for (var i = 0; i < 2 && !Shown(); i++) // the layout outlives a window: toggling hides a pane an earlier test left showing
            {
                main.TogglePanelCommand.Execute(MainViewModel.HostsPanel);
                await Settle();
            }
            Assert.True(Shown()); // hidden, the steps would measure nothing but the view-model
            var timer = new Timer();
            await steps(window, hosts, timer);
            var text = string.Join(Environment.NewLine, timer.Report);
            Console.WriteLine(text);
            File.WriteAllText(Path.Combine(scratch, reportName), text);
            Assert.Equal(Count, hosts.Hosts.Count);
        }
        finally
        {
            Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false);
            Ui.ContentDialogOverride = _ => Task.FromResult(FluentAvalonia.UI.Controls.FAContentDialogResult.Primary);
            try { window.Close(); }
            finally { (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null); }
            DeleteTree(root);
        }
    }

    /// <summary>A workspace holds a git repository, whose object files are read-only.</summary>
    static void DeleteTree(string root)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [Fact(Explicit = true)]
    public Task Pane_steps() => Sta.Run(() => Run("pf-hostperf.txt", async (window, hosts, timer) =>
    {
        var t0 = Stopwatch.GetTimestamp();
        await hosts.ReloadAsync();
        timer.Report.Add($"reload, wall: {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:0} ms ({hosts.Hosts.Count} hosts, {hosts.Rows.Count} rows)");
        timer.Time("apply a read tree (UI thread)", () => Apply.Invoke(hosts, [hosts.Tree]));
        timer.Steps("apply a read tree, with its layout", window, () => Apply.Invoke(hosts, [hosts.Tree]));

        var chip = hosts.Chips.First(c => c.Name == "gpu");
        timer.Time("toggle a chip", () => hosts.ToggleChipCommand.Execute(chip));
        if (chip.IsActive) hosts.ToggleChipCommand.Execute(chip);

        var host = hosts.Hosts[10];
        timer.Time("toggle a favourite", () => hosts.SetFavorite(host, !hosts.IsFavorite(host)));
        timer.Time("mark used", () => hosts.MarkUsed(host));

        var folder = hosts.Rows.First(r => r.Group is not null);
        timer.Time("collapse or expand a folder", () => hosts.ToggleCommand.Execute(hosts.Rows.First(r => r.Group?.Id == folder.Group!.Id)));

        hosts.ClearFiltersCommand.Execute(null);
        string[] searches = ["nde12", "nde13"];
        var turn = 0;
        timer.Time("search, fuzzy, another result each time", () =>
        {
            hosts.Filter = searches[turn++ % 2];
            Flatten.Invoke(hosts, null);
        });
        timer.Report.Add($"search rows: {hosts.Rows.Count}");
        await Task.Delay(300); // the debounced flatten of the last change
        await Settle();
        hosts.Filter = "";
        await Task.Delay(50);
        await Settle();
    }));

    [Fact(Explicit = true)]
    public Task Table_steps() => Sta.Run(() => Run("pf-hostperf-table.txt", async (window, hosts, timer) =>
    {
        var report = timer.Report;
        FilterChip Chip() => hosts.Chips.First(c => c.Name == "gpu");
        void Untoggle()
        {
            if (Chip().IsActive) hosts.ToggleChipCommand.Execute(Chip());
            Dispatcher.UIThread.RunJobs();
        }

        HostsTableTabViewModel OpenSteps(string what)
        {
            var t = Stopwatch.GetTimestamp();
            double Lap()
            {
                var ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                t = Stopwatch.GetTimestamp();
                return ms;
            }
            var opened = hosts.OpenTableTab();
            var call = Lap();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Normal);
            var posted = Lap();
            window.UpdateLayout();
            var layout = Lap();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
            var render = Lap();
            // The rows' steps run one after the other here: the time between layout passes is what each took.
            var shown = window.GetVisualDescendants().OfType<HostsTableView>().Single(v => v.IsEffectivelyVisible);
            List<double> steps = [];
            void Passed(object? sender, EventArgs e) => steps.Add(Lap());
            shown.LayoutUpdated += Passed;
            Lap();
            Dispatcher.UIThread.RunJobs();
            shown.LayoutUpdated -= Passed;
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            report.Add($"{what}: call {call:0.0}, posted {posted:0.0}, layout {layout:0.0}, render {render:0.0}, then {steps.Count} passes for the rows: {string.Join(", ", steps.Select(ms => ms.ToString("0.0")))} ms");
            return opened;
        }

        // The table closed: the pane's own steps against their baselines. The same steps with it open come below.
        timer.Time("closed, apply a read tree", () => Apply.Invoke(hosts, [hosts.Tree]));
        timer.Steps("closed, apply a read tree", window, () => Apply.Invoke(hosts, [hosts.Tree]));

        timer.Time("closed, toggle a chip", () => hosts.ToggleChipCommand.Execute(Chip()));
        Untoggle();

        var tab = OpenSteps("open, cold");
        await Settle();
        var view = window.GetVisualDescendants().OfType<HostsTableView>().Single(v => v.IsEffectivelyVisible);
        var table = view.GetVisualDescendants().OfType<DataGrid>().Single();
        report.Add($"table: {tab.Rows.Count} rows, {table.GetVisualDescendants().OfType<DataGridRow>().Count()} row controls");
        DataGridColumn Column(string id) => table.Columns.First(c => Equals(c.Tag, id));

        timer.Time("open, apply a read tree (pane's step)", () => Apply.Invoke(hosts, [hosts.Tree]));
        timer.Steps("open, apply a read tree", window, () => Apply.Invoke(hosts, [hosts.Tree]));
        timer.Time("open, toggle a chip (pane's step)", () => hosts.ToggleChipCommand.Execute(Chip()));
        Untoggle();
        timer.Steps("open, toggle a chip", window, () => hosts.ToggleChipCommand.Execute(Chip()));
        Untoggle();

        string[] searches = ["nde12", "nde13"];
        var turn = 0;
        timer.Steps("open, search, fuzzy", window, () =>
        {
            hosts.Filter = searches[turn++ % 2];
            Flatten.Invoke(hosts, null);
        });
        report.Add($"search rows: {tab.Rows.Count}");
        await Task.Delay(300);
        hosts.Filter = "";
        await Task.Delay(50);
        await Settle();

        foreach (var id in (string[])["name", "address", "folder", "labels", "status"])
        {
            var descending = false;
            timer.Steps($"sort by {id}", window, () => Column(id).Sort((descending = !descending) ? ListSortDirection.Descending : ListSortDirection.Ascending));
        }
        Column("name").Sort(ListSortDirection.Ascending);
        await Settle();

        var at = 0;
        var sorted = (Avalonia.Collections.DataGridCollectionView)table.CollectionView!;
        timer.Steps("sort again, the grid's view alone", window, sorted.Refresh);
        timer.Steps("scroll a screen", window, () => table.ScrollIntoView(sorted[at += 40], null));
        timer.Steps("scroll far away", window, () => table.ScrollIntoView(sorted[at = (at + 1200) % sorted.Count], null));

        timer.Steps("reachability, 100 results", window, () =>
        {
            for (var i = 0; i < 100; i++) SetReach.Invoke(hosts, [hosts.Hosts[i].Id, ReachState.Up, "x", DateTime.UtcNow]);
        });
        timer.Steps("mark used", window, () => hosts.MarkUsed(hosts.Hosts[5]));

        timer.Steps("select all", window, () =>
        {
            table.SelectedItems.Clear();
            table.SelectAll();
        });
        report.Add($"selected: {tab.Selected.Count}");
        timer.Steps("all selected, sort by address", window, () => Column("address").Sort(ListSortDirection.Ascending));
        timer.Steps("all selected, apply a read tree", window, () => Apply.Invoke(hosts, [hosts.Tree]));
        timer.Steps("all selected, toggle a chip", window, () => hosts.ToggleChipCommand.Execute(Chip()));
        Untoggle();
        table.SelectedItems.Clear();
        await Settle();

        var workspace = hosts.Owner;
        if (workspace.Tabs.FirstOrDefault(t => t != tab) is { } other)
            timer.Steps("switch to another tab and back", window, () =>
            {
                workspace.SelectedTab = other;
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                workspace.SelectedTab = tab;
            });

        await workspace.CloseTabAsync(tab);
        await Settle();
        OpenSteps("open again, warm");
    }));
}
