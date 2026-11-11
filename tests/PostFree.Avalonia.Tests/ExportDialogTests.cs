using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Export dialog view-model: tri-state checks, search keeping ancestors, summary, options enabling.</summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class ExportDialogTests
{
    [Fact]
    public Task Checks_cascade_search_keeps_ancestors_and_options_follow_the_format() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-export-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Export");
            var store = new WorkspaceStore(root);
            var c1 = store.CreateCollection(created, "Shop");
            var orders = store.CreateFolder(c1, "Orders");
            store.CreateRequest(orders, "List orders");
            store.CreateRequest(orders, "Create order");
            store.CreateRequest(c1, "Ping");
            var c2 = store.CreateCollection(created, "Admin");
            store.CreateRequest(c2, "Users");
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var main = new MainViewModel(settings, new ServerSession(settings));
            await main.OpenRecentCommand.ExecuteAsync(root);
            var ws = main.Workspace!;
            var item = ws.Workspace.AllItems().First(i => i.Name == "List orders");

            ExportViewModel.SearchDelay = TimeSpan.Zero;
            var vm = new ExportViewModel(ws, item);
            await Sta.Idle();
            ExportNode Row(string name) => vm.Rows.Single(r => r.Name == name);

            // Pre-checked request: ancestors expanded and partial.
            Assert.True(Row("List orders").IsChecked);
            Assert.Null(Row("Orders").IsChecked);
            Assert.Null(Row("Shop").IsChecked);
            Assert.Equal("1 request in 1 collection and 1 folder", vm.Summary);
            Assert.Equal([item.Id], vm.SelectedIds());

            // Checking a folder checks its subtree; the collection stays partial (Ping is not checked).
            Row("Orders").IsChecked = true;
            Assert.True(Row("Create order").IsChecked);
            Assert.Null(Row("Shop").IsChecked);
            Assert.Equal([orders.Id], vm.SelectedIds());
            Row("Ping").IsChecked = true;
            Assert.True(Row("Shop").IsChecked);
            Assert.Equal([c1.Id], vm.SelectedIds());
            Assert.Equal("3 requests in 1 collection and 1 folder", vm.Summary);
            Row("Shop").IsChecked = false;
            Assert.False(Row("List orders").IsChecked);
            Assert.Equal("Nothing selected", vm.Summary);
            Assert.False(vm.ExportCommand.CanExecute(null));

            // Search: matches plus their ancestors, which open.
            vm.Search = "usrs";
            await vm.Filtering;
            await Sta.Idle();
            Assert.Equal(["Admin", "Users"], vm.Rows.Select(r => r.Name));
            Assert.True(Row("Admin").IsExpanded);

            // Select all acts on the visible rows only.
            vm.SelectAllCommand.Execute(null);
            Assert.Equal([c2.Id], vm.SelectedIds());
            Assert.Equal("1 request in 1 collection", vm.Summary);
            Assert.True(vm.ExportCommand.CanExecute(null));

            vm.Search = "";
            await vm.Filtering;
            await Sta.Idle();
            Assert.Contains(vm.Rows, r => r.Name == "Shop");
            vm.SelectNoneCommand.Execute(null);
            Assert.Empty(vm.SelectedIds());

            // Environments are enabled only for formats that carry them; secrets are off by default.
            Assert.False(vm.IncludeSecrets);
            Assert.False(vm.ResolveVariables);
            foreach (var format in vm.Formats)
            {
                vm.SelectedFormat = format;
                Assert.Equal(format.SupportsEnvironments, vm.EnvironmentsEnabled);
            }

            // The window builds with its themes and shows the rows.
            var window = new ExportWindow { DataContext = vm };
            window.Show();
            await Sta.Idle();
            Assert.NotEmpty(window.GetVisualDescendants().OfType<CheckBox>());
            window.Close();
            await ws.FlushOnExit();
        }
        finally
        {
            ExportViewModel.SearchDelay = TimeSpan.FromMilliseconds(200);
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    [Fact]
    public Task Preview_remembered_format_and_folder_and_the_one_step_export() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-export-" + Guid.NewGuid().ToString("N"));
        var outDir = Directory.CreateDirectory(Path.Combine(root, "..", "pf-export-out-" + Guid.NewGuid().ToString("N"))).FullName;
        List<(string Title, string? Start)> asked = [];
        List<string> toasts = [];
        try
        {
            var created = WorkspaceStore.Create(root, "Export");
            var store = new WorkspaceStore(root);
            var shop = store.CreateCollection(created, "Shop");
            var ping = store.CreateRequest(shop, "Ping");
            ping.Url = "https://shop.example/ping";
            store.Save(ping);
            var settings = new AppSettings();
            AppSettings.Current = settings;
            var main = new MainViewModel(settings, new ServerSession(settings));
            await main.OpenRecentCommand.ExecuteAsync(root);
            var ws = main.Workspace!;
            ExportViewModel.PreviewDelay = TimeSpan.Zero;
            Ui.SaveFileOverride = (title, name, start) =>
            {
                asked.Add((title, start));
                return Path.Combine(outDir, name);
            };
            Ui.NotifyOverride = (title, message, _) => toasts.Add(title + ": " + message);

            // The preview lists the files and shows the start of the first; Export writes them and remembers format and folder.
            var vm = new ExportViewModel(ws, shop);
            vm.SelectedFormat = vm.Formats.Single(f => f.Format == Core.Export.ExportFormat.Http);
            await vm.Previewing;
            var file = Assert.Single(vm.PreviewFiles);
            Assert.StartsWith("Shop.http · ", file);
            Assert.Contains("https://shop.example/ping", vm.PreviewText);
            await vm.ExportCommand.ExecuteAsync(null);
            Assert.True(File.Exists(Path.Combine(outDir, "Shop.http")));
            Assert.Equal((outDir, "Http"), (settings.ExportFolder, settings.ExportFormat));
            Assert.Equal(outDir, vm.SavedFolder);
            Assert.Equal(("Export as HTTP file (.http)", (string?)null), asked[0]);

            // Next time: the format picked last; the save dialog opens in the folder used last.
            Assert.Equal(Core.Export.ExportFormat.Http, new ExportViewModel(ws, shop).SelectedFormat?.Format);

            // The collection remembers that export: Export as ▸ Again writes the same file without asking.
            var loadedShop = ws.Workspace.Collections.Single(c => c.Name == "Shop");
            var again = ws.FindNode(loadedShop)!.ExportTargets[0];
            Assert.Equal("Again: HTTP file (.http) to Shop.http", again.Label);
            File.Delete(Path.Combine(outDir, "Shop.http"));
            var asks = asked.Count;
            await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)again.Command!).ExecuteAsync(null);
            Assert.True(File.Exists(Path.Combine(outDir, "Shop.http")));
            Assert.Equal(asks, asked.Count);
            toasts.Clear();

            // Export as ▸ Postman from the collection's menu: one step, a toast says where it went.
            var node = ws.FindNode(ws.Workspace.Collections.Single(c => c.Name == "Shop"))!;
            var postman = node.ExportTargets.Single(t => t.Label.StartsWith("Postman", StringComparison.Ordinal));
            await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)postman.Command!).ExecuteAsync(null);
            Assert.Equal(outDir, asked[^1].Start);
            var written = Assert.Single(Directory.GetFiles(outDir, "*.json"));
            Assert.Contains("https://shop.example/ping", File.ReadAllText(written));
            Assert.StartsWith("Exported Shop: Saved ", Assert.Single(toasts));
            await ws.FlushOnExit();
        }
        finally
        {
            ExportViewModel.PreviewDelay = TimeSpan.FromMilliseconds(250);
            (Ui.SaveFileOverride, Ui.NotifyOverride) = (null, null);
            foreach (var dir in new[] { root, outDir })
                try { Directory.Delete(dir, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });
}
