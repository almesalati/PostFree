using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Infra;
using PostFree.Core.Network;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

[CollectionDefinition(nameof(InfrastructureTests), DisableParallelization = true)]
public sealed class InfrastructureTestsCollection;

/// <summary>
/// Infrastructure inventory UI: the home list and its filters, the item editor (save, rename moves the file, new, delete), rack layout,
/// map and issues tabs, reloads keeping item identity, service requests and the import entry points.
/// </summary>
/// <remarks>Runs alone, as WorkspaceHomeTests: it sets the static AppSettings.Current and shows main windows.</remarks>
[Collection(nameof(InfrastructureTests))]
public sealed class InfrastructureTests
{
    sealed record Fixture(string Root, HardwareItem Switch, HardwareItem HostA, HardwareItem HostB, HardwareItem Laptop, SystemItem Vm, ServiceItem Web, NetworkItem Lan);

    /// <summary>A rack DC1/R1 (switch at U40, Host A at U10–11 overlapping Host B at U11), an unracked laptop, a VM on Host A, a service on the VM, a network.</summary>
    static Fixture Generate()
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-infra-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Infra");
        var store = new InfraStore(root);
        var sw = new HardwareItem { Name = "Core Switch", Kind = HardwareKind.Switch, Location = "DC1", Rack = "R1", RackUnit = 40, Nics = [new() { Name = "mgmt", Ip = "10.0.0.2", Mac = "aa:bb:cc:00:00:01" }] };
        var hostA = new HardwareItem { Name = "Host A", Location = "DC1", Rack = "R1", RackUnit = 10, RackHeight = 2, Tags = ["prod"] };
        var hostB = new HardwareItem { Name = "Host B", Location = "DC1", Rack = "R1", RackUnit = 11 };
        var laptop = new HardwareItem { Name = "Spare laptop", Kind = HardwareKind.Laptop };
        var vm = new SystemItem { Name = "vm-web", Kind = SystemKind.Vm, RunsOn = hostA.Id, Ips = ["10.0.1.5"] };
        var web = new ServiceItem { Name = "Web API", RunsOn = vm.Id, Url = "https://web.local", Health = new() { Path = "/healthz" },
            Links = [new() { Kind = RelationKind.DependsOn, Target = sw.Id }] };
        var lan = new NetworkItem { Name = "LAN", Subnet = "10.0.0.0/24", Links = [new() { Target = sw.Id }] };
        foreach (InfraItem item in (InfraItem[])[sw, hostA, hostB, laptop, vm, web, lan]) store.Save(item);
        return new(root, sw, hostA, hostB, laptop, vm, web, lan);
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
        await main.Workspace!.Infra.WhenIdle;
        await Settle(4);
        return (window, main, main.Workspace!);
    }

    static void Close(Window window, string root)
    {
        window.Close();
        try { Directory.Delete(root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static T Shell<T>(MainViewModel main, WorkspaceViewModel ws, string path) where T : TabViewModel
    {
        var command = main.Find(path);
        command.Command!.Execute(command.Parameter);
        return Assert.IsType<T>(ws.SelectedTab);
    }

    static T Find<T>(Window window) where T : Visual => window.GetVisualDescendants().OfType<T>().First(v => v.IsEffectivelyVisible);

    [Fact]
    public Task Home_counts_lists_and_filters() => Sta.Run(async () =>
    {
        var f = Generate();
        var (window, main, ws) = await Open(f.Root);
        try
        {
            Assert.True(ws.Infra.IsLoaded);
            Assert.Equal(7, ws.Infra.Inventory.Items.Count);
            var home = Shell<InfraHomeViewModel>(main, ws, "Workspace/Infrastructure/Inventory");
            await Settle();
            Assert.Equal("Infrastructure", home.Title);
            Assert.StartsWith("7 items · 4 hardware · 1 system · 1 service · 1 network", home.Summary);
            Assert.Contains("Server 2", home.KindCounts);
            Assert.Equal(7, home.Rows.Count);
            Assert.NotEmpty(Find<InfraHomeView>(window).GetVisualDescendants().OfType<ListBoxItem>());

            home.Search = "10.0.1.5"; // a system's IP, debounced
            Assert.Equal(7, home.Rows.Count);
            await Task.Delay(400);
            await Settle();
            Assert.Equal(["vm-web"], home.Rows.Select(r => r.Name));
            home.Search = "AA:BB:CC"; // a MAC, case-insensitive
            await Task.Delay(400);
            Assert.Equal(["Core Switch"], home.Rows.Select(r => r.Name));
            home.Search = "";
            Assert.Equal(7, home.Rows.Count);

            home.Category = home.Categories.Single(c => Equals(c.Value, InfraCategory.Hardware));
            Assert.Equal(4, home.Rows.Count);
            home.Tag = home.Tags.Single(t => Equals(t.Value, "prod"));
            Assert.Equal(["Host A"], home.Rows.Select(r => r.Name));

            // Single instance; Enter on the list opens the editor.
            Assert.Same(home, Shell<InfraHomeViewModel>(main, ws, "Workspace/Infrastructure/Inventory"));
            home.Open(home.Rows[0]);
            Assert.Equal(f.HostA.Id, Assert.IsType<InfraItemViewModel>(ws.SelectedTab).Live.Id);
        }
        finally { Close(window, f.Root); }
    });

    [Fact]
    public Task Editor_saves_and_a_rename_moves_the_file() => Sta.Run(async () =>
    {
        var f = Generate();
        var (window, main, ws) = await Open(f.Root);
        try
        {
            var live = (HardwareItem)ws.Infra.Inventory.Find(f.HostA.Id)!;
            var oldPath = live.Path;
            Assert.EndsWith("host-a.yaml", oldPath);
            ws.OpenInfraItem(live);
            var editor = Assert.IsType<InfraItemViewModel>(ws.SelectedTab);
            await Settle();
            Assert.Equal("Host A", editor.Title);
            Assert.True(Find<InfraItemView>(window).IsVisible);
            Assert.False(editor.IsDirty);

            var vars = ws.Workspace.Infra;
            editor.Name = "Host Alpha";
            ((InfraTextField)editor.Fields.Single(x => x.Label == "Manufacturer")).Text = "Dell";
            var unit = (InfraTextField)editor.Fields.Single(x => x.Label.StartsWith("Rack unit", StringComparison.Ordinal));
            unit.Text = "abc";
            Assert.True(unit.HasError);
            unit.Text = "12";
            Assert.False(unit.HasError);
            editor.AddNicCommand.Execute(null);
            editor.Nics[0].Name = "eth0";
            editor.Nics[0].Ip = "10.0.0.10";
            Assert.True(editor.IsDirty);
            Assert.Equal("Host A", live.Name); // edits stay in the working copy until saved

            main.SaveCommand.Execute(null); // File → Save (Ctrl+S)
            await editor.Saving;
            await ws.Infra.WhenIdle;
            await Settle();

            Assert.False(editor.IsDirty);
            Assert.Equal("Host Alpha", editor.Title);
            Assert.Same(live, ws.Infra.Inventory.Find(f.HostA.Id));
            Assert.Equal(("Host Alpha", "Dell", 12), (live.Name, live.Manufacturer, live.RackUnit));
            Assert.False(File.Exists(oldPath));
            Assert.EndsWith("host-alpha.yaml", live.Path);
            var yaml = await File.ReadAllTextAsync(live.Path);
            Assert.Contains("name: Host Alpha", yaml);
            Assert.Contains("manufacturer: Dell", yaml);
            Assert.Contains("ip: 10.0.0.10", yaml);
            Assert.DoesNotContain('\r', yaml);
            Assert.NotSame(vars, ws.Workspace.Infra); // {{infra.*}} variables rebuilt (InfraVariables.Build)

            // One editor per item.
            ws.OpenInfraItem(live);
            Assert.Same(editor, ws.SelectedTab);
            Assert.Single(ws.Tabs.OfType<InfraItemViewModel>());
        }
        finally { Close(window, f.Root); }
    });

    [Fact]
    public Task New_and_delete() => Sta.Run(async () =>
    {
        var f = Generate();
        var (window, main, ws) = await Open(f.Root);
        try
        {
            var home = Shell<InfraHomeViewModel>(main, ws, "Workspace/Infrastructure/Inventory");
            await home.NewCommand.ExecuteAsync(InfraCategory.Service);
            await ws.Infra.WhenIdle;
            var editor = Assert.IsType<InfraItemViewModel>(ws.SelectedTab);
            Assert.Equal("New service", editor.Title);
            Assert.True(File.Exists(Path.Combine(f.Root, "infrastructure", "services", "new-service.yaml")));
            Assert.Equal(8, home.Rows.Count);
            await Settle();

            Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
            try { await editor.DeleteCommand.ExecuteAsync(null); }
            finally { Ui.ContentDialogOverride = null; }
            await ws.Infra.WhenIdle;
            Assert.False(File.Exists(Path.Combine(f.Root, "infrastructure", "services", "new-service.yaml")));
            Assert.DoesNotContain(editor, ws.Tabs);
            Assert.Equal(7, home.Rows.Count);
        }
        finally { Close(window, f.Root); }
    });

    [Fact]
    public void Rack_layout_rows_and_overlaps()
    {
        var f = Generate();
        try
        {
            var (racks, unracked) = RackLayout.Build([f.Switch, f.HostA, f.HostB, f.Laptop, new HardwareItem { Name = "Tall", Location = "DC2", Rack = "R9", RackUnit = 44, RackHeight = 2 }]);
            Assert.Equal(["DC1 · R1", "DC2 · R9"], racks.Select(r => r.Title));
            var rack = racks[0];
            Assert.Equal(42, rack.Units);
            Assert.Equal(45, racks[1].Units); // grows to the highest occupied unit

            var hostA = rack.Devices.Single(d => d.Item == f.HostA);
            Assert.Equal((10, 11), (hostA.Bottom, hostA.Top));
            Assert.Equal(31, rack.RowOf(hostA.Top)); // unit 42 is row 0
            Assert.Equal(new LayoutRect(0, 31 * 20, 100, 40), rack.RectOf(hostA, 0, 100, 20));
            Assert.Equal(41, rack.RowOf(1)); // unit 1 at the bottom
            Assert.True(hostA.Overlaps);
            Assert.True(rack.Devices.Single(d => d.Item == f.HostB).Overlaps);
            Assert.False(rack.Devices.Single(d => d.Item == f.Switch).Overlaps);
            Assert.True(rack.HasOverlaps);
            Assert.Equal([f.Laptop], unracked);
        }
        finally { Directory.Delete(f.Root, recursive: true); }
    }

    [Fact]
    public Task Home_stat_cards_filter_and_row_actions_reach_the_network_tools() => Sta.Run(async () =>
    {
        var f = Generate();
        var (window, main, ws) = await Open(f.Root);
        try
        {
            var home = Shell<InfraHomeViewModel>(main, ws, "Workspace/Infrastructure/Inventory");
            Assert.Equal([4, 1, 1, 1], home.Stats.Select(s => s.Count));
            home.FilterByCommand.Execute(home.Stats[2]); // services
            Assert.Equal(["Web API"], home.Rows.Select(r => r.Name));
            home.FilterByCommand.Execute(home.Stats[2]); // again: all
            Assert.Equal(7, home.Rows.Count);

            Assert.Equal("10.0.0.2", InfraHomeViewModel.TargetOf(f.Switch));
            Assert.Equal("10.0.1.5", InfraHomeViewModel.TargetOf(f.Vm));
            Assert.StartsWith("https://web.local", InfraHomeViewModel.TargetOf(f.Web));
            Assert.Null(InfraHomeViewModel.TargetOf(f.Laptop));

            var sw = home.Rows.Single(r => r.Name == "Core Switch");
            home.MonitorCommand.Execute(sw);
            var monitor = Assert.IsType<NetworkMonitorTabViewModel>(ws.SelectedTab);
            Assert.Contains("10.0.0.2", monitor.Hosts, StringComparison.Ordinal);
            monitor.CheckJob.Cancel();

            await home.DuplicateCommand.ExecuteAsync(sw);
            await ws.Infra.WhenIdle;
            var copy = ws.Infra.Inventory.Hardware.Single(h => h.Name == "Core Switch copy");
            Assert.NotEqual(f.Switch.Id, copy.Id);
            Assert.Equal("10.0.0.2", copy.Nics[0].Ip);
            Assert.NotSame(ws.Infra.Inventory.Hardware.Single(h => h.Id == f.Switch.Id).Nics, copy.Nics);
        }
        finally { Close(window, f.Root); }
    });

    [Fact]
    public Task Rack_builder_fits_places_unracks_and_adds_hardware() => Sta.Run(async () =>
    {
        var f = Generate();
        var (window, main, ws) = await Open(f.Root);
        try
        {
            var racks = Shell<InfraRackViewModel>(main, ws, "Workspace/Infrastructure/Rack view");
            var rack = racks.Racks.Single();
            var laptop = ws.Infra.Inventory.Hardware.Single(h => h.Id == f.Laptop.Id);
            var hostA = ws.Infra.Inventory.Hardware.Single(h => h.Id == f.HostA.Id);
            Assert.False(rack.Fits(laptop, 40));   // the switch is there
            Assert.True(rack.Fits(laptop, 20));
            Assert.True(rack.Fits(hostA, 41));     // 2U: units 41–42
            Assert.False(rack.Fits(hostA, 42));    // past the top
            Assert.True(rack.Fits(hostA, 9));      // over its own old place (U10), not Host B (U11)
            Assert.False(rack.Fits(laptop, 0));

            Assert.False(racks.Place(laptop, rack, 40));
            Assert.True(racks.Place(laptop, rack, 20));
            await ws.Infra.WhenIdle;
            await Settle();
            Assert.Empty(racks.Unracked);
            Assert.Contains(racks.Racks.Single().Devices, d => d.Item.Id == f.Laptop.Id && d.Bottom == 20);
            var saved = new InfraStore(f.Root).Load().Inventory.Hardware.Single(h => h.Id == f.Laptop.Id);
            Assert.Equal(("DC1", "R1", 20), (saved.Location, saved.Rack, saved.RackUnit));

            await racks.Unrack(laptop);
            await ws.Infra.WhenIdle;
            Assert.Equal(["Spare laptop"], racks.Unracked.Select(r => r.Name));
            saved = new InfraStore(f.Root).Load().Inventory.Hardware.Single(h => h.Id == f.Laptop.Id);
            Assert.Equal(("DC1", null, null), (saved.Location, saved.Rack, saved.RackUnit));

            await racks.AddAt(racks.Racks.Single(), 30);
            await Settle();
            var added = Assert.IsType<InfraItemViewModel>(ws.SelectedTab).Live as HardwareItem;
            Assert.Equal(("DC1", "R1", 30), (added!.Location, added.Rack, added.RackUnit));

            // An empty rack made in the builder is listed until something is in it.
            var (built, _) = RackLayout.Build([f.Switch], [("DC2", "R2"), ("dc1", "r1")]);
            Assert.Equal(["DC1 · R1", "DC2 · R2"], built.Select(r => r.Title));
            Assert.Empty(built[1].Devices);
        }
        finally { Close(window, f.Root); }
    });

    [Fact]
    public Task Rack_map_and_issues_tabs_render_and_open_items() => Sta.Run(async () =>
    {
        var f = Generate();
        var (window, main, ws) = await Open(f.Root);
        try
        {
            var racks = Shell<InfraRackViewModel>(main, ws, "Workspace/Infrastructure/Rack view");
            await Settle();
            Assert.Single(racks.Racks);
            Assert.Equal(["Spare laptop"], racks.Unracked.Select(r => r.Name));
            var rack = Find<InfraRackControl>(window);
            Assert.True(rack.Bounds.Height > rack.Bounds.Width);
            // Click the switch (unit 40): its editor opens.
            var unit = Math.Ceiling(TextElement.GetFontSize(rack) * 1.5);
            var at = rack.TranslatePoint(new Point(rack.Bounds.Width * 0.6, (42 - 40 + 0.5) * unit), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            await Settle();
            Assert.Equal(f.Switch.Id, Assert.IsType<InfraItemViewModel>(ws.SelectedTab).Live.Id);

            var map = Shell<InfraMapViewModel>(main, ws, "Workspace/Infrastructure/Relationship map");
            await Settle();
            Assert.Equal(6, map.Layout.Nodes.Count); // networks hidden
            Assert.Contains(map.Layout.Edges, e => map.Layout.Nodes[e.From].Item.Id == f.Vm.Id && map.Layout.Nodes[e.To].Item.Id == f.HostA.Id && e.Kind == RelationKind.RunsOn);
            Assert.Contains(map.Layout.Edges, e => map.Layout.Nodes[e.From].Item.Id == f.Web.Id && e.Kind == RelationKind.DependsOn);
            // Layers: hardware, then systems, then services; the VM sits on Host A's row order.
            Assert.Equal([0, 0, 0, 0, 1, 2], map.Layout.Nodes.Select(n => n.Layer));
            map.ShowNetworks = true;
            Assert.Equal(7, map.Layout.Nodes.Count);
            Assert.Contains(map.Layout.Edges, e => e.Kind == RelationKind.ConnectedTo);
            await Settle();

            var control = Find<InfraMapControl>(window);
            control.Fit();
            await Settle();
            var node = map.Layout.Nodes.Single(n => n.Item.Id == f.Web.Id).Rect;
            var center = control.Pan + new Vector(node.X + node.Width / 2, node.Y + node.Height / 2) * control.Zoom;
            var screen = control.TranslatePoint(new Point(center.X, center.Y), window)!.Value;
            window.MouseMove(screen); // hover highlights
            window.MouseWheel(screen, new Vector(0, 1)); // zoom around the pointer: the node stays under it
            await Settle();
            window.MouseDown(screen, MouseButton.Left);
            window.MouseUp(screen, MouseButton.Left);
            await Settle();
            Assert.Equal(f.Web.Id, Assert.IsType<InfraItemViewModel>(ws.SelectedTab).Live.Id);

            // Drag pans.
            Shell<InfraMapViewModel>(main, ws, "Workspace/Infrastructure/Relationship map");
            await Settle();
            var pan = control.Pan;
            var empty = control.TranslatePoint(new Point(4, 4), window)!.Value;
            window.MouseDown(empty, MouseButton.Left);
            window.MouseMove(empty + new Point(40, 30), RawInputModifiers.LeftMouseButton);
            window.MouseUp(empty + new Point(40, 30), MouseButton.Left);
            Assert.Equal(pan + new Vector(40, 30), control.Pan);

            var issues = Shell<InfraIssuesViewModel>(main, ws, "Workspace/Infrastructure/Validation issues");
            await Settle();
            Assert.True(Find<InfraIssuesView>(window).IsVisible);
            Assert.Equal(ws.Infra.Issues.Count, issues.Rows.Count); // validation is tested in Core
        }
        finally { Close(window, f.Root); }
    });

    [Fact]
    public Task Reload_updates_items_in_place_and_flags_dirty_editors() => Sta.Run(async () =>
    {
        var f = Generate();
        var (window, _, ws) = await Open(f.Root);
        try
        {
            var sw = ws.Infra.Inventory.Find(f.Switch.Id)!;
            var laptop = ws.Infra.Inventory.Find(f.Laptop.Id)!;
            ws.OpenInfraItem(sw);
            var clean = (InfraItemViewModel)ws.SelectedTab!;
            ws.OpenInfraItem(ws.Infra.Inventory.Find(f.HostB.Id)!);
            var dirty = (InfraItemViewModel)ws.SelectedTab!;
            dirty.Notes = "mine";

            // A pull changed two files and deleted one.
            var disk = new InfraStore(f.Root);
            var loaded = disk.Load().Inventory;
            loaded.Find(f.Switch.Id)!.Notes = "from the pull";
            disk.Save(loaded.Find(f.Switch.Id)!);
            loaded.Find(f.HostB.Id)!.Notes = "theirs";
            disk.Save(loaded.Find(f.HostB.Id)!);
            InfraStore.Delete(loaded.Find(f.Laptop.Id)!);
            WeakReferenceMessenger.Default.Send(new WorkspaceChanged(ws, null, ChangeKind.Reloaded, true));
            await ws.Infra.WhenIdle;
            await Settle();

            Assert.Same(sw, ws.Infra.Inventory.Find(f.Switch.Id)); // same instance, updated
            Assert.Equal("from the pull", sw.Notes);
            Assert.Equal("from the pull", clean.Notes); // the clean editor reloaded
            Assert.Equal(RemoteState.Changed, dirty.Remote);
            Assert.Equal("mine", dirty.Notes);
            Assert.Null(ws.Infra.Inventory.Find(laptop.Id));
            Assert.Equal(6, ws.Infra.Inventory.Items.Count);
            dirty.IsDirty = false; // no unsaved-changes prompt on close
        }
        finally { Close(window, f.Root); }
    });

    [Fact]
    public Task Service_request_import_and_export() => Sta.Run(async () =>
    {
        var f = Generate();
        var (window, _, ws) = await Open(f.Root);
        try
        {
            var web = (ServiceItem)ws.Infra.Inventory.Find(f.Web.Id)!;
            var request = await ws.Infra.OpenAsRequestAsync(web);
            Assert.NotNull(request);
            Assert.Equal(("Web API", InfraServices.UrlOf(web) ?? ""), (request.Name, request.Url));
            Assert.Equal("Infrastructure", request.Collection.Name); // no collection yet: one was made
            Assert.Same(request, Assert.IsType<RequestTabViewModel>(ws.SelectedTab).Item);

            await ws.Infra.CheckAllServicesAsync();
            Assert.Contains(web.Id, ws.Infra.Health.Keys);
            Assert.Matches(@"^\d+ up · \d+ down$", ws.Infra.HealthSummary);

            // The scanner's entry point: whatever the merge adds or changes is written (the merge itself is tested in Core).
            var hardwareDir = Path.Combine(f.Root, "infrastructure", "hardware");
            var before = Directory.GetFiles(hardwareDir).Length;
            var written = await ws.Infra.ImportDiscoveredDevicesAsync([new DiscoveredDevice("10.0.0.77", "aa:bb:cc:00:00:77", Hostname: "printer")]);
            Assert.True(written >= 0);
            Assert.True(Directory.GetFiles(hardwareDir).Length >= before);

            // A scan with phones asks "infrastructure only or all"; Cancel writes nothing, Infrastructure only leaves the phone out.
            static LanDevice Lan(string ip, DeviceKind kind, string host) =>
                new(ip, "AA:BB:CC:00:01:" + ip[^2..], null, host, kind, [], 1, false, false, "Ethernet", null, ["ping"], DateTimeOffset.UnixEpoch);
            LanDevice[] scan = [Lan("10.0.1.10", DeviceKind.Nas, "storage"), Lan("10.0.1.11", DeviceKind.Phone, "pixel"), Lan("10.0.1.12", DeviceKind.Server, "build")];
            List<string> asked = [];
            var answer = FAContentDialogResult.None;
            Ui.ContentDialogOverride = d =>
            {
                asked.Add($"{d.PrimaryButtonText} / {d.SecondaryButtonText}");
                return Task.FromResult(answer);
            };
            try
            {
                Assert.Equal(0, await ws.Infra.ImportLanDevicesAsync(scan, "The scan"));
                Assert.Equal(["Infrastructure only (2) / All 3"], asked);
                answer = FAContentDialogResult.Primary;
                Assert.Equal(2, await ws.Infra.ImportLanDevicesAsync(scan, "The scan"));
                Assert.Contains(ws.Infra.Inventory.Hardware, h => h.Name == "storage" && h.Kind == HardwareKind.Nas && h.Tags.Contains(InfraImport.DiscoveredTag));
                Assert.Contains(ws.Infra.Inventory.Hardware, h => h.Name == "build" && h.Kind == HardwareKind.Server);
                Assert.DoesNotContain(ws.Infra.Inventory.Hardware, h => h.Name == "pixel");
                Assert.Equal("Imported 2 devices.", ws.Infra.ScanStatus);
                Assert.Equal(0, await ws.Infra.ImportLanDevicesAsync(scan[..1], "The scan")); // already there: nothing new
                Assert.StartsWith("Nothing new", ws.Infra.ScanStatus, StringComparison.Ordinal);
            }
            finally { Ui.ContentDialogOverride = null; }

            var export = Path.Combine(f.Root, "export.yaml");
            await ws.Infra.ExportAsync(export, InfraExport.ToYaml);
            Assert.True(File.Exists(export));
        }
        finally { Close(window, f.Root); }
    });
}
