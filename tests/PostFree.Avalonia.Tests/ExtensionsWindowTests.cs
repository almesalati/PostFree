using Avalonia.Controls;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Plugins;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>The Extensions window's actions, against a real catalog. Everything takes effect after a restart, so "restart required" is what the actions change.</summary>
[Collection(nameof(SmokeTests))] // the shell's statics
public sealed class ExtensionsWindowTests : IDisposable
{
    readonly PluginShellKit _kit = new();

    public void Dispose()
    {
        (Ui.ShowDialogOverride, Ui.ContentDialogOverride) = (null, null);
        _kit.Dispose();
    }

    static PluginRowViewModel Row(ExtensionsViewModel vm, string id) => vm.Plugins.Single(p => p.Id == id);

    static async Task<ExtensionsViewModel> Open()
    {
        var vm = new ExtensionsViewModel();
        await vm.RefreshAsync();
        return vm;
    }

    [Fact]
    public Task Enable_and_disable_ask_for_a_restart_only_while_they_differ_from_this_run() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var vm = await Open();
        Assert.True(Row(vm, id).IsOk);
        Assert.False(vm.RestartRequired);

        await Row(vm, id).DisableCommand.ExecuteAsync(null);
        Assert.Equal("Disabled", Row(vm, id).StateText);
        Assert.True(vm.RestartRequired);
        Assert.Contains("Keeps running", Row(vm, id).RestartNote);

        await Row(vm, id).EnableCommand.ExecuteAsync(null);
        Assert.Equal("Enabled", Row(vm, id).StateText);
        Assert.False(vm.RestartRequired);
    });

    [Fact]
    public Task Uninstall_confirms_and_can_be_cancelled_and_applies_at_the_next_start() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var vm = await Open();

        Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.None);
        await Row(vm, id).UninstallCommand.ExecuteAsync(null);
        Assert.False(vm.RestartRequired); // said no

        Ui.ContentDialogOverride = _ => Task.FromResult(FAContentDialogResult.Primary);
        await Row(vm, id).UninstallCommand.ExecuteAsync(null);
        Assert.Equal("Uninstalls at restart", Row(vm, id).StateText);
        Assert.True(Row(vm, id).CanCancelUninstall);
        Assert.True(vm.RestartRequired);

        await Row(vm, id).CancelUninstallCommand.ExecuteAsync(null);
        Assert.Equal("Enabled", Row(vm, id).StateText);
        Assert.False(vm.RestartRequired);

        await Row(vm, id).UninstallCommand.ExecuteAsync(null);
        await _kit.StartAsync(); // the next run
        vm = await Open();
        Assert.Empty(vm.Plugins);
        Assert.True(vm.IsEmpty);
    });

    /// <summary>The checkbox in the uninstall confirmation: off by default, plain about what it deletes, and nothing is deleted until the next start.</summary>
    [Fact]
    public Task Uninstall_offers_to_delete_the_data_off_by_default() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        var service = await _kit.InstallAndStartAsync(id);
        var data = service.Catalog.DataFolder(id);
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "settings.json"), "{}");
        var vm = await Open();

        CheckBox? box = null;
        Ui.ContentDialogOverride = dialog =>
        {
            box = ((StackPanel)dialog.Content!).Children.OfType<CheckBox>().Single();
            return Task.FromResult(FAContentDialogResult.Primary);
        };
        await Row(vm, id).UninstallCommand.ExecuteAsync(null);

        Assert.NotNull(box);
        Assert.NotEqual(true, box.IsChecked);
        var said = Assert.IsType<TextBlock>(box.Content).Text!;
        Assert.Contains("everything it saved", said);
        Assert.Contains(data, said);
        Assert.Contains("cannot be undone", said);
        Assert.Contains("kept for a later reinstall", Row(vm, id).RestartNote);

        // Unticked: the next start keeps the data.
        await _kit.StartAsync();
        Assert.True(File.Exists(Path.Combine(data, "settings.json")));

        // Ticked: nothing goes yet, and the next start deletes it.
        var again = PluginShellKit.NewId();
        service = await _kit.InstallAndStartAsync(again);
        var dataAgain = service.Catalog.DataFolder(again);
        Directory.CreateDirectory(dataAgain);
        File.WriteAllText(Path.Combine(dataAgain, "settings.json"), "{}");
        vm = await Open();
        Ui.ContentDialogOverride = dialog =>
        {
            ((StackPanel)dialog.Content!).Children.OfType<CheckBox>().Single().IsChecked = true;
            return Task.FromResult(FAContentDialogResult.Primary);
        };
        await Row(vm, again).UninstallCommand.ExecuteAsync(null);
        Assert.Contains("deleted", Row(vm, again).RestartNote);
        Assert.True(File.Exists(Path.Combine(dataAgain, "settings.json")));

        await _kit.StartAsync();
        Assert.False(Directory.Exists(dataAgain));
    });

    [Fact]
    public Task Declining_the_uninstall_ignores_the_checkbox() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var vm = await Open();

        Ui.ContentDialogOverride = dialog =>
        {
            ((StackPanel)dialog.Content!).Children.OfType<CheckBox>().Single().IsChecked = true;
            return Task.FromResult(FAContentDialogResult.None);
        };
        await Row(vm, id).UninstallCommand.ExecuteAsync(null);

        Assert.True(Row(vm, id).IsOk);
        Assert.False(vm.RestartRequired);
    });

    [Fact]
    public Task Install_from_file_needs_consent_and_is_pending_until_a_restart() => Sta.Run(async () =>
    {
        await _kit.StartAsync();
        var vm = await Open();
        Assert.True(vm.IsEmpty);
        var id = PluginShellKit.NewId();
        var package = _kit.Package(id);

        PluginConsentViewModel? asked = null;
        Ui.ShowDialogOverride = window =>
        {
            asked = (PluginConsentViewModel)window.DataContext!;
            return Task.FromResult<bool?>(null); // Cancel
        };
        await vm.InstallFileAsync(package);
        Assert.NotNull(asked);
        Assert.Empty(vm.Plugins);

        Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(true);
        await vm.InstallFileAsync(package);
        Assert.Equal("Installs at restart", Row(vm, id).StateText);
        Assert.True(vm.RestartRequired);
        Assert.Same(Row(vm, id), vm.Selected);
        Assert.False(PluginShellKit.Loaded(id));

        await _kit.StartAsync();
        vm = await Open();
        Assert.True(Row(vm, id).IsOk);
        Assert.False(vm.RestartRequired);
    });

    [Fact]
    public Task A_refused_install_shows_why_and_changes_nothing() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var vm = await Open();
        Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(true);

        await vm.InstallFileAsync(_kit.Package(id)); // the same version again
        Assert.Contains("already installed", vm.Error);
        Assert.Single(vm.Plugins);
    });

    [Fact]
    public Task Load_errors_faults_and_shell_problems_show_on_the_plugin() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        var service = await _kit.InstallAndStartAsync(id, "ThrowingPlugin", """{ "commands": [{ "id": "say", "title": "Tools/Say" }] }""");
        service.AddShellProblem(id, "The shortcut was not bound.");
        await service.Runtime.ActivateAsync(id);

        var vm = await Open();
        var row = Row(vm, id);
        Assert.Equal("Failed", row.StateText);
        Assert.True(row.IsError);
        Assert.Contains(row.Problems, p => p.Contains("activation exploded", StringComparison.Ordinal));
        Assert.Contains("The shortcut was not bound.", row.Problems);
        Assert.False(vm.RestartRequired); // failed in this run, stays enabled: the next start just tries again

        // Files gone from under it: reported as invalid by the scan, and it can still be uninstalled.
        File.Delete(Path.Combine(_kit.Root, id, "1.0.0", "plugin.json"));
        vm = await Open();
        Assert.Equal("Invalid", Row(vm, id).StateText);
        Assert.True(Row(vm, id).CanUninstall);
        Assert.NotEmpty(Row(vm, id).Problems);
    });

    [Fact]
    public Task The_window_shows_the_list_the_restart_banner_and_runs_restart() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var vm = await Open();
        var restarts = 0;
        Ui.RestartOverride = () => restarts++;

        var window = new ExtensionsWindow { DataContext = vm };
        window.Show();
        await PluginShellKit.Settle(3);
        Assert.Contains("Test plugin", PluginShellKit.Texts(window));
        Assert.Contains(window.GetVisualDescendants().OfType<FAInfoBar>(), bar => bar.Title == "Restart required" && !bar.IsEffectivelyVisible);

        await Row(vm, id).DisableCommand.ExecuteAsync(null);
        await PluginShellKit.Settle(3);
        Assert.Contains(window.GetVisualDescendants().OfType<FAInfoBar>(), bar => bar.Title == "Restart required" && bar.IsEffectivelyVisible);
        // What a screen reader says: the banner by name, the row as text rather than a type name.
        Assert.All(window.GetVisualDescendants().OfType<FAInfoBar>(), bar => Assert.Equal(bar.Title, Avalonia.Automation.AutomationProperties.GetName(bar)));
        Assert.Equal($"{Row(vm, id).Name} {Row(vm, id).VersionText}, Disabled", Row(vm, id).ToString());
        vm.RestartCommand.Execute(null);
        Assert.Equal(1, restarts);
        window.Close();
    });

    [Fact]
    public Task The_empty_state_offers_a_way_forward_and_safe_mode_has_a_banner() => Sta.Run(async () =>
    {
        await _kit.StartAsync(safeMode: true);
        var vm = await Open();
        var window = new ExtensionsWindow { DataContext = vm };
        window.Show();
        await PluginShellKit.Settle(3);

        Assert.Contains("No plugins installed", PluginShellKit.Texts(window));
        Assert.Contains(window.GetVisualDescendants().OfType<Avalonia.Controls.Button>(), b => Equals(b.Content, "Install from file…") && b.IsEffectivelyVisible);
        Assert.Contains(window.GetVisualDescendants().OfType<FAInfoBar>(), bar => bar.Title == "Safe mode: plugins are off" && bar.IsEffectivelyVisible);
        window.Close();
    });

    [Fact]
    public Task It_opens_from_the_tools_menu_and_the_command_palette() => Sta.Run(async () =>
    {
        await _kit.StartAsync();
        var (main, window) = await PluginShellKit.OpenWindowAsync();

        var entry = main.Find("Tools/Extensions…");
        Assert.True(entry.InMenu);
        Assert.True(entry.InPalette);
        main.Palette.Open(PaletteMode.Commands);
        main.Palette.Query = "Extensions";
        await PluginShellKit.Settle(5);
        Assert.Contains(main.Palette.Items, i => i.Payload is ShellCommand { Path: "Tools/Extensions…" });
        main.Palette.IsOpen = false;
        window.Close();
    });
}
