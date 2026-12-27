using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>The sidebar's Environments section and the Variables tab, scoped to the selected collection unless they show all.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class EnvironmentFilterTests
{
    [Fact]
    public Task Only_the_selected_collections_environments_are_listed_unless_all_are_shown() => Sta.Run(async () =>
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
            Assert.False(sidebar.ShowAllEnvironments); // off at first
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

            sidebar.ShowAllEnvironments = true;
            Assert.Contains("Shop dev", Names());
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task The_variables_tab_follows_the_collection_and_keeps_edits_in_sight() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-envscope-" + Guid.NewGuid().ToString("N"));
        var created = WorkspaceStore.Create(root, "Envs");
        var store = new WorkspaceStore(root);
        store.CreateEnvironment(created, "Shared");
        foreach (var name in new[] { "Shop", "Blog" })
        {
            var env = store.CreateEnvironment(created, name + " dev");
            env.CollectionId = store.CreateCollection(created, name).Id;
            env.Variables = [new() { Key = name + "_key", Value = "1" }];
            store.Save(env);
        }
        var (window, _, ws) = await Open(root);
        try
        {
            var sidebar = ws.Sidebar;
            Folder Collection(string name) => ws.Workspace.Collections.Single(c => c.Name == name);
            sidebar.SelectCollection(Collection("Shop"));
            ws.OpenEnvironments();
            var tab = Assert.IsType<EnvironmentsTabViewModel>(ws.SelectedTab);
            string[] Nav() => [.. tab.Nav.OfType<VariableSetViewModel>().Select(s => s.Name)];
            EnvironmentViewModel Env(string name) => tab.Environments.Single(e => e.Name == name);
            await Settle(4);
            Assert.Equal(["Globals", "Shop dev", "Shared", "Shop"], Nav());
            Assert.True(tab.Current is { Name: "Shop dev" or "Shared" });

            // Another collection: the list and the editor follow.
            tab.Edit(Env("Shop dev"));
            sidebar.SelectCollection(Collection("Blog"));
            await Settle(4);
            Assert.Equal(["Globals", "Blog dev", "Shared", "Blog"], Nav());
            Assert.NotEqual("Shop dev", tab.Current!.Name);
            tab.Query = "Shop_key";
            Assert.Equal((true, "Nothing matches for Blog."), (tab.NothingFound, tab.NothingFoundText));
            tab.Query = "";

            // Opened from elsewhere: listed while it is in the editor. With unsaved edits it stays, and the editor stays on it.
            ws.EditEnvironment(Env("Shop dev").Model);
            Assert.Contains("Shop dev", Nav());
            Env("Shop dev").Variables[0].Value = "2";
            sidebar.SelectCollection(null);
            sidebar.SelectCollection(Collection("Blog"));
            await Settle(4);
            Assert.Equal("Shop dev", tab.Current!.Name);
            Assert.Contains("Shop dev", Nav());
            tab.Revert(Env("Shop dev"));

            sidebar.ShowAllEnvironments = true;
            Assert.Equal(["Globals", "Blog dev", "Shop dev", "Shared", "Shop", "Blog"], Nav());
            sidebar.ShowAllEnvironments = false;
            Assert.Equal(["Globals", "Blog dev", "Shared", "Blog"], Nav());

            // A new one is for the collection the list shows.
            tab.Edit(tab.GlobalSet);
            tab.CreateCommand.Execute(null);
            Assert.Equal("Blog", tab.Selected!.Collection.Name);
        }
        finally { Close(window, root); }
    });
}
