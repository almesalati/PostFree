using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Network;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

[CollectionDefinition(nameof(NetworkTabsTests), DisableParallelization = true)]
public sealed class NetworkTabsTestsCollection;

/// <summary>
/// The Network tabs (Tools > Network) against the network engine: open from the registry (once each), run their checks and
/// scans to the end, the map's layout (no overlaps, positions kept on a rescan), and session capture skipping them.
/// </summary>
[Collection(nameof(NetworkTabsTests))]
public sealed class NetworkTabsTests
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

    static async Task<(MainWindow Window, MainViewModel Main, WorkspaceViewModel Ws, string Root)> Open()
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-net-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Network");
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var main = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(main, settings) { Width = 1400, Height = 900 };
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

    static T OpenTab<T>(MainViewModel main, string title) where T : NetworkTabViewModel
    {
        var command = main.Find("Tools/Network/" + title);
        command.Command!.Execute(command.Parameter);
        return Assert.IsType<T>(main.Workspace!.SelectedTab);
    }

    static TView ViewOf<TView>(Window window) where TView : Visual => window.GetVisualDescendants().OfType<TView>().Single(v => v.IsEffectivelyVisible);

    [Fact]
    public Task Each_tab_opens_once_from_the_menu_and_is_not_restored() => Sta.Run(async () =>
    {
        var (window, main, ws, root) = await Open();
        try
        {
            OpenTab<NetworkOverviewTabViewModel>(main, "Network overview");
            OpenTab<NetworkTroubleshootTabViewModel>(main, "Connectivity & troubleshoot");
            OpenTab<NetworkDevicesTabViewModel>(main, "Devices & map");
            OpenTab<NetworkVlansTabViewModel>(main, "VLANs & segments");
            var dns = OpenTab<NetworkDnsTabViewModel>(main, "DNS & route");
            await Settle(6);
            ViewOf<NetworkDnsView>(window);
            var count = ws.Tabs.Count;

            var overview = OpenTab<NetworkOverviewTabViewModel>(main, "Network overview"); // again: focused, not a second one
            Assert.Equal(count, ws.Tabs.Count);
            await Settle(6);
            ViewOf<NetworkOverviewView>(window);
            Assert.All(main.Commands.Where(c => c.Path.StartsWith("Tools/Network/", StringComparison.Ordinal)), c => Assert.True(c.InPalette));

            // Session capture skips them (and keeps the rest working).
            var session = ws.CaptureSession();
            Assert.DoesNotContain(session.Tabs, t => t.Kind is not ("home" or "environments" or "request" or "folder"));
            Assert.Equal(-1, session.Active);

            await ws.CloseTabAsync(dns);
            await ws.CloseTabAsync(overview);
            Assert.Equal(count - 2, ws.Tabs.Count);
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Overview_lists_adapters_filters_and_runs_the_quick_check() => Sta.Run(async () =>
    {
        var (window, main, _, root) = await Open();
        try
        {
            var tab = OpenTab<NetworkOverviewTabViewModel>(main, "Network overview");
            await Until(() => tab.Adapters.Count > 0 && !tab.Load.IsBusy, "the snapshot");
            var all = tab.Snapshot!.Adapters.Count;
            Assert.All(tab.Adapters, a => Assert.True(a.IsUp && a.Model.Kind is not (AdapterKind.Virtual or AdapterKind.Loopback)));
            Assert.False(string.IsNullOrEmpty(tab.HostName));
            Assert.True(tab.IsOnline);

            tab.ShowDown = tab.ShowVirtual = true;
            Assert.Equal(all, tab.Adapters.Count);
            tab.Search = tab.Adapters[0].Model.Addresses[0].Address;
            Assert.NotEmpty(tab.Adapters);
            Assert.All(tab.Adapters, a => Assert.Contains(tab.Search, a.SearchText, StringComparison.Ordinal));
            tab.Search = "";
            Assert.Contains(tab.Snapshot.HostName, NetworkOverviewTabViewModel.Describe(tab.Snapshot, counters: true), StringComparison.Ordinal);

            await tab.QuickCheckCommand.ExecuteAsync(null);
            await Settle();
            Assert.NotEmpty(tab.Checks);
            Assert.DoesNotContain(tab.Checks, c => c.IsRunning);
            Assert.False(string.IsNullOrEmpty(tab.CheckSummary));
            ViewOf<NetworkOverviewView>(window);
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Troubleshooter_shows_steps_verdict_fixes_and_connection_quality() => Sta.Run(async () =>
    {
        var (window, main, _, root) = await Open();
        try
        {
            var tab = OpenTab<NetworkTroubleshootTabViewModel>(main, "Connectivity & troubleshoot");
            Assert.True(tab.AllowExternal);
            Assert.Equal("Run diagnosis", tab.RunLabel);
            var run = tab.RunCommand.ExecuteAsync(null);
            await Until(() => tab.Steps.Count > 0, "the first step"); // live, before the run ends
            Assert.False(run.IsCompleted);
            await run;
            await Settle();

            Assert.NotNull(tab.Report);
            Assert.NotNull(tab.Connectivity);
            Assert.Equal(tab.Report.Steps.Count, tab.Steps.Count);
            Assert.DoesNotContain(tab.Steps, s => s.IsRunning);
            Assert.Equal(tab.Report.Fixes.Count, tab.Fixes.Count);
            Assert.Equal(Enumerable.Range(1, tab.Fixes.Count), tab.Fixes.Select(f => f.Number));
            Assert.Equal("Run again", tab.RunLabel);
            Assert.Contains(tab.Report.Diagnosis, tab.ReportText(), StringComparison.Ordinal);
            ViewOf<NetworkTroubleshootView>(window);

            var fix = FixRow.Parse(2, "Flush the DNS cache: `ipconfig /flushdns`");
            Assert.Equal(("Flush the DNS cache", "ipconfig /flushdns"), (fix.Text, fix.Command));
            Assert.Null(FixRow.Parse(1, "Restart your router.").Command);
        }
        finally { Close(window, root); }
    });

    // Scans the real LAN and traces a route (seconds, and depends on the network it runs on); the layout rules are also checked
    // offline by Map_layout_of_hundreds_of_devices_is_fast_and_keeps_slots_when_devices_come_and_go.
    [Fact(Explicit = true)]
    public Task Devices_scan_fills_the_list_and_the_map_lays_out_without_overlaps_and_keeps_positions() => Sta.Run(async () =>
    {
        var (window, main, _, root) = await Open();
        try
        {
            var tab = OpenTab<NetworkDevicesTabViewModel>(main, "Devices & map");
            await Until(() => tab.Subnets.Count > 2, "the local subnets");
            Assert.Null(tab.SelectedSubnet!.Subnet); // all local subnets

            var scan = tab.ScanCommand.ExecuteAsync(null);
            await Until(() => tab.Devices.Count > 0, "the first device");
            Assert.False(scan.IsCompleted); // found as they appear
            Assert.Contains(" / ", tab.ProgressText, StringComparison.Ordinal);
            await scan;
            await Settle();
            Assert.Null(tab.ScanJob.Error);
            Assert.NotNull(tab.Map);
            Assert.Equal(1, tab.Progress);
            Assert.Equal(NetworkDevicesTabViewModel.LastScan!.Count, tab.Devices.Count);
            Assert.Equal(tab.Devices.Count, tab.Devices.Select(d => d.Ip).Distinct().Count());

            tab.ShowMap = true;
            await Settle(6);
            var map = ViewOf<NetworkMapView>(window);
            var layout = map.Layout;
            var devices = layout.Nodes.Values.Where(p => p.Node.Kind is MapNodeKind.Device or MapNodeKind.ThisComputer).ToList();
            Assert.True(devices.Count >= 20, $"{devices.Count} device nodes");
            var drawn = layout.Nodes.Values.Where(p => p.Node.Kind != MapNodeKind.Segment).ToList();
            for (var i = 0; i < drawn.Count; i++)
                for (var j = i + 1; j < drawn.Count; j++)
                    Assert.False(drawn[i].Bounds.Intersects(drawn[j].Bounds) && (devices.Contains(drawn[i]) || devices.Contains(drawn[j])),
                        $"{drawn[i].Node.Id} overlaps {drawn[j].Node.Id}");
            for (var i = 0; i < layout.Regions.Count; i++)
                for (var j = i + 1; j < layout.Regions.Count; j++)
                    Assert.False(layout.Regions[i].Box.Intersects(layout.Regions[j].Box), "segments overlap");
            Assert.All(devices, d => Assert.Contains(layout.Regions, r => r.Box.Contains(d.Bounds)));
            Assert.Contains(layout.Nodes.Values, p => p.Node.Kind == MapNodeKind.Hop); // traced by default
            Assert.True(layout.Nodes.Values.Single(p => p.Node.Kind == MapNodeKind.Internet).Center.Y
                < layout.Nodes.Values.First(p => p.Node.Kind == MapNodeKind.Router).Center.Y);

            // One selection: the list's row is the map's node, and back.
            var row = tab.Devices.First(d => !d.Model.IsGateway);
            tab.Selected = row;
            Assert.NotNull(tab.SelectedNodeId);
            Assert.Equal(tab.SelectedNodeId, map.SelectedId);
            tab.SelectedNodeId = layout.Nodes.Values.First(p => p.Node.Kind == MapNodeKind.Device && p.Node.Id != tab.SelectedNodeId).Node.Id;
            Assert.NotSame(row, tab.Selected);
            Assert.NotNull(tab.Selected);

            // A rescan moves nothing that is still there.
            var before = layout.Nodes.ToDictionary(p => p.Key, p => p.Value.Center);
            await tab.ScanCommand.ExecuteAsync(null);
            await Settle(6);
            Assert.All(layout.Nodes, p => Assert.Equal(before[p.Key], p.Value.Center));
            Assert.Equal(before.Count, layout.Nodes.Count);

            // Filters, port check, CSV.
            tab.SelectedKind = tab.Kinds.First(k => k.Kind == DeviceKind.Camera);
            Assert.All(tab.Devices, d => Assert.Equal(DeviceKind.Camera, d.Model.Kind));
            tab.SelectedKind = tab.Kinds[0];
            var target = tab.Devices.First(d => !d.Model.IsSelf);
            await tab.CheckPortsCommand.ExecuteAsync(target);
            Assert.Null(tab.PortsJob.Error);
            Assert.Contains(target.Ip, tab.Status, StringComparison.Ordinal);
            var csv = NetworkDevicesTabViewModel.Csv(NetworkDevicesTabViewModel.LastScan!);
            Assert.Equal(NetworkDevicesTabViewModel.LastScan!.Count + 1, csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);

            map.Fit();
            Assert.InRange(map.Zoom, 0.2, 1);
            Assert.NotEmpty(map.RenderPng());

            // The VLANs tab picks the scan up.
            var vlans = OpenTab<NetworkVlansTabViewModel>(main, "VLANs & segments");
            await Until(() => vlans.Vlans.Count > 0 && !vlans.Detect.IsBusy, "the VLANs");
            Assert.True(vlans.HasScan);
            Assert.Contains(vlans.Vlans, v => v.IsTagged && v.HasDevices);
            Assert.Equal(NetworkDevicesTabViewModel.LastScan!.Count, vlans.Vlans.Sum(v => v.Devices.Count));
            ViewOf<NetworkVlansView>(window);
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Dns_benchmark_and_traceroute_show_results() => Sta.Run(async () =>
    {
        var (window, main, _, root) = await Open();
        try
        {
            var tab = OpenTab<NetworkDnsTabViewModel>(main, "DNS & route");
            Assert.Equal("example.com", tab.Name);
            await tab.RunBenchmarkCommand.ExecuteAsync(null);
            Assert.NotEmpty(tab.Servers);
            Assert.Single(tab.Servers, s => s.IsFastest);
            Assert.True(tab.Servers[0].IsFastest);
            Assert.All(tab.Servers.Where(s => !s.HasError), s => Assert.InRange(s.Fraction, 0.02, 1));

            var trace = tab.RunTraceCommand.ExecuteAsync(null);
            await Until(() => tab.Hops.Count > 0, "the first hop");
            Assert.False(trace.IsCompleted);
            await trace;
            await Settle();
            Assert.Equal(Enumerable.Range(1, tab.Hops.Count).Select(i => i.ToString(System.Globalization.CultureInfo.CurrentCulture)), tab.Hops.Select(h => h.Ttl));
            Assert.All(tab.Hops.Where(h => h.TimedOut), h => Assert.Equal("*", h.Address));
            ViewOf<NetworkDnsView>(window);
        }
        finally { Close(window, root); }
    });

    [Fact]
    public void Map_layout_of_hundreds_of_devices_is_fast_and_keeps_slots_when_devices_come_and_go()
    {
        static NetworkMap Map(int count, int skip = 0)
        {
            List<MapNode> nodes = [new("internet", "Internet", MapNodeKind.Internet, DeviceKind.Unknown, null, null), new("router", "Router", MapNodeKind.Router, DeviceKind.Router, null, null)];
            foreach (var g in (string[])["a", "b", "c"]) nodes.Add(new("seg:" + g, "Segment " + g, MapNodeKind.Segment, DeviceKind.Unknown, null, g));
            for (var i = skip; i < count; i++) nodes.Add(new($"dev:{i}", $"device-{i}", MapNodeKind.Device, (DeviceKind)(i % 15), null, (i % 3) switch { 0 => "a", 1 => "b", _ => "c" }));
            return new(nodes, [new("router", "internet", null)]);
        }
        var layout = new NetworkMapLayout();
        var t = System.Diagnostics.Stopwatch.StartNew();
        layout.Update(Map(600));
        Assert.True(t.ElapsedMilliseconds < 50, $"layout of 600 devices took {t.ElapsedMilliseconds} ms");
        var devices = layout.Nodes.Values.Where(p => p.Node.Kind == MapNodeKind.Device).ToList();
        Assert.Equal(600, devices.Count);
        for (var i = 0; i < devices.Count; i++)
            for (var j = i + 1; j < devices.Count; j++)
                if (devices[i].Bounds.Intersects(devices[j].Bounds)) Assert.Fail($"{devices[i].Node.Id} overlaps {devices[j].Node.Id}");

        var before = layout.Nodes.ToDictionary(p => p.Key, p => p.Value.Center);
        layout.Update(Map(650, skip: 10)); // ten gone, fifty new
        Assert.All(layout.Nodes, p => Assert.True(!before.TryGetValue(p.Key, out var c) || c == p.Value.Center, p.Key));
        Assert.Equal(640, layout.Nodes.Values.Count(p => p.Node.Kind == MapNodeKind.Device));
        Assert.Equal(640, layout.Nodes.Values.Where(p => p.Node.Kind == MapNodeKind.Device).Select(d => (d.Bounds.X, d.Bounds.Y)).Distinct().Count());
    }

    /// <summary>
    /// Screenshots of each tab, light and dark, for review: artifacts/network-screens/. Run on demand:
    /// dotnet test --project tests/PostFree.Avalonia.Tests --filter-class "*NetworkTabsTests" -- --explicit only
    /// </summary>
    [Fact(Explicit = true)]
    public Task Screenshots() => Sta.Run(async () =>
    {
        var dir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SourceFile())!, "..", "..", "artifacts", "network-screens"));
        Directory.CreateDirectory(dir);
        var (window, main, _, root) = await Open();
        try
        {
            var overview = OpenTab<NetworkOverviewTabViewModel>(main, "Network overview");
            await Until(() => overview.Adapters.Count > 0, "the snapshot");
            await overview.QuickCheckCommand.ExecuteAsync(null);
            var trouble = OpenTab<NetworkTroubleshootTabViewModel>(main, "Connectivity & troubleshoot");
            await trouble.RunCommand.ExecuteAsync(null);
            var devices = OpenTab<NetworkDevicesTabViewModel>(main, "Devices & map");
            await Until(() => devices.Subnets.Count > 2, "the subnets");
            await devices.ScanCommand.ExecuteAsync(null);
            devices.Selected = devices.Devices.FirstOrDefault(d => d.Model.Kind == DeviceKind.Nas) ?? devices.Devices.FirstOrDefault();
            var vlans = OpenTab<NetworkVlansTabViewModel>(main, "VLANs & segments");
            await Until(() => vlans.Vlans.Count > 0 && !vlans.Detect.IsBusy, "the VLANs");
            if ((vlans.Vlans.FirstOrDefault(v => v.IsTagged) ?? vlans.Vlans[0]) is { } vlan) vlan.IsExpanded = true;
            var dns = OpenTab<NetworkDnsTabViewModel>(main, "DNS & route");
            await dns.RunBenchmarkCommand.ExecuteAsync(null);
            await dns.RunTraceCommand.ExecuteAsync(null);

            foreach (var (theme, width, height) in ((ThemeVariant, double, double)[])[(ThemeVariant.Light, 1400, 900), (ThemeVariant.Dark, 1400, 900), (ThemeVariant.Dark, 1100, 760)])
            {
                Application.Current!.RequestedThemeVariant = theme;
                (window.Width, window.Height) = (width, height);
                var suffix = (theme == ThemeVariant.Dark ? "dark" : "light") + (width < 1400 ? "-narrow" : "");
                async Task Shot(NetworkTabViewModel tab, string name)
                {
                    main.Workspace!.SelectedTab = tab;
                    await Settle(12);
                    await Task.Delay(100);
                    await Settle(6);
                    using var frame = window.CaptureRenderedFrame()!;
                    frame.Save(Path.Combine(dir, $"{name}-{suffix}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                }
                await Shot(overview, "overview");
                await Shot(trouble, "troubleshoot");
                devices.ShowMap = false;
                await Shot(devices, "devices");
                devices.ShowMap = true;
                await Shot(devices, "map");
                if (width >= 1400)
                {
                    var view = ViewOf<NetworkMapView>(window);
                    view.ShowRoute = true;
                    await Shot(devices, "map-route");
                    view.ShowRoute = false;
                    devices.ToggleKindCommand.Execute(devices.Legend[0].Choice);
                    await Shot(devices, "map-filter");
                    devices.ToggleKindCommand.Execute(devices.Legend[0].Choice);
                }
                await Shot(vlans, "vlans");
                await Shot(dns, "dns");
            }
        }
        finally { Close(window, root); }
    });

    static string SourceFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
}
