using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>A key/value grid's search filter, and revealing a row by key (Ctrl+Click on a collection variable).</summary>
[Collection(nameof(SmokeTests))] // the shell's statics
public sealed class VariableSearchTests
{
    static async Task Settle(int frames = 4)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    [Fact]
    public Task Search_filters_rows_and_reveal_focuses_the_value() => Sta.Run(async () =>
    {
        var rows = new TrackedCollection<KeyValueViewModel>(
            [new() { Key = "baseUrl", Value = "https://api.example.com" }, new() { Key = "token", Value = "abc" }, new() { Key = "tenant", Value = "acme" }]);
        var grid = new KeyValueGrid { DataContext = rows };
        var window = new Window { Content = grid, Width = 900, Height = 600 };
        window.Show();
        try
        {
            await Settle();
            KeyValueViewModel[] Shown() => [.. grid.GetVisualDescendants().OfType<TextBox>().Where(t => t.Name == "KeyBox").Select(t => t.DataContext).OfType<KeyValueViewModel>()];

            grid.Filter = "T";
            await Settle();
            Assert.Equal(3, Shown().Length); // key or value, any case (baseUrl matches on its value)
            grid.Filter = "acme";
            await Settle();
            Assert.Equal(["tenant"], Shown().Select(r => r.Key));
            rows.Add(new() { Key = "acmeId", Value = "1" }); // the filtered list follows added rows
            await Settle();
            Assert.Equal(["tenant", "acmeId"], Shown().Select(r => r.Key));

            grid.RevealKey = "token"; // filtered out: the filter is cleared
            await Settle(8);
            Assert.Null(grid.RevealKey);
            Assert.Null(grid.Filter);
            var focused = Assert.IsType<TextBox>(window.FocusManager?.GetFocusedElement());
            Assert.Equal("ValueBox", focused.Name);
            Assert.Same(rows[1], focused.DataContext);
            Assert.Equal("abc", focused.SelectedText);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Editing_a_collection_variable_opens_its_row() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-varsearch-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Vars");
            var store = new WorkspaceStore(root);
            var shop = store.CreateCollection(created, "Shop");
            shop.Variables = [new KeyValue { Key = "baseUrl", Value = "https://shop.test" }, new KeyValue { Key = "token", Value = "t-1" }];
            store.Save(shop);
            var (main, window) = await PluginShellKit.OpenWindowAsync(root);
            var ws = main.Workspace!;
            ws.Open(ws.Workspace.Collections.Single());
            await PluginShellKit.Until(() => ws.SelectedTab is FolderTabViewModel, "the collection page");

            ws.SelectedTab!.EditVariable("token", "Collection"); // what Ctrl+Click on {{token}} runs
            TextBox? focused = null;
            await PluginShellKit.Until(() => (focused = window.FocusManager?.GetFocusedElement() as TextBox) is { Name: "ValueBox" }, "the variable's value focused");
            Assert.Equal("token", ((KeyValueViewModel)focused!.DataContext!).Key);
            Assert.Equal("t-1", focused.SelectedText);
            Assert.Null(((FolderTabViewModel)ws.SelectedTab).RevealVariable);
            await ws.FlushOnExit();
            await PluginShellKit.CloseAsync(window);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });
}
