using Avalonia.Controls;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Plugins;
using PostFree.Core.Tests;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Installing over an installed plugin reads as what it is. The owner's rule is pinned here: an update must not quietly gain access to requests and secrets.</summary>
[Collection(nameof(SmokeTests))] // the dialog and the Extensions window use the shell's statics
public sealed class PluginUpdateConsentTests : IDisposable
{
    const string Id = "com.example.test";
    const string OneCommand = """{ "commands": [{ "id": "say", "title": "Tools/Say" }] }""";
    const string WithHook = """{ "commands": [{ "id": "say", "title": "Tools/Say" }], "requestHooks": [{ "id": "sign", "title": "Sign requests" }] }""";
    const string WithPane = """{ "commands": [{ "id": "say", "title": "Tools/Say" }], "panes": [{ "id": "pane", "title": "Hello pane" }] }""";

    readonly PluginShellKit _kit = new();

    public void Dispose()
    {
        Ui.ShowDialogOverride = null;
        _kit.Dispose();
    }

    async Task<PluginInspection> Package(string version, string contributions, string id = Id) =>
        await PluginPackage.InspectAsync(PluginTestKit.StubPackage(_kit.Folder, PluginTestKit.Manifest(id: id, version: version, contributions: contributions)));

    /// <summary>A plugin in place at this version, as the catalog reports it.</summary>
    async Task<PluginEntry> Installed(string version, string contributions, string? pending = null, PluginState state = PluginState.Enabled) => new()
    {
        Id = Id,
        State = state,
        Version = version,
        PendingVersion = pending,
        Directory = "somewhere",
        Manifest = (await Package(version, contributions)).Manifest,
    };

    async Task<PluginConsentViewModel> Consent(string version, string contributions, string installedVersion, string installedContributions) =>
        new(await Package(version, contributions), await Installed(installedVersion, installedContributions));

    [Fact]
    public async Task A_newer_version_reads_as_an_update_that_applies_at_the_next_start()
    {
        var vm = await Consent("1.1.0", OneCommand, "1.0.0", OneCommand);

        Assert.Equal("Update Test plugin from 1.0.0 to 1.1.0", vm.Heading);
        Assert.Equal("Update", vm.ActionText);
        Assert.Equal("Update plugin", vm.WindowTitle);
        Assert.Contains("stays until the app restarts", vm.Update);
        Assert.True(vm.CanInstall);
        Assert.False(vm.IsDowngrade);
    }

    [Fact]
    public async Task A_first_install_is_still_a_plain_install()
    {
        var vm = new PluginConsentViewModel(await Package("1.0.0", WithHook));

        Assert.Equal("Test plugin", vm.Heading);
        Assert.Equal("Install", vm.ActionText);
        Assert.Null(vm.Update);
        Assert.Empty(vm.NewContributions);
        Assert.Null(vm.NewWarning);
        Assert.False(vm.GainsRequestHooks);
        Assert.Equal(PluginConsentViewModel.HooksWarning, vm.HooksMessage);
    }

    [Fact]
    public async Task What_changed_in_its_contributions_is_listed()
    {
        var same = await Consent("1.1.0", OneCommand, "1.0.0", OneCommand);
        Assert.Empty(same.NewContributions);
        Assert.Empty(same.RemovedContributions);
        Assert.Null(same.NewWarning);
        Assert.Contains("same things as version 1.0.0", same.UnchangedNote);

        var changed = await Consent("1.1.0", WithPane, "1.0.0", """{ "commands": [{ "id": "say", "title": "Tools/Say" }, { "id": "boom", "title": "Tools/Boom" }] }""");
        Assert.Equal(["Adds the sidebar pane \"Hello pane\""], changed.NewContributions);
        Assert.Equal(["Adds the command \"Tools/Boom\""], changed.RemovedContributions);
        Assert.Null(changed.UnchangedNote);
    }

    /// <summary>The owner's decision. Same warning, same bar, and it says the access is new.</summary>
    [Fact]
    public async Task An_update_that_newly_declares_hooks_gets_the_warning_a_fresh_install_gets()
    {
        var vm = await Consent("1.1.0", WithHook, "1.0.0", OneCommand);

        Assert.True(vm.DeclaresRequestHooks);
        Assert.True(vm.GainsRequestHooks);
        Assert.Contains(PluginConsentViewModel.HooksWarning, vm.HooksMessage);
        Assert.StartsWith("New in this version", vm.HooksMessage);
        Assert.Contains(vm.NewContributions, c => c.Contains("Sign requests", StringComparison.Ordinal));
        Assert.Contains("Sign requests", vm.NewWarning);
    }

    [Fact]
    public async Task Hooks_it_already_had_keep_the_warning_but_are_not_called_new()
    {
        var vm = await Consent("1.1.0", WithHook, "1.0.0", WithHook);

        Assert.True(vm.DeclaresRequestHooks);
        Assert.False(vm.GainsRequestHooks);
        Assert.Equal(PluginConsentViewModel.HooksWarning, vm.HooksMessage);
        Assert.Null(vm.NewWarning);
    }

    /// <summary>The same decision, for access to the workspace.</summary>
    [Fact]
    public Task An_update_that_asks_for_more_access_says_so_in_red() => Sta.Run(async () =>
    {
        async Task<PluginInspection> With(string version, string permissions) =>
            await PluginPackage.InspectAsync(PluginTestKit.StubPackage(_kit.Folder, PluginTestKit.Manifest(id: Id, version: version, apiVersion: "1.1", permissions: permissions)));
        var before = new PluginEntry { Id = Id, State = PluginState.Enabled, Version = "1.0.0", Directory = "somewhere", Manifest = (await With("1.0.0", """["requests"]""")).Manifest };

        Assert.Null(new PluginConsentViewModel(await With("1.1.0", "[]"), before).AccessWarning);
        var same = new PluginConsentViewModel(await With("1.1.0", """["requests"]"""), before);
        Assert.StartsWith("Can list and send", same.AccessWarning);
        var gains = new PluginConsentViewModel(await With("1.1.0", """["requests", "variables"]"""), before);
        Assert.StartsWith("New in this version", gains.AccessWarning);
        Assert.Contains("secrets included", Assert.Single(gains.NewContributions));

        var dialog = new PluginConsentDialog { DataContext = gains };
        dialog.Show();
        await PluginShellKit.Settle(3);
        Assert.Contains(dialog.GetVisualDescendants().OfType<FAInfoBar>(), b => b.IsEffectivelyVisible && b.Severity == FAInfoBarSeverity.Error && b.Message == gains.AccessWarning);
        dialog.Close();
    });

    [Fact]
    public async Task A_second_hook_counts_as_new_and_so_does_any_new_contribution()
    {
        var second = await Consent("1.1.0", """{ "requestHooks": [{ "id": "sign", "title": "Sign" }, { "id": "read", "title": "Read everything" }] }""", "1.0.0", """{ "requestHooks": [{ "id": "sign", "title": "Sign" }] }""");
        Assert.True(second.GainsRequestHooks);
        Assert.Contains("Read everything", second.NewWarning);

        var runs = await Consent("1.1.0", """{ "requestHooks": [{ "id": "h", "title": "H", "unattended": true }] }""", "1.0.0", """{ "requestHooks": [{ "id": "h", "title": "H" }] }""");
        Assert.Contains("collection runs and monitors", Assert.Single(runs.NewContributions)); // the same hook, reaching further
        Assert.Equal(PluginConsentViewModel.UnattendedHooksTitle, runs.HooksHeading);
        Assert.EndsWith(PluginConsentViewModel.UnattendedHooksScope, runs.HooksMessage);

        var pane = await Consent("1.1.0", WithPane, "1.0.0", OneCommand);
        Assert.False(pane.GainsRequestHooks);
        Assert.Contains("Hello pane", pane.NewWarning);
        Assert.Contains("1.0.0", pane.NewWarning);
    }

    /// <summary>The list a warning is based on can't be unreadable and read as nothing new.</summary>
    [Fact]
    public async Task With_the_installed_manifest_unreadable_everything_counts_as_new()
    {
        var vm = new PluginConsentViewModel(await Package("1.1.0", WithHook), new() { Id = Id, State = PluginState.Invalid, Version = "1.0.0", Directory = "somewhere", Manifest = null });

        Assert.True(vm.GainsRequestHooks);
        Assert.Equal(2, vm.NewContributions.Count);
    }

    [Fact]
    public async Task An_older_version_says_so_and_can_still_go_ahead()
    {
        var vm = await Consent("1.0.0", OneCommand, "1.1.0", OneCommand);

        Assert.Equal("Downgrade Test plugin from 1.1.0 to 1.0.0", vm.Heading);
        Assert.Equal("Downgrade", vm.ActionText);
        Assert.True(vm.IsDowngrade);
        Assert.Contains("older", vm.DowngradeWarning);
        Assert.True(vm.CanInstall);

        // Going back can gain things too.
        var gains = await Consent("1.0.0", WithHook, "1.1.0", OneCommand);
        Assert.True(gains.GainsRequestHooks);
    }

    [Fact]
    public async Task The_same_version_says_it_is_already_installed_and_blocks()
    {
        var vm = await Consent("1.0.0", OneCommand, "1.0.0", OneCommand);

        Assert.Contains("Test plugin 1.0.0 is already installed", vm.Refusal);
        Assert.False(vm.CanInstall);
        Assert.Equal("Install", vm.ActionText);
        Assert.Null(vm.Update);
    }

    [Fact]
    public async Task A_waiting_update_is_named_and_a_pending_uninstall_blocks()
    {
        var waiting = new PluginConsentViewModel(await Package("1.1.0", OneCommand), await Installed("1.0.0", OneCommand, pending: "1.1.0", PluginState.PendingInstall));
        Assert.Contains("already waiting", waiting.Refusal);
        Assert.False(waiting.CanInstall);

        var replaces = new PluginConsentViewModel(await Package("1.2.0", OneCommand), await Installed("1.0.0", OneCommand, pending: "1.1.0", PluginState.PendingInstall));
        Assert.Equal("Update Test plugin from 1.0.0 to 1.2.0", replaces.Heading);
        Assert.Contains("waiting update to 1.1.0", replaces.Update);
        Assert.True(replaces.CanInstall);

        var leaving = new PluginConsentViewModel(await Package("1.1.0", OneCommand), await Installed("1.0.0", OneCommand, state: PluginState.PendingUninstall));
        Assert.Contains("being uninstalled", leaving.Refusal);
        Assert.False(leaving.CanInstall);
    }

    [Fact]
    public Task The_dialog_shows_the_update_heading_button_and_callouts() => Sta.Run(async () =>
    {
        var dialog = new PluginConsentDialog { DataContext = await Consent("1.1.0", WithHook, "1.0.0", OneCommand) };
        dialog.Show();
        await PluginShellKit.Settle(3);

        Assert.Contains("Update Test plugin from 1.0.0 to 1.1.0", PluginShellKit.Texts(dialog));
        Assert.Equal("Update plugin", dialog.Title);
        Assert.True(dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Update")).IsEffectivelyEnabled);
        var bars = dialog.GetVisualDescendants().OfType<FAInfoBar>().Where(b => b.IsEffectivelyVisible).ToList();
        Assert.Contains(bars, b => b.Title == PluginConsentViewModel.HooksTitle && b.Severity == FAInfoBarSeverity.Error && b.Message!.Contains("New in this version", StringComparison.Ordinal));
        Assert.Contains(bars, b => b.Title == PluginConsentViewModel.NewTitle && b.Message!.Contains("Sign requests", StringComparison.Ordinal));
        dialog.Close();

        dialog = new PluginConsentDialog { DataContext = await Consent("1.0.0", OneCommand, "1.0.0", OneCommand) };
        dialog.Show();
        await PluginShellKit.Settle(3);
        Assert.Contains(dialog.GetVisualDescendants().OfType<FAInfoBar>(), b => b.Title == PluginConsentViewModel.RefusalTitle && b.IsEffectivelyVisible);
        Assert.False(dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Install")).IsEffectivelyEnabled);
        dialog.Close();
    });

    /// <summary>The whole flow on a real catalog: compared with what is on disk, pending until the restart, then in place.</summary>
    [Fact]
    public Task The_flow_compares_with_the_catalog_and_applies_at_the_next_start() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        var catalog = new PluginCatalog(_kit.Root);
        Assert.True((await catalog.InstallAsync(PluginTestKit.StubPackage(_kit.Folder, PluginTestKit.Manifest(id: id, contributions: OneCommand)))).IsValid);
        await _kit.StartAsync();
        var vm = new ExtensionsViewModel();
        await vm.RefreshAsync();

        PluginConsentViewModel? asked = null;
        Ui.ShowDialogOverride = window =>
        {
            asked = (PluginConsentViewModel)window.DataContext!;
            return Task.FromResult<bool?>(true);
        };
        await vm.InstallFileAsync(PluginTestKit.StubPackage(_kit.Folder, PluginTestKit.Manifest(id: id, version: "1.1.0", contributions: WithHook)));

        Assert.NotNull(asked);
        Assert.True(asked.GainsRequestHooks);
        var row = vm.Plugins.Single(p => p.Id == id);
        Assert.Equal("Updates at restart", row.StateText);
        Assert.Equal("1.0.0 → 1.1.0", row.VersionText);
        Assert.Contains("then 1.1.0 replaces it", row.RestartNote);
        Assert.True(vm.RestartRequired);

        await _kit.StartAsync(); // the next run
        vm = new ExtensionsViewModel();
        await vm.RefreshAsync();
        Assert.Equal("1.1.0", vm.Plugins.Single(p => p.Id == id).Version);
    });
}
