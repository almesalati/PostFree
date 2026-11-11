using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>Compare with… on an environment: rows masked and filtered, the window builds.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class EnvironmentCompareTests
{
    [Fact]
    public Task Two_environments_compare_with_secrets_masked() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-envcmp-" + Guid.NewGuid().ToString("N"));
        var created = WorkspaceStore.Create(root, "Envs");
        var store = new WorkspaceStore(root);
        var dev = store.CreateEnvironment(created, "Dev");
        dev.Variables.AddRange([new EnvVariable { Key = "baseUrl", Value = "https://dev" }, new EnvVariable { Key = "token", Value = "", Secret = true }, new EnvVariable { Key = "same", Value = "1" }]);
        store.Save(dev);
        var prod = store.CreateEnvironment(created, "Prod");
        prod.Variables.AddRange([new EnvVariable { Key = "baseUrl", Value = "https://prod" }, new EnvVariable { Key = "same", Value = "1" }]);
        store.Save(prod);
        var (window, _, ws) = await Open(root);
        try
        {
            var devModel = ws.Workspace.Environments.Single(e => e.Name == "Dev");
            ws.State.Set(devModel.Id, "token", "s3cret", secret: true);
            var vm = new EnvironmentCompareViewModel(ws, devModel);
            Assert.Equal("Prod", vm.Right?.Name);
            Assert.Equal(["baseUrl", "token"], vm.Rows.Select(r => r.Key)); // differences only
            Assert.Equal(("••••••", "—", "only in Dev"), (vm.Rows[1].A, vm.Rows[1].B, vm.Rows[1].State));
            Assert.Equal("1 differ, 1 only in Dev, 0 only in Prod, 1 the same", vm.Summary);
            vm.DifferencesOnly = false;
            Assert.Equal(3, vm.Rows.Count);

            var compare = new EnvironmentCompareWindow { DataContext = vm };
            compare.Show();
            await Sta.Idle();
            Assert.NotEmpty(compare.GetVisualDescendants().OfType<ListBoxItem>());
            compare.Close();
        }
        finally { Close(window, root); }
    });
}
