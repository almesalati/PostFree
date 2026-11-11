using PostFree.Core.Model;
using PostFree.Core.Storage;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>A collection's default environment: opening its requests switches to it; the menu marks it.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class DefaultEnvironmentTests
{
    [Fact]
    public Task Opening_a_request_switches_to_its_collections_environment() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-defenv-" + Guid.NewGuid().ToString("N"));
        var created = WorkspaceStore.Create(root, "Envs");
        var store = new WorkspaceStore(root);
        store.CreateEnvironment(created, "Dev");
        store.CreateEnvironment(created, "Prod");
        store.CreateRequest(store.CreateCollection(created, "Shop"), "Ping");
        store.CreateRequest(store.CreateCollection(created, "Admin"), "Users");
        var (window, _, ws) = await Open(root);
        try
        {
            var shop = ws.Workspace.Collections.Single(c => c.Name == "Shop");
            var node = ws.FindNode(shop)!;
            node.DefaultEnvironmentTargets.Single(t => t.Label == "Prod").Command!.Execute(null);
            Assert.Equal("✓ Prod", node.DefaultEnvironmentTargets.Single(t => t.Label.EndsWith("Prod", StringComparison.Ordinal)).Label);
            Assert.Equal("Prod", ws.SelectedEnvironment.Name); // picking it switches to it at once

            ws.SetActiveEnvironment(ws.Workspace.Environments.Single(e => e.Name == "Dev"));
            ws.Open(ws.Workspace.Collections.Single(c => c.Name == "Admin").Requests.Single());
            Assert.Equal("Dev", ws.SelectedEnvironment.Name); // Admin has none: no switch
            ws.Open(shop.Requests.Single());
            Assert.Equal("Prod", ws.SelectedEnvironment.Name);
            Assert.Contains("Prod", ws.Notice);
            Assert.Equal("✓ None", ws.FindNode(ws.Workspace.Collections.Single(c => c.Name == "Admin"))!.DefaultEnvironmentTargets[0].Label);
        }
        finally { Close(window, root); }
    });
}
