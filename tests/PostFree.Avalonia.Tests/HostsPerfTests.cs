using System.Diagnostics;
using System.Reflection;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The Remote hosts pane's UI-thread steps with thousands of hosts, the pane shown, skipped by default. Run in Release:
/// dotnet test --project tests/PostFree.Avalonia.Tests -c Release -- --explicit only --filter-class *HostsPerfTests
/// </summary>
[Collection(nameof(HostsTests))] // sets the static AppSettings.Current, shows main windows
public sealed class HostsPerfTests
{
    static readonly int Count = int.TryParse(Environment.GetEnvironmentVariable("PF_HOSTS"), out var n) ? n : 3000;

    static async Task Settle()
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    [Fact(Explicit = true)]
    public Task Pane_steps() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-hostperf-" + Guid.NewGuid().ToString("N"));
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
        var report = new List<string>();
        void Time(string what, Action step)
        {
            var times = new List<double>();
            for (var i = 0; i < 5; i++)
            {
                var t = Stopwatch.GetTimestamp();
                step();
                times.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            }
            times.Sort();
            report.Add($"{what}: median {times[2]:0.0} ms, worst {times[^1]:0.0} ms");
        }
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

            var t0 = Stopwatch.GetTimestamp();
            await hosts.ReloadAsync();
            report.Add($"reload, wall: {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:0} ms ({hosts.Hosts.Count} hosts, {hosts.Rows.Count} rows)");
            var apply = typeof(HostsViewModel).GetMethod("Apply", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Time("apply a read tree (UI thread)", () => apply.Invoke(hosts, [hosts.Tree]));

            var chip = hosts.Chips.First(c => c.Name == "gpu");
            Time("toggle a chip", () => hosts.ToggleChipCommand.Execute(chip));
            if (chip.IsActive) hosts.ToggleChipCommand.Execute(chip);

            var host = hosts.Hosts[10];
            Time("toggle a favourite", () => hosts.SetFavorite(host, !hosts.IsFavorite(host)));
            Time("mark used", () => hosts.MarkUsed(host));

            var folder = hosts.Rows.First(r => r.Group is not null);
            Time("collapse or expand a folder", () => hosts.ToggleCommand.Execute(hosts.Rows.First(r => r.Group?.Id == folder.Group!.Id)));

            hosts.ClearFiltersCommand.Execute(null);
            var flatten = typeof(HostsViewModel).GetMethod("Flatten", BindingFlags.Instance | BindingFlags.NonPublic)!;
            string[] searches = ["nde12", "nde13"];
            var turn = 0;
            Time("search, fuzzy, another result each time", () =>
            {
                hosts.Filter = searches[turn++ % 2];
                flatten.Invoke(hosts, null);
            });
            report.Add($"search rows: {hosts.Rows.Count}");
            await Task.Delay(300); // the debounced flatten of the last change
            await Settle();
            hosts.Filter = "";
            await Task.Delay(50);
            await Settle();

            var text = string.Join(Environment.NewLine, report);
            Console.WriteLine(text);
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "pf-hostperf.txt"), text);
            Assert.Equal(Count, hosts.Hosts.Count);
        }
        finally
        {
            Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(false);
            Ui.ContentDialogOverride = _ => Task.FromResult(FluentAvalonia.UI.Controls.FAContentDialogResult.Primary);
            try { window.Close(); }
            finally { (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null); }
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });
}
