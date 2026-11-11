using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia.Headless;
using Avalonia.Threading;
using PostFree.Core.Brokers;
using PostFree.Core.Model;
using PostFree.Core.Sql;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>
/// The folder, pin, export-preview and variable-check paths on a large workspace, skipped by default. Run in Release:
/// dotnet test --project tests/PostFree.Avalonia.Tests -c Release -- --explicit only --filter-class *FoldersPerfTests
/// Each line: wall time and the worst UI-thread step (the watchdog), which must stay under ~50 ms.
/// </summary>
[Collection(nameof(DatabasesTests))]
public sealed class FoldersPerfTests
{
    static void Report(string line)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        Console.WriteLine(line);
    }

    [Fact(Explicit = true)]
    public Task Folder_trees_pins_export_preview_and_variable_check_at_scale() => Sta.Run(async () =>
    {
        var (root, _) = Generate();
        var store = new WorkspaceStore(root);
        var ws0 = store.Load();
        var t0 = Stopwatch.StartNew();
        for (var g = 0; g < 100; g++)
        {
            var group = new DbGroup { Name = $"db-group-{g:D3}", Seq = g };
            store.Save(group, store.DatabasesPath);
            for (var c = 0; c < 10; c++) store.Save(new DbConnectionModel { Name = $"conn-{g:D3}-{c}", Host = "{{dbHost}}", Seq = c }, group.Path);
            var bg = new BrokerGroup { Name = $"broker-group-{g:D3}", Seq = g };
            store.Save(bg, store.BrokersPath);
            for (var b = 0; b < 20; b++) store.Save(new BrokerModel { Name = $"bus-{g:D3}-{b}", Seq = b }, bg.Path);
        }
        for (var i = 0; i < 500; i++) store.SaveScript($"folder-{i % 25:D2}/script-{i:D3}.sql", "select 1;\n");
        for (var i = 0; i < 1000; i++) store.CreateEnvironment(ws0, $"env-{i:D4}", $"region-{i % 20:D2}/zone-{i % 5}");
        for (var i = 0; i < 1000; i++) store.SaveAnsible($"folder-{i % 50:D2}/play-{i:D4}.yml", "- hosts: all\n  tasks: []\n");
        var shop = store.CreateCollection(ws0, "Big");
        for (var f = 0; f < 50; f++)
        {
            var folder = store.CreateFolder(shop, $"folder-{f:D2}");
            for (var r = 0; r < 100; r++)
            {
                var req = store.CreateRequest(folder, $"request-{f:D2}-{r:D3}");
                req.Url = "{{baseUrl}}/items/" + r + "?k={{apiKey}}";
                store.Save(req);
            }
        }
        Report($"[setup] large workspace written in {t0.ElapsedMilliseconds} ms");

        ConcurrentQueue<double> stalls = new();
        Perf.StartWatchdog(Dispatcher.UIThread, stalls.Enqueue, 0, 2);
        var (window, main, ws) = await Open(root);
        async Task Measure(string name, Func<Task> action)
        {
            await Sta.Idle();
            stalls.Clear();
            var sw = Stopwatch.StartNew();
            await action();
            for (var i = 0; i < 3; i++) { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
            Report($"FOLDERPERF {name,-52} {sw.Elapsed.TotalMilliseconds,8:0.0} ms   worst UI step {(stalls.IsEmpty ? 0 : stalls.Max()),6:0} ms");
        }
        try
        {
            for (var round = 0; round < 2; round++)
            {
                Report($"-- round {round}");
                await Measure("databases reload (1,000 connections, 500 scripts)", () => ws.Databases.ReloadAsync());
                await Measure("brokers reload (2,000 in 100 groups)", () => ws.Brokers.ReloadAsync());
                await Measure("brokers filter keystroke", () => { ws.Brokers.Filter = "bus-05"; return Task.CompletedTask; });
                await Measure("brokers filter cleared", () => { ws.Brokers.Filter = ""; return Task.CompletedTask; });
                await Measure("environments: pin one (sidebar + pickers rebuild)", () =>
                {
                    ws.Pins.Toggle(Pins.Environment(ws.Workspace.Environments[round].Id));
                    return Task.CompletedTask;
                });
                await Measure("environments: move 50 into a folder", () => ws.MoveEnvironmentsAsync([.. ws.Workspace.Environments.Take(50)], round == 0 ? "moved" : ""));
                await Measure("ansible reload (1,000 playbooks, 50 folders)", () => ws.Ansible.ReloadAsync());
                await Measure("export preview (5,000 requests, Postman)", async () =>
                {
                    ExportViewModel.PreviewDelay = TimeSpan.Zero;
                    var vm = new ExportViewModel(ws, ws.Workspace.Collections.Single(c => c.Name == "Big"));
                    vm.SelectedFormat = vm.Formats[0];
                    await vm.Previewing;
                });
                await Measure("check variables (5,000 requests)", async () => await new VariablesCheckViewModel(ws).Checking);
                await Measure("quick open (requests + places + pins)", () =>
                {
                    main.Palette.Open(PaletteMode.Requests);
                    main.Palette.IsOpen = false;
                    return Task.CompletedTask;
                });
            }
        }
        finally
        {
            ExportViewModel.PreviewDelay = TimeSpan.FromMilliseconds(250);
            Close(window, root);
        }
    });
}
