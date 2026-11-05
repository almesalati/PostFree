using System.IO.Compression;
using Avalonia.Controls;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Plugins;
using PostFree.Core.Tests;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>The consent dialog: what it says about any plugin, about hooks, and about a package it must refuse. Inspection reads stub packages: no plugin code is involved.</summary>
[Collection(nameof(SmokeTests))] // the dialog resolves shell resources on the shared dispatcher
public sealed class PluginConsentTests : IDisposable
{
    const string Hooks = """{ "requestHooks": [{ "id": "sign", "title": "Sign requests" }] }""";

    readonly PluginTestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    static Task<PluginInspection> Inspect(string path) => PluginPackage.InspectAsync(path);

    async Task<PluginConsentViewModel> Consent(string manifest) => new(await Inspect(PluginTestKit.StubPackage(_folder.Path, manifest)));

    [Fact]
    public async Task Every_plugin_gets_the_full_trust_warning_and_an_unverified_publisher()
    {
        var vm = await Consent(PluginTestKit.Manifest(contributions: PluginShellKit.Full));

        Assert.True(vm.CanInstall);
        Assert.Contains("full permissions", PluginConsentViewModel.TrustWarning);
        Assert.Contains("not a sandbox", PluginConsentViewModel.TrustTitle);
        Assert.Equal("Test plugin", vm.Name);
        Assert.Equal("1.0.0", vm.Version);
        Assert.Contains("Example", vm.Publisher);
        Assert.Contains("unverified", vm.Publisher);
        Assert.False(vm.DeclaresRequestHooks);
        Assert.Contains(vm.Warnings, w => w.Contains("not signed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Every_contribution_is_said_in_plain_words()
    {
        var vm = await Consent(PluginTestKit.Manifest(contributions: PluginTestKit.AllContributions));

        Assert.Contains("Adds the command \"Tools/Test/Say hello\" with the shortcut Ctrl+Alt+H", vm.Contributions);
        Assert.Contains("Adds the sidebar pane \"Test pane\"", vm.Contributions);
        Assert.Contains("Can open the tab \"Test document\"", vm.Contributions);
        Assert.Contains("Adds the Preferences page \"Test\"", vm.Contributions);
        Assert.Contains(vm.Contributions, c => c.StartsWith("Adds the Remote hosts action \"Test action\"", StringComparison.Ordinal));
        Assert.Contains("Runs on the HTTP and GraphQL requests you send from a tab: \"Test hook\"", vm.Contributions);
        Assert.Contains("Imports .lines files: \"Test importer\"", vm.Contributions);
        Assert.Contains("Adds the status bar item \"Test status\"", vm.Contributions);
        Assert.Contains(vm.Contributions, c => c.StartsWith("Adds \"Test entry\" to a request's right-click menu", StringComparison.Ordinal) && c.Contains("not its headers, body or secrets", StringComparison.Ordinal));
        Assert.Contains(vm.Contributions, c => c.StartsWith("Adds the response view \"Test viewer\" for application/x-foo, image/*", StringComparison.Ordinal) && c.Contains("headers and body", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Request_hooks_get_the_extra_warning_about_secrets()
    {
        var vm = await Consent(PluginTestKit.Manifest(contributions: Hooks));

        Assert.True(vm.DeclaresRequestHooks);
        Assert.Contains("every request", PluginConsentViewModel.HooksTitle);
        Assert.Contains("secrets", PluginConsentViewModel.HooksWarning);
    }

    [Fact]
    public async Task The_hooks_warning_says_where_hooks_do_not_run()
    {
        Assert.Contains(PluginConsentViewModel.HooksScope, PluginConsentViewModel.HooksWarning);
        foreach (var where in (string[])["only when you send an HTTP or GraphQL request from its tab", "Collection runs", "monitors", "scripts", "OAuth2", "WebSocket", "gRPC", "SSE", "Socket.IO", "MQTT"])
            Assert.Contains(where, PluginConsentViewModel.HooksScope);

        // The Extensions window says the same on a plugin with hooks, and nothing on one without.
        var row = new PluginRowViewModel(new ExtensionsViewModel(), new PluginEntry { Id = "com.example.a", State = PluginState.Enabled, Manifest = (await Inspect(PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(contributions: Hooks)))).Manifest }, null, null, []);
        Assert.Equal(PluginConsentViewModel.HooksScope, row.HooksScope);
        var plain = new PluginRowViewModel(new ExtensionsViewModel(), new PluginEntry { Id = "com.example.b", State = PluginState.Enabled, Manifest = (await Inspect(PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest()))).Manifest }, null, null, []);
        Assert.Null(plain.HooksScope);
    }

    [Fact]
    public async Task Validation_errors_block_the_install()
    {
        var bad = await Consent(PluginTestKit.Manifest(id: "not a valid id"));
        Assert.False(bad.CanInstall);
        Assert.True(bad.HasErrors);
        Assert.Contains(bad.Errors, e => e.StartsWith("id:", StringComparison.Ordinal));

        var path = Path.Combine(_folder.Path, "broken.pfplugin");
        File.WriteAllText(path, "not a zip");
        var notZip = new PluginConsentViewModel(await Inspect(path));
        Assert.False(notZip.CanInstall);
        Assert.False(notZip.HasManifest);
        Assert.NotEmpty(notZip.Errors);

        var escaping = PluginTestKit.StubPackage(_folder.Path, PluginTestKit.Manifest(), zip => PluginTestKit.Text(zip, "../evil.dll", "x"));
        Assert.False(new PluginConsentViewModel(await Inspect(escaping)).CanInstall);
    }

    [Fact]
    public async Task Another_contract_version_warns_and_blocks()
    {
        var vm = await Consent(PluginTestKit.Manifest(apiVersion: "99.0"));

        Assert.False(vm.CanInstall);
        Assert.Contains("99.0", vm.ApiWarning);
    }


    [Fact]
    public Task The_dialog_shows_the_warnings_and_its_install_button_follows_can_install() => Sta.Run(async () =>
    {
        var dialog = new PluginConsentDialog { DataContext = await Consent(PluginTestKit.Manifest(contributions: Hooks)) };
        dialog.Show();
        await PluginShellKit.Settle(3);
        var bars = dialog.GetVisualDescendants().OfType<FAInfoBar>().Where(b => b.IsEffectivelyVisible).Select(b => b.Title).ToList();
        Assert.Contains(PluginConsentViewModel.TrustTitle, bars);
        Assert.Contains(PluginConsentViewModel.HooksTitle, bars);
        // A screen reader gets nothing from an info bar on its own, and these two are why the dialog exists.
        foreach (var bar in dialog.GetVisualDescendants().OfType<FAInfoBar>().Where(b => b.IsEffectivelyVisible))
        {
            Assert.Equal(bar.Title, Avalonia.Automation.AutomationProperties.GetName(bar));
            Assert.Equal(bar.Message, Avalonia.Automation.AutomationProperties.GetHelpText(bar));
        }
        Assert.True(dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Install")).IsEffectivelyEnabled);
        dialog.Close();

        dialog = new PluginConsentDialog { DataContext = await Consent(PluginTestKit.Manifest(id: "not a valid id")) };
        dialog.Show();
        await PluginShellKit.Settle(3);
        Assert.False(dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Install")).IsEffectivelyEnabled);
        Assert.Contains("This package cannot be installed", PluginShellKit.Texts(dialog));
        Assert.Contains(PluginShellKit.Texts(dialog), t => t.StartsWith("id:", StringComparison.Ordinal));
        dialog.Close();
    });
}
