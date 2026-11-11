using FluentAvalonia.UI.Controls;
using PostFree.Core.Brokers;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>Groups in the Message brokers pane: nested rows, collapse, filter, new group, moves by drop and Move to, delete.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class BrokerGroupsTests
{
    [Fact]
    public Task Brokers_sit_in_groups_that_nest_collapse_filter_and_move() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-brokers-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Brokers");
        var store = new WorkspaceStore(root);
        var prod = new BrokerGroup { Name = "Production" };
        store.Save(prod, store.BrokersPath);
        store.Save(new BrokerModel { Name = "orders-bus", ApiUrl = "http://orders:15672" }, prod.Path);
        store.Save(new BrokerModel { Name = "lab", ApiUrl = "http://lab:15672", Seq = 1 });
        var (window, _, ws) = await Open(root);
        try
        {
            var vm = ws.Brokers;
            await vm.WhenIdle;
            BrokerRow Row(string name) => vm.Rows.Single(r => r.Name == name);
            string[] Names() => [.. vm.Rows.Select(r => new string(' ', r.Depth) + r.Name)];

            Assert.Equal(["Production", " orders-bus", "lab"], Names());
            Assert.Equal("1", Row("Production").Detail);

            // Collapsing hides a group's brokers; a filter shows matches under their groups, open.
            vm.ToggleCommand.Execute(Row("Production"));
            Assert.Equal(["Production", "lab"], Names());
            vm.Filter = "orders";
            Assert.Equal(["Production", " orders-bus"], Names());
            vm.Filter = "";
            vm.ToggleCommand.Execute(Row("Production"));

            // A new group inside Production; the broker dropped on it moves into its folder.
            Ui.ContentDialogOverride = dialog =>
            {
                if (dialog.Content is Avalonia.Controls.StackPanel panel && panel.Children.OfType<Avalonia.Controls.TextBox>().FirstOrDefault() is { } box) box.Text = "EU";
                return Task.FromResult(FAContentDialogResult.Primary);
            };
            await vm.NewGroupCommand.ExecuteAsync(Row("Production"));
            Ui.ContentDialogOverride = null;
            await vm.WhenIdle;
            Assert.Equal(["Production", " EU", " orders-bus", "lab"], Names());
            Assert.True(vm.CanDrop(Row("lab"), Row("EU")));
            Assert.False(vm.CanDrop(Row("Production"), Row("EU"))); // not into a group inside it
            await vm.DropOnto(Row("lab"), Row("EU"));
            await vm.WhenIdle;
            Assert.Equal(["Production", " EU", "  lab", " orders-bus"], Names());
            Assert.True(File.Exists(Path.Combine(store.BrokersPath, "Production", "EU", "lab.broker.json")));

            // Move to the top level; deleting a group deletes the brokers in it from the workspace.
            Assert.Equal(["Top level"], vm.MoveTargets(Row("EU")).Select(t => t.Label)); // it is in Production already
            await vm.MoveToCommand.ExecuteAsync(vm.MoveTargets(Row("orders-bus")).Single(t => t.Label == "Top level").Request);
            await vm.WhenIdle;
            Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
            await vm.DeleteGroupCommand.ExecuteAsync(Row("Production"));
            Ui.ContentDialogOverride = null;
            await vm.WhenIdle;
            Assert.Equal(["orders-bus"], Names());
            Assert.Equal(["orders-bus"], store.LoadBrokers().Brokers.Select(b => b.Name));
        }
        finally { Close(window, root); }
    });
}
