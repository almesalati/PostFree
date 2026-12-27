using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>The sidebar's Environments section filtered to the selected collection.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class EnvironmentFilterTests
{
    [Fact]
    public Task The_filter_lists_only_environments_for_the_selected_collection() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-envfilter-" + Guid.NewGuid().ToString("N"));
        var created = WorkspaceStore.Create(root, "Envs");
        var store = new WorkspaceStore(root);
        var shop = store.CreateCollection(created, "Shop");
        var blog = store.CreateCollection(created, "Blog");
        store.CreateEnvironment(created, "Shared");
        foreach (var (name, collection) in new[] { ("Shop dev", shop), ("Blog dev", blog) })
        {
            var env = store.CreateEnvironment(created, name, "dev");
            env.CollectionId = collection.Id;
            store.Save(env);
        }
        var (window, _, ws) = await Open(root);
        try
        {
            var sidebar = ws.Sidebar;
            string[] Names() => [.. sidebar.Environments.OfType<SidebarEnvironment>().Select(e => e.Name)];
            Folder Collection(string name) => ws.Workspace.Collections.Single(c => c.Name == name);

            sidebar.SelectCollection(Collection("Shop"));
            Assert.Equal(["Blog dev", "Shop dev", "Shared"], Names()); // off at first

            sidebar.FilterEnvironments = true;
            Assert.Equal(["Shop dev", "Shared"], Names());
            Assert.Equal(1, sidebar.Environments.OfType<SidebarEnvironmentFolder>().Single().Count);
            sidebar.SelectCollection(Collection("Blog"));
            Assert.Equal(["Blog dev", "Shared"], Names());
            sidebar.SelectCollection(null);
            Assert.Equal(["Blog dev", "Shop dev", "Shared"], Names());

            // A new one belongs to the selected collection, so it shows (and can be renamed) right away.
            sidebar.SelectCollection(Collection("Blog"));
            sidebar.NewEnvironmentCommand.Execute(null);
            Assert.Equal(Collection("Blog").Id, ws.Workspace.Environments.Single(e => e.Name == "New Environment").CollectionId);
            Assert.Contains("New Environment", Names());

            sidebar.FilterEnvironments = false;
            Assert.Contains("Shop dev", Names());
        }
        finally { Close(window, root); }
    });
}
