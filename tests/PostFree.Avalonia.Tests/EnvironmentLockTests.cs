using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>
/// Environments locked to a collection: the picker offers them only there and switches when another collection's request opens;
/// the overview lists every environment; Ctrl+Click on an environment variable opens its row.
/// </summary>
[Collection(nameof(SmokeTests))] // the shell's statics
public sealed class EnvironmentLockTests
{
    [Fact]
    public Task Locked_environments_follow_their_collection() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-envlock-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Lock");
            var store = new WorkspaceStore(root);
            var (shop, admin) = (store.CreateCollection(created, "Shop"), store.CreateCollection(created, "Admin"));
            store.CreateRequest(shop, "list");
            store.CreateRequest(admin, "users");
            store.CreateEnvironment(created, "Shared");
            foreach (var (name, collection, token) in new[] { ("Shop dev", shop, "s-1"), ("Admin dev", admin, "a-1") })
            {
                var env = store.CreateEnvironment(created, name);
                (env.CollectionId, env.Variables) = (collection.Id, [new() { Key = "baseUrl", Value = "https://x" }, new() { Key = "token", Value = token }]);
                store.Save(env);
            }
            var (main, window) = await PluginShellKit.OpenWindowAsync(root);
            var ws = main.Workspace!;
            RequestItem Request(string collection) => ws.Workspace.Collections.Single(c => c.Name == collection).Requests.Single();

            ws.Open(Request("Shop"));
            ws.SetActiveEnvironment(ws.Workspace.Environments.Single(e => e.Name == "Shop dev"));
            Assert.Equal(["No environment", "Shop dev", "Shared"], ws.EnvironmentOptions.Select(e => e.Name));
            Assert.Equal("s-1", ws.CreateVariableContext(Request("Shop")).Resolve("{{token}}"));
            Assert.Equal("{{token}}", ws.CreateVariableContext(Request("Admin")).Resolve("{{token}}")); // locked out of Admin

            ws.Open(Request("Admin")); // the Shop environment doesn't apply here: the picker moves to Admin's
            Assert.Equal("Admin dev", ws.ActiveEnvironment?.Name);
            Assert.DoesNotContain(ws.EnvironmentOptions, e => e.Name == "Shop dev");
            Assert.Contains("Admin dev", ws.Notice);

            ws.SelectedTab!.EditVariable("token", "Environment · Admin dev"); // what Ctrl+Click on {{token}} runs
            var envs = Assert.IsType<EnvironmentsTabViewModel>(ws.SelectedTab);
            Assert.Equal((EnvironmentsTabViewModel.EnvironmentsSection, "Admin dev"), (envs.Section, envs.Selected?.Name));
            TextBox? focused = null;
            await PluginShellKit.Until(() => (focused = window.FocusManager?.GetFocusedElement() as TextBox) is { Name: "ValueBox" }, "the variable's value focused");
            Assert.Equal("token", ((EnvVarViewModel)focused!.DataContext!).Key);

            envs.Section = EnvironmentsTabViewModel.OverviewSection;
            Assert.Equal(["Admin dev", "Shop dev", "Shared"], envs.Home.Select(r => r.Env.Name)); // by collection, shared ones last
            Assert.Equal("Admin dev", envs.Home.Single(r => r.IsActive).Env.Name);
            Assert.Equal("3 environments · 2 locked to a collection", envs.HomeSummary);
            await PluginShellKit.Until(() => window.GetVisualDescendants().OfType<ListBox>().FirstOrDefault(l => l.Name == "HomeList") is { } list
                && PluginShellKit.Texts(list).Contains("Shop") && PluginShellKit.Texts(list).Contains("All collections"), "the overview's lock labels");

            // A row's menu: Duplicate copies what the tab shows (an unsaved edit too) with the lock; Lock to ▸ is a tab edit.
            var shopDev = envs.Environments.Single(e => e.Name == "Shop dev");
            shopDev.Variables.Single(v => v.Key == "token").Value = "s-2";
            var actions = new EnvironmentActions(envs, shopDev);
            Assert.Equal(("Set active", "Pin to top"), (actions.UseHeader, actions.PinHeader));
            actions.DuplicateCommand.Execute(null);
            var copy = ws.Workspace.Environments.Single(e => e.Name == "Shop dev Copy");
            Assert.Equal((shop.Id, "s-2"), (copy.CollectionId, copy.Variables.Single(v => v.Key == "token").Value));
            Assert.Equal("Shop dev Copy", envs.Selected?.Name);
            Assert.Equal(["All collections", "✓ Shop", "Admin"], actions.LockTargets.Select(t => t.Label));
            actions.LockTargets[0].Command!.Execute(null);
            Assert.False(shopDev.IsLocked);
            envs.Section = EnvironmentsTabViewModel.OverviewSection;
            Control? row = null;
            await PluginShellKit.Until(() => (row = window.GetVisualDescendants().OfType<ListBox>().FirstOrDefault(l => l.Name == "HomeList")?.ContainerFromIndex(0)) is not null, "the overview's first row");
            var args = new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = row };
            row!.RaiseEvent(args); // right-click: the environment's menu
            Assert.True(args.Handled);
            var view = row.FindAncestorOfType<Desktop.Views.EnvironmentsView>()!;
            Assert.True(view.TryFindResource("EnvironmentMenu", out var menu) && menu is ContextMenu { IsOpen: true, DataContext: EnvironmentActions });
            ((ContextMenu)menu!).Close();
            envs.Selected = envs.Environments.Single(e => e.Name == "Admin dev");

            envs.Selected!.Collection = envs.CollectionChoices[0]; // unlock Admin dev, saved with the tab
            envs.Save();
            Assert.Null(ws.Workspace.Environments.Single(e => e.Name == "Admin dev").CollectionId);
            Assert.Contains(ws.EnvironmentOptions, e => e.Name == "Admin dev");
            await ws.FlushOnExit();
            await PluginShellKit.CloseAsync(window);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    });

    [Fact]
    public Task Each_collection_keeps_its_own_environment() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-envpick-" + Guid.NewGuid().ToString("N"));
        try
        {
            var created = WorkspaceStore.Create(root, "Picks");
            var store = new WorkspaceStore(root);
            store.CreateRequest(store.CreateCollection(created, "Shop"), "list");
            store.CreateRequest(store.CreateCollection(created, "Admin"), "users");
            store.CreateEnvironment(created, "Dev");
            store.CreateEnvironment(created, "Prod");
            var (main, window) = await PluginShellKit.OpenWindowAsync(root);
            var ws = main.Workspace!;
            Folder Collection(string name) => ws.Workspace.Collections.Single(c => c.Name == name);
            EnvironmentModel Env(string name) => ws.Workspace.Environments.Single(e => e.Name == name);

            ws.Open(Collection("Shop").Requests.Single());
            ws.SelectedEnvironment = ws.EnvironmentOptions.Single(e => e.Name == "Prod"); // the toolbar picker
            ws.Open(Collection("Admin").Requests.Single());
            Assert.Equal("Prod", ws.SelectedEnvironment.Name); // nothing picked for Admin yet: no switch
            ws.SelectedEnvironment = ws.EnvironmentOptions.Single(e => e.Name == "Dev");
            ws.Open(Collection("Shop").Requests.Single());
            Assert.Equal("Prod", ws.SelectedEnvironment.Name); // Shop's own pick back, Admin's didn't override it
            ws.Open(Collection("Admin").Requests.Single());
            Assert.Equal("Dev", ws.SelectedEnvironment.Name);
            ws.SelectedEnvironment = WorkspaceViewModel.NoEnvironment; // "none" is a pick too
            ws.Open(Collection("Shop").Requests.Single());
            ws.Open(Collection("Admin").Requests.Single());
            Assert.Null(ws.ActiveEnvironment);
            Assert.Empty(ws.State.CurrentValues(Collection("Shop").Id)); // the picks aren't collection variables

            ws.OpenEnvironments(); // a new environment belongs to the collection being worked on
            var tab = Assert.IsType<EnvironmentsTabViewModel>(ws.SelectedTab);
            tab.CreateCommand.Execute(null);
            Assert.Equal(Collection("Admin").Id, Env("New Environment").CollectionId);
            Assert.Equal("Admin", tab.Selected?.Collection.Name);
            tab.Save();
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
