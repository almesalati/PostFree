using FluentAvalonia.UI.Controls;
using PostFree.Core.Brokers;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>Bundles in the app: a collection and a broker exported from one workspace, imported into another through File > Import.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class BundleUiTests
{
    [Fact]
    public Task Items_exported_as_a_bundle_import_into_another_workspace() => Sta.Run(async () =>
    {
        var (source, _) = Generate();
        var store = new WorkspaceStore(source);
        var created = store.Load();
        var shop = store.CreateCollection(created, "Shop");
        store.CreateRequest(shop, "Ping");
        store.Save(new BrokerModel { Name = "bus" });
        var target = Path.Combine(Path.GetTempPath(), "pf-bundle-ui-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(target, "Target");
        var outDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "pf-bundle-out-" + Guid.NewGuid().ToString("N"))).FullName;
        Ui.SaveFileOverride = (_, name, _) => Path.Combine(outDir, name);
        Ui.NotifyOverride = (_, _, _) => { };
        var (window, main, ws) = await Open(source);
        try
        {
            await ws.Brokers.WhenIdle;
            await ws.ExportItemBundleAsync(ws.Workspace.Collections.Single(c => c.Name == "Shop"));
            await ws.Brokers.ExportItemsCommand.ExecuteAsync(ws.Brokers.Rows.Single(r => r.Name == "bus"));
            var bundles = Directory.GetFiles(outDir, "*.postfree.zip").Order().ToList();
            Assert.Equal(["Shop.postfree.zip", "bus.postfree.zip"], bundles.Select(Path.GetFileName).OrderDescending());

            await main.OpenRecentCommand.ExecuteAsync(target);
            var other = main.Workspace!;
            await other.Brokers.WhenIdle;
            Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary); // Keep mine
            await other.ImportFilesAsync(bundles);
            await other.Brokers.WhenIdle;
            Assert.Equal("Ping", Assert.Single(other.Workspace.Collections).Requests.Single().Name);
            Assert.Equal(["bus"], other.Brokers.Brokers.Select(b => b.Name));
        }
        finally
        {
            (Ui.SaveFileOverride, Ui.NotifyOverride, Ui.ContentDialogOverride) = (null, null, null);
            Close(window, source);
            foreach (var dir in new[] { target, outDir })
                try { Directory.Delete(dir, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });
}
