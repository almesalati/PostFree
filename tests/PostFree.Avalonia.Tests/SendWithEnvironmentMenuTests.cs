using CommunityToolkit.Mvvm.Input;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>The sidebar's "Send with environment" on a request.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class SendWithEnvironmentMenuTests
{
    [Fact]
    public Task It_sends_once_with_the_environment_and_leaves_the_active_one() => Sta.Run(async () =>
    {
        using var server = new PluginHooksTests.Recorder();
        var (root, _) = Generate();
        var store = new WorkspaceStore(root);
        var loaded = store.Load();
        var request = store.CreateRequest(store.CreateCollection(loaded, "Api"), "Ping");
        (request.Method, request.Url) = ("POST", server.Url + "/{{where}}");
        store.Save(request);
        var (window, _, ws) = await Open(root);
        try
        {
            ws.AddEnvironment("Staging", "", null, [new() { Key = "where", Value = "staging" }]);
            var active = ws.SelectedEnvironment;
            var node = ws.Roots.SelectMany(r => r.SelfAndDescendants()).Single(n => n.Item.Id == request.Id);
            var target = node.SendTargets.Single(t => t.Label.EndsWith("Staging", StringComparison.Ordinal));
            await ((IAsyncRelayCommand)target.Command!).ExecuteAsync(null);
            Assert.EndsWith("/staging", Assert.Single(server.Requests).Path);
            Assert.Same(active, ws.SelectedEnvironment);

            // No environment is none, not the active one.
            ws.SetActiveEnvironment(ws.Workspace.Environments.Single(e => e.Name == "Staging"));
            target = node.SendTargets.Single(t => t.Label.EndsWith(WorkspaceViewModel.NoEnvironment.Name, StringComparison.Ordinal));
            await ((IAsyncRelayCommand)target.Command!).ExecuteAsync(null);
            Assert.DoesNotContain("staging", server.Requests.Last().Path, StringComparison.Ordinal);
            Assert.Equal(2, server.Requests.Count);
            Assert.Empty(ws.Roots.Single(r => r.Name == "Api").SendTargets);
        }
        finally { Close(window, root); }
    });
}
