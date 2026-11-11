using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>Duplicate copies a request as its tab shows it (unsaved edits included) and the tab's Duplicate opens the copy.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class DuplicateTests
{
    [Fact]
    public Task Duplicating_an_edited_request_copies_what_its_tab_shows_and_opens_the_copy() => Sta.Run(async () =>
    {
        var (root, _) = Generate();
        var store = new WorkspaceStore(root);
        var shop = store.CreateCollection(store.Load(), "Shop");
        var order = store.CreateRequest(shop, "Order");
        (order.Method, order.Url) = ("POST", "https://shop.example/orders");
        order.Headers.Add(new KeyValue { Key = "X-Saved", Value = "1" });
        store.Save(order);
        var (window, main, ws) = await Open(root);
        try
        {
            var request = ws.Workspace.Collections.Single(c => c.Name == "Shop").Requests.Single();
            ws.Open(request);
            var tab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
            tab.Url = "https://shop.example/orders?draft=1";
            tab.BodyMode = BodyMode.Raw;
            tab.BodyRaw = """{"sku":"A-1"}""";
            await Until(() => tab.IsDirty, "the edits mark the tab unsaved");

            await main.DuplicateTabCommand.ExecuteAsync(tab);

            var copyTab = Assert.IsType<RequestTabViewModel>(ws.SelectedTab);
            Assert.NotSame(tab, copyTab);
            var copy = copyTab.ItemModel;
            Assert.Equal(("Order Copy", "POST", "https://shop.example/orders?draft=1", """{"sku":"A-1"}"""), (copy.Name, copy.Method, copy.Url, copy.Body.Raw));
            Assert.Contains(copy.Headers, h => h.Key == "X-Saved");
            var onDisk = new WorkspaceStore(root).Load().Collections.Single(c => c.Name == "Shop").Requests.Single(r => r.Name == "Order Copy");
            Assert.Equal(("https://shop.example/orders?draft=1", """{"sku":"A-1"}"""), (onDisk.Url, onDisk.Body.Raw));
            Assert.True(tab.IsDirty); // the original keeps its unsaved edits
        }
        finally { Close(window, root); }
    });
}
