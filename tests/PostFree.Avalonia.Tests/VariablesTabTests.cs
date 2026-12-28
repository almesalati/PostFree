using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>The Variables tab: globals, environments and collection variables in one list; each set tracks and saves its own edits.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class VariablesTabTests
{
    static string Generate()
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-variables-" + Guid.NewGuid().ToString("N"));
        var created = WorkspaceStore.Create(root, "Variables");
        var store = new WorkspaceStore(root);
        var shop = store.CreateCollection(created, "Shop");
        shop.Variables = [new() { Key = "currency", Value = "EUR" }, new() { Key = "page_size", Value = "20" }];
        store.Save(shop);
        store.CreateRequest(shop, "List orders");
        store.CreateCollection(created, "Blog");
        created.Info.Globals = [new() { Key = "tenant", Value = "acme" }];
        store.SaveInfo(created.Info);
        foreach (var (name, folder, locked) in new[] { ("Local", "", false), ("Staging", "remote", true), ("Production", "remote", true) })
        {
            var env = store.CreateEnvironment(created, name, folder);
            env.CollectionId = locked ? shop.Id : null;
            env.Variables = [new() { Key = "base_url", Value = $"https://{name.ToLowerInvariant()}.shop.example" }, new() { Key = "api_key", Secret = true }, new() { Key = "timeout", Value = "30" }];
            store.Save(env);
        }
        return root;
    }

    static EnvironmentsTabViewModel OpenTab(WorkspaceViewModel ws)
    {
        ws.OpenEnvironments();
        return Assert.IsType<EnvironmentsTabViewModel>(ws.SelectedTab);
    }

    static KeyValueViewModel Row(PlainVariablesViewModel set, string key) => set.Variables.Single(v => v.Key == key);

    [Fact]
    public Task One_list_finds_every_set_and_a_save_writes_only_the_edited_ones() => Sta.Run(async () =>
    {
        var root = Generate();
        var (window, _, ws) = await Open(root);
        try
        {
            var tab = OpenTab(ws);
            string[] Nav() => [.. tab.Nav.Select(r => r is VariableGroup g ? g.Title : ((VariableSetViewModel)r).Name)];
            Assert.Equal(["Globals", "ENVIRONMENTS", "Production", "Staging", "Local", "COLLECTIONS", "Shop"], Nav()); // the sidebar's collection
            ws.Sidebar.ShowAllEnvironments = true;
            Assert.Equal(["Globals", "ENVIRONMENTS", "Production", "Staging", "Local", "COLLECTIONS", "Shop", "Blog"], Nav());
            tab.Query = "currency"; // a variable's name finds the set that has it
            Assert.Equal(["COLLECTIONS", "Shop"], Nav());
            tab.Query = "nothing like it";
            Assert.True(tab.NothingFound);
            Assert.NotNull(tab.Current); // the editor keeps what it shows
            tab.Query = "";

            var shop = tab.Collections.Single(c => c.Name == "Shop");
            tab.Edit(shop);
            await Settle(4);
            Assert.Same(shop, window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "NavList").SelectedItem);
            Assert.False(tab.IsDirty); // showing a set edits nothing
            Row(shop, "currency").Value = "USD";
            tab.Environments.Single(e => e.Name == "Local").Variables[0].Value = "http://localhost";
            Assert.True(tab.IsDirty);
            Assert.Equal(["Local", "Shop"], tab.Environments.Concat<VariableSetViewModel>(tab.Collections).Where(s => s.IsDirty).Select(s => s.Name));

            var untouched = Directory.EnumerateFiles(root, "Staging*", SearchOption.AllDirectories).Single();
            var stamp = File.GetLastWriteTimeUtc(untouched);
            tab.Save();
            Assert.False(tab.IsDirty || shop.IsDirty);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(untouched));
            var disk = new WorkspaceStore(root).Load();
            Assert.Equal("USD", disk.Collections.Single(c => c.Name == "Shop").Variables[0].Value);
            Assert.Equal("http://localhost", disk.Environments.Single(e => e.Name == "Local").Variables[0].Value);
            Assert.Same(shop, tab.Current); // saving keeps the place
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Edits_survive_changes_made_elsewhere_and_can_be_discarded_one_set_at_a_time() => Sta.Run(async () =>
    {
        var root = Generate();
        var (window, _, ws) = await Open(root);
        try
        {
            var tab = OpenTab(ws);
            var (shop, local) = (tab.Collections.Single(c => c.Name == "Shop"), tab.Environments.Single(e => e.Name == "Local"));
            var folder = shop.Collection!;
            Row(shop, "currency").Value = "USD";
            local.Variables[0].Value = "http://localhost";

            // Set from a request (Extract to variable): the edited row stays, the others follow.
            ws.SetVariable(VariableScope.Collection, folder.Requests.Single(), "page_size", "50");
            ws.SetVariable(VariableScope.Globals, null, "tenant", "globex");
            Assert.Equal(("USD", "50"), (Row(shop, "currency").Value, Row(shop, "page_size").Value));
            Assert.Equal("globex", tab.Globals.Single().Value);
            Assert.False(tab.GlobalSet.IsDirty);

            // The collection's own page has other edits pending: it takes the saved variables and keeps its edits.
            ws.Open(folder);
            var page = Assert.IsType<FolderTabViewModel>(ws.SelectedTab);
            page.Description = "typed";
            tab.Revert(local);
            Assert.Equal("https://local.shop.example", local.Variables[0].Value);
            Assert.True(tab.IsDirty); // Shop's edit is still there
            tab.Save();
            Assert.Equal(("typed", "USD", true), (page.Description, page.Variables[0].Value, page.IsDirty));
            page.Save();
            Assert.Equal("USD", Row(shop, "currency").Value);
            Assert.False(tab.IsDirty);

            // Deleted elsewhere while edited here: a save writes it again.
            local.Variables[0].Value = "http://kept";
            var model = ws.Workspace.Environments.Single(e => e.Name == "Local");
            ws.Store.Delete(ws.Workspace, model);
            ws.EditVariables(null); // any later change syncs the tab
            ws.SetVariable(VariableScope.Globals, null, "tenant", "acme");
            Assert.Contains(local, tab.Environments);
            tab.Save();
            Assert.Equal("http://kept", ws.Workspace.Environments.Single(e => e.Name == "Local").Variables[0].Value);
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task A_value_edited_here_and_changed_elsewhere_is_marked() => Sta.Run(async () =>
    {
        var root = Generate();
        var (window, _, ws) = await Open(root);
        try
        {
            var tab = OpenTab(ws);
            var (shop, local) = (tab.Collections.Single(c => c.Name == "Shop"), tab.Environments.Single(e => e.Name == "Local"));
            Row(shop, "currency").Value = "USD";
            var url = local.Variables.Single(v => v.Key == "base_url");
            url.Value = "http://mine";

            ws.SetVariable(VariableScope.Collection, shop.Collection!.Requests.Single(), "page_size", "50"); // another row: no conflict
            Assert.False(shop.HasConflicts);
            ws.SetVariable(VariableScope.Collection, shop.Collection!.Requests.Single(), "currency", "GBP");
            ws.SetVariable(VariableScope.Environment, null, "base_url", "http://theirs", false, local.Model);
            Assert.Equal(("USD", "GBP", true), (Row(shop, "currency").Value, Row(shop, "currency").Theirs, shop.HasConflicts));
            Assert.Equal(("http://mine", "http://theirs", true), (url.Value, url.Theirs, local.HasConflicts));

            // A later unrelated change keeps the mark; the sign takes the other value.
            ws.SetVariable(VariableScope.Globals, null, "tenant", "globex");
            Assert.True(url.HasConflict);
            tab.Edit(local);
            await Settle(4);
            var sign = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsVisible && b.DataContext == url
                && Avalonia.Automation.AutomationProperties.GetName(b) == "Use the value changed elsewhere");
            sign.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(("http://theirs", false), (url.Value, local.HasConflicts));

            tab.Save(); // the other set keeps this tab's edit
            Assert.False(shop.HasConflicts || tab.IsDirty);
            var disk = new WorkspaceStore(root).Load();
            Assert.Equal("USD", disk.Collections.Single(c => c.Name == "Shop").Variables.Single(v => v.Key == "currency").Value);
            Assert.Equal("http://theirs", disk.Environments.Single(e => e.Name == "Local").Variables.Single(v => v.Key == "base_url").Value);
        }
        finally { Close(window, root); }
    });

    [Fact]
    public Task Changes_on_the_tab_reach_the_sidebar_and_a_new_environment_is_named_at_once() => Sta.Run(async () =>
    {
        var root = Generate();
        var (window, _, ws) = await Open(root);
        try
        {
            ws.Sidebar.ShowAllEnvironments = true;
            string[] Sidebar() => [.. ws.Sidebar.Environments.OfType<SidebarEnvironment>().Select(e => $"{e.Name} {e.Count}")];
            Assert.Equal(["Production 3", "Staging 3", "Local 3"], Sidebar());
            var tab = OpenTab(ws);
            tab.Edit(tab.Collections.Single(c => c.Name == "Blog"));
            await Settle(4);
            tab.CreateCommand.Execute(null);
            TextBox? focused = null;
            await PluginShellKit.Until(() => (focused = window.FocusManager?.GetFocusedElement() as TextBox) is { Name: "NameBox" }, "the name box focused");
            Assert.Equal("New Environment", focused!.SelectedText);
            Assert.Equal("Blog", tab.Selected!.Collection.Name); // for the collection in the editor
            Assert.False(tab.IsDirty);
            Assert.Contains("New Environment 0", Sidebar());

            focused.Text = "Blog dev";
            tab.Selected.Variables.Add(new EnvVarViewModel { Key = "host", Value = "blog" });
            tab.Save();
            Assert.Equal(["Blog dev 1", "Production 3", "Staging 3", "Local 3"], Sidebar().Order(StringComparer.Ordinal).OrderBy(s => s.StartsWith("Local") ? 3 : s.StartsWith("Staging") ? 2 : s.StartsWith("Production") ? 1 : 0));

            Ui.ContentDialogOverride = _ => Task.FromResult(FluentAvalonia.UI.Controls.FAContentDialogResult.Primary);
            await tab.DeleteCommand.ExecuteAsync(tab.Selected);
            Assert.DoesNotContain("Blog dev 1", Sidebar());
            Assert.NotNull(tab.Current);

            // An empty section says why.
            ws.Sidebar.ShowAllEnvironments = false;
            ws.Sidebar.SelectCollection(ws.Workspace.Collections.Single(c => c.Name == "Blog"));
            Assert.Equal("", ws.Sidebar.EnvironmentsHint); // Local is shared
            ws.LockEnvironment(ws.Workspace.Environments.Single(e => e.Name == "Local"), ws.Workspace.Collections.Single(c => c.Name == "Shop"));
            Assert.Equal("None for Blog.", ws.Sidebar.EnvironmentsHint);
        }
        finally
        {
            Ui.ContentDialogOverride = null;
            Close(window, root);
        }
    });

    [Fact]
    public Task A_long_set_fills_in_steps_and_a_reveal_waits_for_its_row() => Sta.Run(async () =>
    {
        var root = Generate();
        var (window, _, ws) = await Open(root);
        try
        {
            var env = ws.Workspace.Environments.Single(e => e.Name == "Local");
            env.Variables = [.. Enumerable.Range(0, 60).Select(i => new EnvVariable { Key = "key" + i, Value = "v" + i })];
            ws.Store.Save(env);
            ws.EditEnvironment(env);
            ((EnvironmentsTabViewModel)ws.SelectedTab!).RevealVariable = "key55";
            TextBox? focused = null;
            await PluginShellKit.Until(() => (focused = window.FocusManager?.GetFocusedElement() as TextBox) is { Name: "ValueBox" }, "the revealed row focused");
            Assert.Equal("key55", ((EnvVarViewModel)focused!.DataContext!).Key);
            var scroller = window.GetVisualDescendants().OfType<Desktop.Views.KeyValueGrid>().Single(g => g.Name == "VariablesGrid").FindControl<ScrollViewer>("Scroller")!;
            await PluginShellKit.Until(() => double.IsPositiveInfinity(scroller.MaxHeight), "the list at its full height");
            Assert.True(scroller.Viewport.Height > 300);
        }
        finally { Close(window, root); }
    });

    /// <summary>
    /// Screenshots for review, light and dark, wide and narrow: artifacts/variables-screens/. Run on demand:
    /// dotnet test --project tests/PostFree.Avalonia.Tests --filter-class "*VariablesTabTests" -- --explicit only
    /// </summary>
    [Fact(Explicit = true)]
    public Task Screenshots() => Sta.Run(async () =>
    {
        var dir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SourceFile())!, "..", "..", "artifacts", "variables-screens"));
        Directory.CreateDirectory(dir);
        var root = Generate();
        var (window, _, ws) = await Open(root);
        try
        {
            ws.SetActiveEnvironment(ws.Workspace.Environments.Single(e => e.Name == "Staging"));
            var tab = OpenTab(ws);
            var staging = tab.Environments.Single(e => e.Name == "Staging");
            staging.Variables.Single(v => v.Key == "api_key").Current = "not-a-real-key";
            foreach (var (theme, width) in ((ThemeVariant, double)[])[(ThemeVariant.Light, 1400), (ThemeVariant.Dark, 1400), (ThemeVariant.Light, 900)])
            {
                Application.Current!.RequestedThemeVariant = theme;
                window.Width = width;
                foreach (var (name, set) in new (string, VariableSetViewModel)[] { ("environment", staging), ("collection", tab.Collections[0]), ("globals", tab.GlobalSet) })
                {
                    tab.Edit(set);
                    await Settle(12);
                    await Task.Delay(100);
                    await Settle(6);
                    using var frame = window.CaptureRenderedFrame()!;
                    frame.Save(Path.Combine(dir, $"{name}-{theme}-{width}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                }
            }
        }
        finally { Close(window, root); }
    });

    static string SourceFile([CallerFilePath] string path = "") => path;
}
