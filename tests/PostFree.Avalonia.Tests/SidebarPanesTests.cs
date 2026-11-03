using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Network;
using PostFree.Core.Storage;
using PostFree.Core.Tools;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The sidebar's Developer tools and Network panes: each opens as a tab of the sidebar, the tools search filters (fuzzily) and
/// groups collapse, and a click on a tool, a Network entry or a device opens the right document tab. Shares the Network tabs'
/// collection: both use the process-wide last scan.
/// </summary>
[Collection(nameof(NetworkTabsTests))]
public sealed class SidebarPanesTests
{
    static async Task Settle(int frames = 3)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    static async Task Until(Func<bool> done, string what, int timeoutMs = 15000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, $"Timed out waiting for {what}");
            await Settle(1);
            await Task.Delay(20);
        }
        await Settle();
    }

    static async Task<(MainWindow Window, MainViewModel Main, WorkspaceViewModel Ws, string Root)> Open(double width = 1400)
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-panes-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Panes");
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = width, Height = 900 };
        window.Show();
        await Settle();
        await main.OpenRecentCommand.ExecuteAsync(root);
        await Settle(6);
        return (window, main, main.Workspace!, root);
    }

    static void Close(Window window, string root)
    {
        window.Close();
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static async Task<TView> ShowPane<TView>(Window window, MainViewModel main, string panel) where TView : Visual
    {
        main.TogglePanelCommand.Execute(panel);
        await Settle(6);
        Assert.True(main.IsPanelVisible?.Invoke(panel));
        return window.GetVisualDescendants().OfType<TView>().Single(v => v.IsEffectivelyVisible);
    }

    /// <summary>A real click on the list row showing <paramref name="item"/>.</summary>
    static async Task Click(Window window, Visual pane, object item)
    {
        var row = pane.GetVisualDescendants().OfType<ListBoxItem>().Single(r => r.DataContext == item && r.IsEffectivelyVisible);
        var at = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        await Settle();
    }

    /// <summary>Stands in for a finished scan: <see cref="NetworkDevicesTabViewModel.LastScan"/> and its change event.</summary>
    static void ShareScan(IReadOnlyList<LanDevice>? devices)
    {
        var type = typeof(NetworkDevicesTabViewModel);
        type.GetProperty(nameof(NetworkDevicesTabViewModel.LastScan))!.SetValue(null, devices);
        (type.GetField(nameof(NetworkDevicesTabViewModel.LastScanChanged), BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null) as Action)?.Invoke();
    }

    static LanDevice Device(string ip, string? name, DeviceKind kind, bool gateway = false) =>
        new(ip, null, null, name, kind, [], 1.5, gateway, kind == DeviceKind.ThisComputer, "Ethernet", null, ["ping"], DateTimeOffset.Now);

    static readonly LanDevice[] SampleScan =
    [
        Device("192.168.1.1", "router.lan", DeviceKind.Router, gateway: true),
        Device("192.168.1.20", "this-pc", DeviceKind.ThisComputer),
        Device("192.168.1.31", "office-printer", DeviceKind.Printer),
        Device("192.168.1.42", "pixel-8", DeviceKind.Phone),
        Device("192.168.1.9", "iphone", DeviceKind.Phone),
        Device("192.168.1.60", "nas", DeviceKind.Nas),
        Device("192.168.1.77", null, DeviceKind.Camera),
    ];

    [Fact]
    public Task Tools_pane_groups_and_searches_the_tools_and_a_click_opens_the_tool() => Sta.Run(async () =>
    {
        var (window, main, ws, root) = await Open();
        try
        {
            if (AppSettings.Current is { } settings)
            {
                settings.RecentTools.Clear(); // other tests' tools would show as a Recent group
                settings.ToolFavorites.Clear();
            }
            var view = await ShowPane<ToolsPaneView>(window, main, MainViewModel.ToolsPanel);
            var pane = main.ToolsPane;
            Assert.Equal(ToolCatalog.All.Count, pane.Rows.OfType<ToolItem>().Count());
            var groups = pane.Rows.OfType<PaneGroup>().ToList();
            Assert.Equal(ToolCatalog.All.Select(t => t.Category).Distinct().Count(), groups.Count);
            Assert.Equal("Encode", groups[0].Name); // catalog order
            Assert.All(groups, g => Assert.Equal(g.Items.Count.ToString(System.Globalization.CultureInfo.CurrentCulture), g.Count));

            // Collapse a group: only its rows go; expand: they come back right after it.
            var first = groups[0];
            var count = pane.Rows.Count;
            pane.ToggleCommand.Execute(first);
            Assert.False(first.IsExpanded);
            Assert.Equal(count - first.Items.Count, pane.Rows.Count);
            Assert.Same(groups[1], pane.Rows[1]);
            pane.ToggleCommand.Execute(first);
            Assert.Equal(count, pane.Rows.Count);
            Assert.Same(first.Items[0], pane.Rows[1]);

            // Fuzzy search: a subsequence of the name, best match first; keywords match too; nothing matches gibberish.
            pane.Search = "jwt";
            var hits = pane.Rows.OfType<ToolItem>().ToList();
            Assert.InRange(hits.Count, 1, ToolCatalog.All.Count - 1);
            Assert.Contains("JWT", hits[0].Name, StringComparison.OrdinalIgnoreCase);
            pane.Search = "b64";
            Assert.Contains(pane.Rows.OfType<ToolItem>(), t => t.Tool.Id == "enc-base64");
            pane.Search = "qqzzxx";
            Assert.True(pane.IsEmpty);
            pane.ClearSearchCommand.Execute(null);
            Assert.Equal(count, pane.Rows.Count);

            // A click on a tool opens the Developer tools tab on it; another click on another tool reuses the tab.
            pane.Search = "base64";
            await Settle();
            var tool = pane.Rows.OfType<ToolItem>().First();
            await Click(window, view, tool);
            var tab = Assert.IsType<ToolsTabViewModel>(ws.SelectedTab);
            Assert.Equal(tool.Tool.Id, tab.Tools.Selected?.Tool.Id);
            var other = pane.Rows.OfType<ToolItem>().Skip(1).First();
            pane.OpenCommand.Execute(other);
            Assert.Same(tab, ws.SelectedTab);
            Assert.Equal(other.Tool.Id, tab.Tools.Selected?.Tool.Id);
            Assert.Single(ws.Tabs.OfType<ToolsTabViewModel>());

            // Without a search, the tools used last lead the pane, most recent first.
            pane.ClearSearchCommand.Execute(null);
            var recent = Assert.IsType<PaneGroup>(pane.Rows[0]);
            Assert.Equal("Recent", recent.Name);
            Assert.Equal([other.Tool.Id, tool.Tool.Id], recent.Items.Cast<ToolItem>().Select(t => t.Tool.Id).Take(2));
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Network_pane_shows_the_status_opens_each_tab_and_the_devices_of_the_last_scan() => Sta.Run(async () =>
    {
        var (window, main, ws, root) = await Open();
        var before = NetworkDevicesTabViewModel.LastScan;
        try
        {
            ShareScan(null);
            var view = await ShowPane<NetworkPaneView>(window, main, MainViewModel.NetworkPanel);
            var pane = main.NetworkPane;
            await Until(() => !pane.Load.IsBusy && pane.Status != "Checking…", "the network status");
            Assert.Null(pane.Load.Error);
            Assert.True(pane.IsOnline);
            Assert.NotEqual("–", pane.Address);
            Assert.NotEqual("–", pane.Adapter);
            Assert.False(pane.HasScan);

            // Each entry opens its tab.
            Assert.Equal(["Network home", "Network overview", "Connectivity & troubleshoot", "Devices & map", "VLANs & segments", "DNS & route", "Ping & ports", "Host monitor", "Traffic & connections"],
                pane.Entries.Select(e => e.Title));
            Type[] tabs = [typeof(NetworkHomeTabViewModel), typeof(NetworkOverviewTabViewModel), typeof(NetworkTroubleshootTabViewModel), typeof(NetworkDevicesTabViewModel),
                typeof(NetworkVlansTabViewModel), typeof(NetworkDnsTabViewModel), typeof(NetworkHostTabViewModel), typeof(NetworkMonitorTabViewModel), typeof(NetworkTrafficTabViewModel)];
            foreach (var (entry, type) in pane.Entries.Zip(tabs))
            {
                pane.OpenCommand.Execute(entry);
                Assert.IsType(type, ws.SelectedTab);
            }
            var button = view.GetVisualDescendants().OfType<Button>().Single(b => ReferenceEquals(b.DataContext, pane.Entries[1]));
            button.Command!.Execute(button.CommandParameter); // the entry's button is wired to the same command
            Assert.IsType<NetworkOverviewTabViewModel>(ws.SelectedTab);

            // A scan elsewhere shows up grouped by kind (enum order), devices by address.
            ShareScan(SampleScan);
            await Settle();
            Assert.True(pane.HasScan);
            Assert.Equal("7 devices", pane.DeviceCount);
            var groups = pane.Devices.OfType<PaneGroup>().ToList();
            Assert.Equal(["This computer", "Router", "Phone", "Printer", "Camera", "NAS"], groups.Select(g => g.Name));
            var phones = groups.Single(g => g.Name == "Phone");
            Assert.Equal("2", phones.Count);
            Assert.Equal(["192.168.1.9", "192.168.1.42"], phones.Items.Cast<DeviceRow>().Select(d => d.Ip));
            pane.ToggleCommand.Execute(phones);
            Assert.DoesNotContain(phones.Items[0], pane.Devices);
            await Settle();

            // A click on a device: Devices & map, filled from the last scan, with it selected.
            var printer = pane.Devices.OfType<DeviceRow>().Single(d => d.Model.Kind == DeviceKind.Printer);
            await Click(window, view, printer);
            var devices = Assert.IsType<NetworkDevicesTabViewModel>(ws.SelectedTab);
            Assert.Equal(printer.Ip, devices.Selected?.Ip);
            Assert.Equal(SampleScan.Length, devices.Devices.Count);
            pane.OpenDeviceCommand.Execute(pane.Devices.OfType<DeviceRow>().First(d => d.Model.Kind == DeviceKind.Nas));
            Assert.Equal("192.168.1.60", devices.Selected?.Ip);
        }
        finally
        {
            ShareScan(before);
            Close(window, root);
        }
    });

    /// <summary>
    /// Screenshots of both panes, light and dark, wide and narrow, for review: artifacts/sidebar-screens/. Run on demand:
    /// dotnet test --project tests/PostFree.Avalonia.Tests --filter-class "*SidebarPanesTests" -- --explicit only
    /// </summary>
    [Fact(Explicit = true)]
    public Task Screenshots() => Sta.Run(async () =>
    {
        var dir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SourceFile())!, "..", "..", "artifacts", "sidebar-screens"));
        Directory.CreateDirectory(dir);
        var (window, main, _, root) = await Open();
        var before = NetworkDevicesTabViewModel.LastScan;
        try
        {
            ShareScan(SampleScan);
            await ShowPane<NetworkPaneView>(window, main, MainViewModel.NetworkPanel);
            await Until(() => !main.NetworkPane.Load.IsBusy && main.NetworkPane.Status != "Checking…", "the network status");
            var shown = MainViewModel.NetworkPanel;
            foreach (var (theme, width) in ((ThemeVariant, double)[])[(ThemeVariant.Light, 1400), (ThemeVariant.Dark, 1400), (ThemeVariant.Light, 1000), (ThemeVariant.Dark, 1000)])
            {
                Application.Current!.RequestedThemeVariant = theme;
                window.Width = width;
                var suffix = (theme == ThemeVariant.Dark ? "dark" : "light") + (width < 1400 ? "-narrow" : "");
                async Task Shot(string panel, string name)
                {
                    // Toggling a pane brings it forward when another tab of the strip is showing (toggling the showing one hides it).
                    if (panel != shown) main.TogglePanelCommand.Execute(panel);
                    shown = panel;
                    await Settle(12);
                    await Task.Delay(100);
                    await Settle(6);
                    using var frame = window.CaptureRenderedFrame()!;
                    frame.Save(Path.Combine(dir, $"{name}-{suffix}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                }
                main.ToolsPane.Search = "";
                await Shot(MainViewModel.ToolsPanel, "tools");
                main.ToolsPane.Search = "jwt";
                await Shot(MainViewModel.ToolsPanel, "tools-search");
                await Shot(MainViewModel.NetworkPanel, "network");
                ShareScan(null);
                await Shot(MainViewModel.NetworkPanel, "network-no-scan");
                ShareScan(SampleScan);
            }
        }
        finally
        {
            ShareScan(before);
            Close(window, root);
        }
    });

    static string SourceFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
}
