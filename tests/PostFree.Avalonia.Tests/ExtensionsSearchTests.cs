using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Plugins;
using PostFree.Core.Tests;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Search and state filter in the Extensions window, against a real catalog. Stub packages: no plugin code runs.</summary>
[Collection(nameof(SmokeTests))] // the shell's statics
public sealed class ExtensionsSearchTests : IDisposable
{
    const string Enabled = "com.example.enabled", Disabled = "com.example.disabled", Problem = "com.example.problem";

    readonly PluginShellKit _kit = new();

    public void Dispose() => _kit.Dispose();

    string Stub(string id, string name, string publisher, string description) => PluginTestKit.StubPackage(_kit.Folder, PluginTestKit.Manifest(id: id)
        .Replace("\"Test plugin\"", $"\"{name}\"", StringComparison.Ordinal).Replace("\"Example\"", $"\"{publisher}\"", StringComparison.Ordinal).Replace("\"Used by the tests.\"", $"\"{description}\"", StringComparison.Ordinal));

    /// <summary>Alpha Signer (enabled), Beta Viewer (disabled) and Gamma Tools (has a problem).</summary>
    async Task<ExtensionsViewModel> Open()
    {
        var catalog = new PluginCatalog(_kit.Root);
        await catalog.InstallAsync(Stub(Enabled, "Alpha Signer", "Acme", "Signs requests with a key."));
        await catalog.InstallAsync(Stub(Disabled, "Beta Viewer", "Bright Labs", "Shows charts of responses."));
        await catalog.InstallAsync(Stub(Problem, "Gamma Tools", "Acme", "A box of tools."));
        await catalog.SetEnabledAsync(Disabled, false);
        var service = await _kit.StartAsync();
        service.AddShellProblem(Problem, "The shortcut was not bound.");
        var vm = new ExtensionsViewModel();
        await vm.RefreshAsync();
        return vm;
    }

    static string[] Names(ExtensionsViewModel vm) => [.. vm.Visible.Select(r => r.Name)];

    [Fact]
    public Task Everything_shows_by_name_until_filtered() => Sta.Run(async () =>
    {
        var vm = await Open();

        Assert.Equal(["Alpha Signer", "Beta Viewer", "Gamma Tools"], Names(vm));
        Assert.False(vm.NoMatches);
    });

    [Theory]
    [InlineData("beta", "Beta Viewer")] // name
    [InlineData("BVw", "Beta Viewer")] // fuzzy across the name's words
    [InlineData("bright", "Beta Viewer")] // publisher
    [InlineData("brlabs", "Beta Viewer")] // fuzzy in the publisher
    [InlineData("charts", "Beta Viewer")] // description
    [InlineData("box tools", "Gamma Tools")] // several words: all must match, from different fields
    public Task Search_matches_name_publisher_and_description(string query, string expected) => Sta.Run(async () =>
    {
        var vm = await Open();

        vm.Filter = query;

        Assert.Equal([expected], Names(vm));
        Assert.Equal(expected, vm.Selected?.Name);
    });

    /// <summary>Scattered letters over a long description would match nearly anything.</summary>
    [Fact]
    public Task A_description_has_to_contain_the_word() => Sta.Run(async () =>
    {
        var vm = await Open();

        vm.Filter = "sgnkey"; // scattered in "Signs requests with a key."

        Assert.Empty(Names(vm));
    });

    [Fact]
    public Task A_name_match_ranks_above_a_publisher_or_description_match() => Sta.Run(async () =>
    {
        var vm = await Open();

        vm.Filter = "a"; // in all three, as a word start only in Alpha's name and Acme's publisher

        Assert.Equal("Alpha Signer", Names(vm)[0]);
    });

    [Theory]
    [InlineData(PluginStateFilter.Enabled, new[] { "Alpha Signer", "Gamma Tools" })]
    [InlineData(PluginStateFilter.Disabled, new[] { "Beta Viewer" })]
    [InlineData(PluginStateFilter.Problems, new[] { "Gamma Tools" })]
    [InlineData(PluginStateFilter.All, new[] { "Alpha Signer", "Beta Viewer", "Gamma Tools" })]
    public Task The_state_filter_narrows_the_list(PluginStateFilter filter, string[] expected) => Sta.Run(async () =>
    {
        var vm = await Open();

        vm.StateFilter = filter;

        Assert.Equal(expected, Names(vm));
    });

    [Fact]
    public Task Search_and_filter_combine_and_a_failed_plugin_counts_as_a_problem() => Sta.Run(async () =>
    {
        var vm = await Open();

        vm.Filter = "acme";
        vm.StateFilter = PluginStateFilter.Problems;
        Assert.Equal(["Gamma Tools"], Names(vm));

        // Files gone from under it: it isn't enabled any more, whatever the state file says.
        File.Delete(Path.Combine(_kit.Root, Enabled, "1.0.0", "plugin.json"));
        vm.Filter = "";
        await vm.RefreshAsync();
        Assert.Contains(Enabled, vm.Visible.Select(r => r.Id));
    });

    [Fact]
    public Task The_selection_stays_when_it_still_matches_and_moves_when_it_does_not() => Sta.Run(async () =>
    {
        var vm = await Open();
        vm.Selected = vm.Plugins.Single(p => p.Id == Problem);

        vm.Filter = "acme";
        Assert.Equal(Problem, vm.Selected?.Id);

        vm.Filter = "alpha";
        Assert.Equal(Enabled, vm.Selected?.Id);

        vm.Filter = "nothing like this";
        Assert.Null(vm.Selected);
    });

    [Fact]
    public Task A_refresh_keeps_the_search() => Sta.Run(async () =>
    {
        var vm = await Open();
        vm.Filter = "beta";

        await vm.RefreshAsync();

        Assert.Equal(["Beta Viewer"], Names(vm));
        Assert.Equal(3, vm.Plugins.Count);
    });

    [Fact]
    public Task Nothing_matching_shows_a_clear_state_with_a_way_back() => Sta.Run(async () =>
    {
        var vm = await Open();
        var window = new ExtensionsWindow { DataContext = vm };
        window.Show();
        await PluginShellKit.Settle(3);
        Assert.Contains("Beta Viewer", PluginShellKit.Texts(window));
        Assert.DoesNotContain("No plugins match", PluginShellKit.Texts(window));

        vm.Filter = "zzzz";
        vm.StateFilter = PluginStateFilter.Disabled;
        await PluginShellKit.Settle(3);

        Assert.True(vm.NoMatches);
        Assert.False(vm.IsEmpty); // not the "nothing installed" state
        Assert.Contains("No plugins match", PluginShellKit.Texts(window));
        Assert.DoesNotContain("No plugins installed", PluginShellKit.Texts(window));
        var clear = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Clear search and filter") && b.IsEffectivelyVisible);

        clear.Command!.Execute(null);
        await PluginShellKit.Settle(3);

        Assert.Equal("", vm.Filter);
        Assert.Equal(PluginStateFilter.All, vm.StateFilter);
        Assert.Equal(3, vm.Visible.Count);
        Assert.NotNull(vm.Selected);
        Assert.DoesNotContain("No plugins match", PluginShellKit.Texts(window));
        window.Close();
    });

    [Fact]
    public Task The_window_binds_the_search_box_and_the_filter() => Sta.Run(async () =>
    {
        var vm = await Open();
        var window = new ExtensionsWindow { DataContext = vm };
        window.Show();
        await PluginShellKit.Settle(3);

        window.GetVisualDescendants().OfType<TextBox>().Single(b => b.PlaceholderText == "Search plugins").Text = "beta";
        await PluginShellKit.Settle(3);
        Assert.Equal(["Beta Viewer"], Names(vm));
        Assert.Single(window.GetVisualDescendants().OfType<ListBoxItem>());

        var filter = window.GetVisualDescendants().OfType<ComboBox>().Single(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Show plugins by state");
        filter.SelectedItem = PluginStateFilter.Problems;
        await PluginShellKit.Settle(3);
        Assert.Equal(PluginStateFilter.Problems, vm.StateFilter);
        Assert.Empty(vm.Visible);
        window.Close();
    });

    [Fact]
    public Task Installing_while_filtered_clears_the_filter_so_the_new_plugin_shows() => Sta.Run(async () =>
    {
        var vm = await Open();
        vm.Filter = "beta";
        vm.StateFilter = PluginStateFilter.Disabled;
        Ui.ShowDialogOverride = _ => Task.FromResult<bool?>(true);
        var added = PluginShellKit.NewId();
        try
        {
            await vm.InstallFileAsync(Stub(added, "Delta Things", "Acme", "New."));
        }
        finally { Ui.ShowDialogOverride = null; }

        Assert.Equal("", vm.Filter);
        Assert.Equal(added, vm.Selected?.Id);
        Assert.Contains(added, vm.Visible.Select(r => r.Id));
    });
}
