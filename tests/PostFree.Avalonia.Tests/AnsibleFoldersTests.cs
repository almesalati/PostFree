using FluentAvalonia.UI.Controls;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using static PostFree.Desktop.Tests.DatabasesTests;

namespace PostFree.Desktop.Tests;

/// <summary>Playbook folders in the Ansible pane: nested rows, new folder, drag and Move to, and open tabs following a folder rename.</summary>
[Collection(nameof(DatabasesTests))]
public sealed class AnsibleFoldersTests
{
    [Fact]
    public Task Playbooks_file_into_folders_that_move_and_rename_with_their_tabs() => Sta.Run(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "pf-ansible-folders-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Ops");
        var store = new WorkspaceStore(root);
        const string play = "- hosts: all\n  tasks: []\n";
        store.SaveAnsible("site.yml", play);
        store.SaveAnsible("web/deploy.yml", play);
        var (window, _, ws) = await Open(root);
        try
        {
            var vm = ws.Ansible;
            await vm.ReloadAsync();
            var playbooks = vm.Roots[0];
            string Shape(AnsibleNode n) => n.Children.Count == 0 ? n.Name : $"{n.Name}[{string.Join(",", n.Children.Select(Shape))}]";
            AnsibleNode Node(string path) => Walk(playbooks).Single(n => n.Path == path);
            static IEnumerable<AnsibleNode> Walk(AnsibleNode n) => n.Children.SelectMany(Walk).Prepend(n);

            Assert.Equal("Playbooks[web[deploy],site]", Shape(playbooks));

            // A new folder; site.yml dragged onto it moves in.
            Ui.ContentDialogOverride = dialog =>
            {
                if (dialog.Content is Avalonia.Controls.StackPanel panel && panel.Children.OfType<Avalonia.Controls.TextBox>().FirstOrDefault() is { } box) box.Text = "prod";
                return Task.FromResult(FAContentDialogResult.Primary);
            };
            await vm.NewFolderCommand.ExecuteAsync(Node("web"));
            Assert.True(AnsibleViewModel.CanMove(Node("site.yml"), Node("web/prod")));
            Assert.False(AnsibleViewModel.CanMove(Node("web"), Node("web/prod"))); // not into itself
            await vm.MoveAsync(Node("site.yml"), Node("web/prod"));
            Assert.Equal("Playbooks[web[prod[site],deploy]]", Shape(playbooks));

            // An open playbook follows its folder's rename; Move to sends it back to the top.
            await ws.OpenAnsiblePlaybookAsync("web/deploy.yml");
            var tab = ws.Tabs.OfType<PlaybookTabViewModel>().Single();
            Ui.ContentDialogOverride = dialog =>
            {
                if (dialog.Content is Avalonia.Controls.StackPanel panel && panel.Children.OfType<Avalonia.Controls.TextBox>().FirstOrDefault() is { } box) box.Text = "apps";
                return Task.FromResult(FAContentDialogResult.Primary);
            };
            await vm.RenameCommand.ExecuteAsync(Node("web"));
            Assert.Equal("apps/deploy.yml", tab.Path);
            Assert.Equal(["Top of ansible/", "apps/prod"], vm.MoveTargets(Node("apps/deploy.yml")).Select(t => t.Label));
            await vm.MoveToFolderAsync(Node("apps/deploy.yml"), "");
            Assert.Equal("deploy.yml", tab.Path);
            Assert.True(File.Exists(store.AnsibleFullPath("apps/prod/site.yml")));
        }
        finally
        {
            Ui.ContentDialogOverride = null;
            Close(window, root);
        }
    });
}
