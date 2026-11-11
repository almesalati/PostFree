using PostFree.Core.Storage;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>Copy as ▸ format on a sidebar item: the export's text on the clipboard.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class CopyAsTests
{
    [Fact]
    public Task A_collection_copied_as_http_lands_on_the_clipboard() => Sta.Run(async () =>
    {
        var (root, _) = Generate();
        var store = new WorkspaceStore(root);
        var shop = store.CreateCollection(store.Load(), "Shop");
        var ping = store.CreateRequest(shop, "Ping");
        ping.Url = "https://shop.example/ping";
        store.Save(ping);
        List<string> toasts = [];
        string? copied = null;
        Ui.NotifyOverride = (title, _, _) => toasts.Add(title);
        Ui.CopyOverride = text => copied = text;
        var (window, _, ws) = await Open(root);
        try
        {
            var node = ws.FindNode(ws.Workspace.Collections.Single(c => c.Name == "Shop"))!;
            var http = node.CopyTargets.Single(t => t.Label.StartsWith("HTTP file", StringComparison.Ordinal));
            await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)http.Command!).ExecuteAsync(null);
            Assert.Contains("GET https://shop.example/ping", copied);
            Assert.Equal(["Copied Shop"], toasts);
        }
        finally
        {
            (Ui.NotifyOverride, Ui.CopyOverride) = (null, null);
            Close(window, root);
        }
    });
}
