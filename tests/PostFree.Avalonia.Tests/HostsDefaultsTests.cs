using System.Text.Json;
using Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// Folder defaults in the app on HostsOrganizeTests' tree: filled into a new host (nearest folder first), set on the hosts already there
/// after a confirmation, kept through moves, sorts and renames, never holding a secret, and a jump host that is gone breaking nothing.
/// </summary>
[Collection(nameof(HostsTests))] // the static AppSettings.Current and Ui overrides
public sealed class HostsDefaultsTests
{
    static HostGroup Folder(HostsViewModel hosts, string name) => HostsOrganizeTests.Folder(hosts, name);

    static HostNode Row(HostsViewModel hosts, string name) => HostsOrganizeTests.Row(hosts, name);

    static string GroupJson(HostsViewModel hosts, string name) => File.ReadAllText(Path.Combine(Folder(hosts, name).Path, WorkspaceStore.GroupFile));

    [Fact]
    public Task A_new_host_starts_with_its_folders_defaults_nearest_first() => Sta.Run(() => HostsOrganizeTests.Run(async (hosts, _, _) =>
    {
        var bastion = hosts.Tree.Find("b1")!;
        await hosts.SaveDefaultsAsync(Folder(hosts, "Alpha"), new HostDefaults
        {
            User = "deploy", Port = 2222, Auth = SshAuthKind.PrivateKey, KeyPath = "~/.ssh/alpha", JumpHosts = [bastion.Id], Environment = "prod", Labels = ["web", "nginx"],
        });
        await hosts.SaveDefaultsAsync(Folder(hosts, "Inner"), new HostDefaults { User = "inner", Environment = "staging" });

        // In Inner: its own fields, the rest from Alpha, all visible in the dialog.
        var vm = new HostDialogViewModel(hosts, null, Folder(hosts, "Inner"));
        Assert.Equal(("inner", "2222", SshAuthKind.PrivateKey, "~/.ssh/alpha", "staging", "web, nginx"), (vm.User, vm.Port, vm.Auth, vm.KeyPath, vm.Environment, vm.Labels));
        Assert.Equal([bastion.Id], vm.Jumps.Select(j => j.Host.Id));
        Assert.True(vm.IsPrefilled && vm.ShowJumps);

        // The user can change them; the host keeps what the dialog shows.
        vm.Name = "fresh";
        vm.Address = "127.255.0.50";
        vm.User = "me";
        Assert.True(vm.Validate());
        var r = vm.Result();
        await hosts.SaveHostAsync(r.Host, vm.Group, r.Password, r.PasswordChanged, r.Passphrase, r.PassphraseChanged);
        var saved = hosts.Tree.Find("fresh")!;
        Assert.Equal(("me", 2222, SshAuthKind.PrivateKey, "~/.ssh/alpha", "staging"), (saved.User, saved.Port!.Value, saved.Auth, saved.KeyPath, saved.Environment));
        var file = File.ReadAllText(saved.Path);
        Assert.Contains("\"user\": \"me\"", file, StringComparison.Ordinal); // real settings in the host's file

        // Picking another folder replaces what is still as filled in, not what was typed.
        var moved = new HostDialogViewModel(hosts, null, Folder(hosts, "Alpha"));
        Assert.Equal("deploy", moved.User);
        moved.Port = "2022";
        moved.SelectedGroup = moved.GroupChoices.First(c => c.Value?.Name == "Beta");
        Assert.Equal(("", "2022", SshAuthKind.Password, "", ""), (moved.User, moved.Port, moved.Auth, moved.KeyPath, moved.Environment));
        Assert.Empty(moved.Jumps);
        Assert.False(moved.IsPrefilled);

        // Not a new host: nothing changes it, whatever its folder says.
        var a1 = hosts.Tree.Find("a1")!;
        var editing = new HostDialogViewModel(hosts, a1, a1.Group);
        Assert.Equal("", editing.User);
        Assert.False(editing.IsPrefilled);
        var copy = new HostDialogViewModel(hosts, a1, a1.Group, duplicate: true);
        Assert.Equal("", copy.User);
    }));

    [Fact]
    public Task Moving_a_host_changes_nothing_about_it() => Sta.Run(() => HostsOrganizeTests.Run(async (hosts, _, _) =>
    {
        await hosts.SaveDefaultsAsync(Folder(hosts, "Beta"), new HostDefaults { User = "beta", Environment = "staging" });
        await hosts.DropOnto([Row(hosts, "a1")], Row(hosts, "Beta"), before: false);
        var a1 = hosts.Tree.Find("a1")!;
        Assert.Equal("Beta", a1.Group!.Name);
        Assert.Equal(((string?)null, "prod"), (a1.User, a1.Environment));
    }));

    [Fact]
    public Task Defaults_survive_a_move_a_sort_and_a_rename() => Sta.Run(() => HostsOrganizeTests.Run(async (hosts, _, _) =>
    {
        var defaults = new HostDefaults { User = "deploy", Port = 2222, Auth = SshAuthKind.DefaultKeys, KeyPath = "~/.ssh/k", JumpHosts = [hosts.Tree.Find("b1")!.Id], Environment = "prod", Labels = ["web"] };
        var json = JsonSerializer.Serialize(defaults, WorkspaceStore.Json);
        void Kept(string name)
        {
            Assert.Empty(hosts.Tree.Notices);
            Assert.Equal(json, JsonSerializer.Serialize(Folder(hosts, name).Defaults, WorkspaceStore.Json));
            Assert.Contains("\"defaults\"", GroupJson(hosts, name), StringComparison.Ordinal);
        }
        await hosts.SaveDefaultsAsync(Folder(hosts, "Inner"), defaults);
        await hosts.SaveDefaultsAsync(Folder(hosts, "Beta"), defaults);
        Kept("Inner");

        // Moved into another folder, and to in front of a row.
        await hosts.DropOnto([Row(hosts, "Inner")], Row(hosts, "Beta"), before: false);
        Assert.Equal("Beta", Folder(hosts, "Inner").Parent!.Name);
        Kept("Inner");
        await hosts.DropOnto([Row(hosts, "Beta")], Row(hosts, "Alpha"), before: true);
        Assert.Equal(["Beta", "Alpha"], hosts.Tree.Root.Groups.Select(g => g.Name));
        Kept("Beta");

        // Through the Organize menu's command too.
        hosts.Selection = [Row(hosts, "Inner")];
        await hosts.MoveToCommand.ExecuteAsync(null);
        Assert.Null(Folder(hosts, "Inner").Parent!.Parent);
        Kept("Inner");

        // Sorted: the top level renumbers Beta after Alpha.
        await hosts.SortFolderCommand.ExecuteAsync(null);
        Assert.Equal("Alpha", hosts.Tree.Root.Groups[0].Name);
        Kept("Beta");

        // Renamed: the directory moves, the defaults stay.
        Ui.ContentDialogOverride = d =>
        {
            ((StackPanel)d.Content!).Children.OfType<TextBox>().Single().Text = "Beta two";
            return Task.FromResult(FAContentDialogResult.Primary);
        };
        await hosts.RenameCommand.ExecuteAsync(Row(hosts, "Beta"));
        Kept("Beta two");
    }));

    [Fact]
    public Task The_dialog_edits_defaults_and_never_a_secret() => Sta.Run(() => HostsOrganizeTests.Run(async (hosts, _, _) =>
    {
        hosts.SetSecret(hosts.Tree.Find("a1")!.Id, HostsViewModel.PasswordKey, "s3cret-host");
        Ui.ShowDialogOverride = w =>
        {
            Assert.IsType<FolderDefaultsDialog>(w);
            var form = Assert.IsType<FolderDefaultsViewModel>(w.DataContext);
            Assert.False(form.HasInherited);
            Assert.DoesNotContain(typeof(FolderDefaultsViewModel).GetProperties(), p => p.Name.Contains("Password", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("Passphrase", StringComparison.OrdinalIgnoreCase));
            form.User = " deploy ";
            form.Port = "not a port";
            Assert.False(form.Validate());
            form.Port = "2222";
            form.SelectedAuth = FolderDefaultsViewModel.AuthChoices.First(c => c.Value == SshAuthKind.PrivateKey);
            Assert.False(form.Validate()); // the key file is missing
            form.KeyPath = "~/.ssh/alpha";
            form.JumpToAdd = form.JumpChoices.First(j => j.Host.Name == "b1");
            form.AddJumpCommand.Execute(null);
            form.Environment = "prod";
            form.Labels = "web, WEB, nginx";
            Assert.True(form.Validate());
            return Task.FromResult<bool?>(true);
        };
        await hosts.EditFolderDefaultsCommand.ExecuteAsync(Row(hosts, "Alpha"));
        Ui.ShowDialogOverride = null;
        var d = Folder(hosts, "Alpha").Defaults!;
        Assert.Equal(("deploy", 2222, SshAuthKind.PrivateKey, "~/.ssh/alpha", "prod"), (d.User, d.Port!.Value, d.Auth!.Value, d.KeyPath, d.Environment));
        Assert.Equal(["web", "nginx"], d.Labels);
        Assert.Equal(hosts.Tree.Find("b1")!.Id, Assert.Single(d.JumpHosts!));
        var json = GroupJson(hosts, "Alpha");
        Assert.DoesNotContain("s3cret-host", json, StringComparison.Ordinal);
        Assert.DoesNotContain("password\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("passphrase", json, StringComparison.OrdinalIgnoreCase);

        // In the card when the folder is selected, in the menu, and what the folders under it see.
        hosts.Selection = [Row(hosts, "Alpha")];
        Assert.Contains("user deploy · port 2222", hosts.CardDetail, StringComparison.Ordinal);
        Assert.Contains("jump b1", hosts.CardDetail, StringComparison.Ordinal);
        var entries = HostMenus.Context(hosts, Row(hosts, "Alpha"), hosts.SelectedHosts(), false).Items.OfType<MenuItem>().Select(i => i.Header).ToList();
        Assert.Contains("Folder defaults…", entries);
        Assert.Contains("Apply to the hosts in this folder…", entries);
        Assert.DoesNotContain("Apply to the hosts in this folder…", HostMenus.Context(hosts, Row(hosts, "Beta"), [hosts.Tree.Find("b1")!], false).Items.OfType<MenuItem>().Select(i => i.Header));
        Assert.True(new FolderDefaultsViewModel(hosts, Folder(hosts, "Inner")).HasInherited);

        // Emptied: the file goes back to how it was.
        Ui.ShowDialogOverride = w =>
        {
            var form = (FolderDefaultsViewModel)w.DataContext!;
            (form.User, form.Port, form.KeyPath, form.Environment, form.Labels) = ("", "", "", "", "");
            form.SelectedAuth = FolderDefaultsViewModel.AuthChoices[0];
            form.RemoveJumpCommand.Execute(form.Jumps[0]);
            return Task.FromResult<bool?>(true);
        };
        await hosts.EditFolderDefaultsCommand.ExecuteAsync(Row(hosts, "Alpha"));
        Ui.ShowDialogOverride = null;
        Assert.Null(Folder(hosts, "Alpha").Defaults);
        Assert.DoesNotContain("defaults", GroupJson(hosts, "Alpha"), StringComparison.Ordinal);
    }));

    [Fact]
    public Task Apply_sets_what_the_folder_sets_after_saying_what_changes() => Sta.Run(() => HostsOrganizeTests.Run(async (hosts, _, _) =>
    {
        // a1 is prod with web, a2 dev with web, a3 prod with db, Inner / i1 under Alpha, and a Windows box without SSH.
        await hosts.SaveHostAsync(new HostModel { Name = "win", Address = "127.255.0.8", Protocols = new HostProtocols { Ssh = false, Rdp = new RdpSettings() } }, Folder(hosts, "Alpha"), null, false, null, false);
        await hosts.SaveDefaultsAsync(Folder(hosts, "Inner"), new HostDefaults { User = "inner" });
        await hosts.SaveDefaultsAsync(Folder(hosts, "Alpha"), new HostDefaults { User = "deploy", Environment = "prod", Labels = ["fleet"] });
        var a3Before = File.ReadAllText(hosts.Tree.Find("b1")!.Path);

        string? asked = null;
        Ui.ContentDialogOverride = d =>
        {
            asked = d.Content?.ToString();
            return Task.FromResult(FAContentDialogResult.None);
        };
        await hosts.ApplyFolderDefaultsCommand.ExecuteAsync(Row(hosts, "Alpha"));
        Assert.Contains("5 of 5 hosts in Alpha will change", asked, StringComparison.Ordinal);
        Assert.Contains("user deploy · environment prod · labels fleet", asked, StringComparison.Ordinal);
        Assert.Null(hosts.Tree.Find("a1")!.User); // cancelled: nothing changed

        Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
        await hosts.ApplyFolderDefaultsCommand.ExecuteAsync(Row(hosts, "Alpha"));
        var a2 = hosts.Tree.Find("a2")!;
        Assert.Equal(("deploy", "prod", SshAuthKind.Password), (a2.User, a2.Environment, a2.Auth));
        Assert.Equal(["web", "fleet"], a2.Labels); // added to what it had
        var i1 = hosts.Tree.Find("i1")!;
        Assert.Equal(((string?)null, "prod"), (i1.User, i1.Environment)); // Inner sets the user: that's Inner's to give
        var win = hosts.Tree.Find("win")!;
        Assert.Equal(((string?)null, "prod"), (win.User, win.Environment)); // no SSH: no login
        Assert.Equal(a3Before, File.ReadAllText(hosts.Tree.Find("b1")!.Path)); // another folder

        // Again: nothing left to change, and it says so.
        asked = null;
        Ui.ContentDialogOverride = d =>
        {
            asked = d.Content?.ToString();
            return Task.FromResult(FAContentDialogResult.None);
        };
        await hosts.ApplyFolderDefaultsCommand.ExecuteAsync(Row(hosts, "Alpha"));
        Assert.Contains("already have these settings", asked, StringComparison.Ordinal);
    }));

    [Fact]
    public Task A_jump_host_that_is_gone_breaks_nothing() => Sta.Run(() => HostsOrganizeTests.Run(async (hosts, _, _) =>
    {
        var gone = hosts.Tree.Find("b1")!;
        await hosts.SaveDefaultsAsync(Folder(hosts, "Alpha"), new HostDefaults { JumpHosts = [gone.Id] });

        // Deleting it warns about the folder that names it, and goes through.
        string? asked = null;
        Ui.ContentDialogOverride = d =>
        {
            asked = d.Content?.ToString();
            return Task.FromResult(FAContentDialogResult.Primary);
        };
        await hosts.DeleteCommand.ExecuteAsync(Row(hosts, "b1"));
        Assert.Contains("The defaults of Alpha name this as a jump host", asked, StringComparison.Ordinal);
        Assert.Null(hosts.Tree.Find(gone.Id));
        Assert.Single(Folder(hosts, "Alpha").Defaults!.JumpHosts!); // the file still says so, as a host's would

        // The dialog drops it, the card says what the rest of the app says, applying sets nothing.
        Assert.Empty(new HostDialogViewModel(hosts, null, Folder(hosts, "Alpha")).Jumps);
        Assert.Empty(new FolderDefaultsViewModel(hosts, Folder(hosts, "Alpha")).Jumps);
        hosts.Selection = [Row(hosts, "Alpha")];
        Assert.Contains("a missing host", hosts.CardDetail, StringComparison.Ordinal);
        var before = hosts.Tree.Find("a1")!.JumpHosts.Count;
        await hosts.ApplyDefaultsAsync(Folder(hosts, "Alpha"));
        Assert.Equal(before, hosts.Tree.Find("a1")!.JumpHosts.Count);

        // Deleting the folder that names a host warns about the hosts, not itself.
        var a1 = hosts.Tree.Find("a1")!;
        await hosts.SaveDefaultsAsync(Folder(hosts, "Inner"), new HostDefaults { JumpHosts = [a1.Id] });
        asked = null;
        Ui.ContentDialogOverride = d =>
        {
            asked = d.Content?.ToString();
            return Task.FromResult(FAContentDialogResult.None);
        };
        await hosts.DeleteCommand.ExecuteAsync(Row(hosts, "Alpha"));
        Assert.DoesNotContain("The defaults of", asked, StringComparison.Ordinal);
    }));
}
