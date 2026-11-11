using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>Check variables: missing ones with the picked environment, opening where one is used, the window builds.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class VariablesCheckTests
{
    [Fact]
    public Task Missing_variables_follow_the_environment_and_open_where_used() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-varcheck-" + Guid.NewGuid().ToString("N"));
        var created = WorkspaceStore.Create(root, "Vars");
        var store = new WorkspaceStore(root);
        var ping = store.CreateRequest(store.CreateCollection(created, "Shop"), "Ping");
        ping.Url = "{{baseUrl}}/ping";
        store.Save(ping);
        var dev = store.CreateEnvironment(created, "Dev");
        dev.Variables.Add(new EnvVariable { Key = "baseUrl", Value = "https://dev" });
        store.Save(dev);
        var (window, _, ws) = await Open(root);
        try
        {
            var vm = new VariablesCheckViewModel(ws); // No environment active
            await vm.Checking;
            Assert.Equal(["baseUrl"], vm.Missing.Select(m => m.Name));
            Assert.Equal("Shop / Ping", vm.Missing[0].UsedIn);
            vm.Environment = vm.Environments.Single(e => e.Name == "Dev");
            await vm.Checking;
            Assert.Empty(vm.Missing);
            Assert.StartsWith("Every variable used is defined", vm.Summary);

            vm.Environment = WorkspaceViewModel.NoEnvironment;
            await vm.Checking;
            vm.OpenCommand.Execute(vm.Missing[0]);
            Assert.Equal("Ping", (ws.SelectedTab?.Item as TreeItem)?.Name);

            var check = new VariablesCheckWindow { DataContext = vm };
            check.Show();
            await Sta.Idle();
            Assert.NotEmpty(check.GetVisualDescendants().OfType<ListBoxItem>());
            check.Close();
        }
        finally { Close(window, root); }
    });
}
