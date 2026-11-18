using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>A collection's Overview renders its description as Markdown; Edit shows the source, and the render follows on leaving it.</summary>
[Collection(nameof(SmokeTests))] // the shell's statics
public sealed class CollectionOverviewTests
{
    [Fact]
    public Task The_overview_renders_markdown_and_edit_shows_its_source() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-overview-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Overview");
            var store = new WorkspaceStore(root);
            var shop = store.CreateCollection(created, "Shop");
            shop.Description = "# Shop API\n\n**Orders** and <script>x</script>\n\n| a | b |\n|---|---|\n| 1 | 2 |";
            store.Save(shop);
            store.CreateCollection(created, "Empty");
            var (main, window) = await PluginShellKit.OpenWindowAsync(root);
            var ws = main.Workspace!;

            ws.Open(ws.Workspace.Collections.Single(c => c.Name == "Shop"));
            FolderView? page = null;
            await PluginShellKit.Until(() => (page = window.GetVisualDescendants().OfType<FolderView>().FirstOrDefault(v => v.IsEffectivelyVisible)) is not null, "the collection page");
            var tab = (FolderTabViewModel)page!.DataContext!;
            Assert.False(tab.EditDescription); // a description to read: rendered
            HtmlPreview? preview = null;
            await PluginShellKit.Until(() => (preview = page.GetVisualDescendants().OfType<HtmlPreview>().FirstOrDefault(p => p.IsEffectivelyVisible)) is not null, "the rendered overview");
            Assert.Contains("<h1", preview!.Html);
            Assert.Contains("<strong>Orders</strong>", preview.Html);
            Assert.Contains("<table>", preview.Html);
            Assert.Contains("&lt;script&gt;", preview.Html); // raw HTML is text
            Assert.DoesNotContain("<script>", preview.Html);

            // Edit: the source; typing doesn't render; leaving Edit does.
            tab.EditDescription = true;
            await PluginShellKit.Settle(3);
            Assert.False(preview.IsEffectivelyVisible);
            Assert.Contains(page.GetVisualDescendants().OfType<TextBox>(), t => t.IsEffectivelyVisible && t.Text == tab.Description);
            var before = preview.Html;
            tab.Description = "## Changed";
            Assert.Equal(before, preview.Html);
            tab.EditDescription = false;
            await PluginShellKit.Settle(3);
            Assert.Contains("<h2", preview.Html);
            Assert.True(tab.IsDirty);
            tab.SaveCommand.Execute(null); // else closing asks to save it

            // No description: starts in the editor.
            ws.Open(ws.Workspace.Collections.Single(c => c.Name == "Empty"));
            await PluginShellKit.Until(() => ws.SelectedTab is FolderTabViewModel { Title: "Empty" }, "the empty collection's page");
            Assert.True(((FolderTabViewModel)ws.SelectedTab!).EditDescription);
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
