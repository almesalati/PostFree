using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Core.Plugins;
using PostFree.Core.Ssh;
using PostFree.Core.Storage;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>Plugin contributions in the real shell, from real packages in their own load contexts.</summary>
[Collection(nameof(SmokeTests))] // the shell's statics: AppSettings.Current, PluginService.Current, the shortcut and host action registries
public sealed class PluginShellTests : IDisposable
{
    readonly PluginShellKit _kit = new();

    public void Dispose() => _kit.Dispose();

    string NewWorkspace()
    {
        var root = Path.Combine(_kit.Folder, "ws-" + Guid.NewGuid().ToString("N"));
        WorkspaceStore.Create(root, "Plugin tests");
        return root;
    }

    string PaneTool(string id) => PluginService.ToolId(id, "pane");

    [Fact]
    public Task Contributions_appear_with_no_plugin_code_running() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var (main, window) = await PluginShellKit.OpenWindowAsync();

        Assert.Contains(main.Commands, c => c.Path == "Tools/Kit/Say");
        Assert.Contains(main.Commands, c => c.Path == "View/Panels/Kit pane");
        Assert.Contains(main.Commands, c => c.Path == "Tools/Test plugin/Kit document");
        Assert.Contains(HostActions.All, a => a.Title == "Kit greeting");
        Assert.Contains(AppShortcuts.All, s => s.DefaultKeys == "Ctrl+Alt+Shift+Y" && s.Area == "Test plugin");
        Assert.Contains(window.KeyBindings, b => Equals(b.Gesture, ShortcutKeys.Parse("Ctrl+Alt+Shift+Y")![0]));

        // In the command palette too, and in the menu bar's Tools menu.
        main.Palette.Open(PaletteMode.Commands);
        main.Palette.Query = "Kit";
        await PluginShellKit.Settle(5);
        Assert.Contains(main.Palette.Items, i => i.Payload is ShellCommand { Path: "Tools/Kit/Say" });
        main.Palette.IsOpen = false;
        // And the cheat sheet, whose window lists it under the plugin's name.
        var sheet = new ShellCheatSheetWindow();
        sheet.Show();
        await PluginShellKit.Settle(2);
        Assert.Contains(sheet.List.ItemsSource!.Cast<ShortcutGroup>(), g => g.Area == "Test plugin");
        sheet.Close();

        Assert.False(PluginShellKit.Loaded(id));
        Assert.DoesNotContain(_kit.Notices, n => n.Message == "activated");
        window.Close();
    });

    [Fact]
    public Task First_use_activates_once_and_the_command_runs() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var (main, window) = await PluginShellKit.OpenWindowAsync();

        var say = main.Find("Tools/Kit/Say");
        say.Command!.Execute(say.Parameter);
        say.Command.Execute(say.Parameter);
        await PluginShellKit.Until(() => _kit.Notices.Count(n => n.Message == "said") == 2, "both commands to run");

        Assert.Single(_kit.Notices, n => n.Message == "activated");
        Assert.True(PluginShellKit.Loaded(id));
        window.Close();
    });

    [Fact]
    public Task A_failing_or_hanging_command_shows_a_message_and_the_shell_carries_on() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        PluginService.HandlerBudget = TimeSpan.FromMilliseconds(100);
        var (main, window) = await PluginShellKit.OpenWindowAsync();

        main.Find("Tools/Kit/Boom").Command!.Execute(null);
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n is { Kind: UiNotice.Error } && n.Message.Contains("command failed", StringComparison.Ordinal)), "the failure message");
        main.Find("Tools/Kit/Hang").Command!.Execute(null);
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n is { Kind: UiNotice.Error } && n.Message.Contains("did not finish", StringComparison.Ordinal)), "the timeout message");

        Assert.True(window.IsVisible);
        window.Close();
    });

    [Fact]
    public Task A_plugin_that_fails_to_activate_is_reported_when_used() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id, "ThrowingPlugin", PluginTestKit_OneCommand);
        var (main, window) = await PluginShellKit.OpenWindowAsync();

        main.Find("Tools/Say").Command!.Execute(null);
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n.Message.Contains("activation exploded", StringComparison.Ordinal)), "the activation fault");
        Assert.True(window.IsVisible);
        window.Close();
    });

    const string PluginTestKit_OneCommand = """{ "commands": [{ "id": "say", "title": "Tools/Say" }] }""";

    [Fact]
    public Task A_shortcut_clashing_with_a_built_in_loses_and_is_reported() => Sta.Run(async () =>
    {
        const string contributions = """
            { "commands": [
              { "id": "say", "title": "Tools/Kit/Clash", "shortcut": "Ctrl+S" },
              { "id": "boom", "title": "Tools/Kit/Typing", "shortcut": "A" },
              { "id": "hang", "title": "Tools/Kit/Nonsense", "shortcut": "Ctrl+Nope" },
              { "id": "open", "title": "Tools/Kit/Fine", "shortcut": "Ctrl+Alt+Shift+Y" }
            ] }
            """;
        var id = PluginShellKit.NewId();
        var service = await _kit.InstallAndStartAsync(id, "ShellPlugin", contributions);
        var (main, window) = await PluginShellKit.OpenWindowAsync();

        Assert.Null(main.Find("Tools/Kit/Clash").Shortcut);
        Assert.Null(main.Find("Tools/Kit/Typing").Shortcut);
        Assert.Null(main.Find("Tools/Kit/Nonsense").Shortcut);
        Assert.NotNull(main.Find("Tools/Kit/Fine").Shortcut);
        Assert.Equal(AppShortcuts.Save, main.Find("File/Save").Shortcut);
        var problems = service.ShellProblems(id);
        Assert.Equal(3, problems.Count);
        Assert.Contains(problems, p => p.Contains("Ctrl+S", StringComparison.Ordinal) && p.Contains("Save", StringComparison.Ordinal));
        window.Close();
    });

    [Fact]
    public Task A_pane_shows_in_the_strip_and_activates_when_first_shown() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var (main, window) = await PluginShellKit.OpenWindowAsync();

        Assert.True(main.IsPanelVisible?.Invoke(PaneTool(id)));
        Assert.False(PluginShellKit.Loaded(id));
        await PluginShellKit.ShowPaneAsync(main, window, PaneTool(id), w => PluginShellKit.Texts(w).Contains("plugin pane content"));
        await PluginShellKit.Until(() => PluginShellKit.Texts(window).Contains("plugin pane content"), "the plugin's view");

        Assert.Single(_kit.Notices, n => n.Message == "activated");
        window.Close();
    });

    // One main window per Sta.Run: DockShell's templates go on the Application (see its NOTE), and each run has a fresh one.

    [Fact]
    public async Task Saved_layouts_drop_a_gone_plugin_pane_and_gain_a_newly_enabled_one()
    {
        var id = PluginShellKit.NewId();
        await Sta.Run(async () =>
        {
            await _kit.InstallAndStartAsync(id);
            var (main, window) = await PluginShellKit.OpenWindowAsync();
            Assert.True(main.IsPanelVisible?.Invoke(PaneTool(id)));
            await PluginShellKit.CloseAsync(window); // saves a layout that has the pane
        });

        // Disabled: the saved layout mentions a pane nothing can host.
        await Sta.Run(async () =>
        {
            await new PluginCatalog(_kit.Root).SetEnabledAsync(id, false);
            await _kit.StartAsync();
            var (main, window) = await PluginShellKit.OpenWindowAsync();
            var dock = window.GetVisualDescendants().OfType<DockShell>().Single();
            Assert.DoesNotContain(main.Commands, c => c.Path == "View/Panels/Kit pane");
            Assert.True(dock.IsPanelVisible(MainViewModel.SidebarPanel));
            Assert.Null(DockShell.Find(dock.DockRoot!, PaneTool(id)));
            Assert.DoesNotContain("Kit pane", ToolTitles(window));
            await PluginShellKit.CloseAsync(window);
        });

        // Enabled again: that layout has no such pane, and gets it back beside the sidebar. Showing in the strip activates nothing.
        await Sta.Run(async () =>
        {
            await new PluginCatalog(_kit.Root).SetEnabledAsync(id, true);
            await _kit.StartAsync();
            var (_, window) = await PluginShellKit.OpenWindowAsync();
            Assert.Contains("Kit pane", ToolTitles(window));
            Assert.DoesNotContain(_kit.Notices, n => n.Message == "activated");
            await PluginShellKit.CloseAsync(window);
        });
    }

    [Fact]
    public async Task A_floating_plugin_pane_whose_plugin_is_gone_leaves_no_empty_window()
    {
        var id = PluginShellKit.NewId();
        await Sta.Run(async () =>
        {
            await _kit.InstallAndStartAsync(id);
            var (_, window) = await PluginShellKit.OpenWindowAsync();
            var dock = window.GetVisualDescendants().OfType<DockShell>().Single();
            dock.DockFactory.FloatDockable(DockShell.Find(dock.DockRoot!, PaneTool(id))!);
            await PluginShellKit.Settle(4);
            Assert.Single(dock.DockRoot!.Windows!);
            await PluginShellKit.CloseAsync(window);
        });

        await Sta.Run(async () =>
        {
            await new PluginCatalog(_kit.Root).SetEnabledAsync(id, false);
            await _kit.StartAsync();
            var (_, window) = await PluginShellKit.OpenWindowAsync();
            var dock = window.GetVisualDescendants().OfType<DockShell>().Single();
            Assert.Null(DockShell.Find(dock.DockRoot!, PaneTool(id)));
            Assert.Empty(dock.DockRoot!.Windows ?? []);
            Assert.True(window.IsVisible);
            await PluginShellKit.CloseAsync(window);
        });
    }

    static IEnumerable<string?> ToolTitles(Window window) =>
        window.GetVisualDescendants().OfType<Control>().Select(c => Avalonia.Automation.AutomationProperties.GetName(c)).Where(n => n is not null);

    [Fact]
    public Task A_throwing_factory_shows_an_error_in_place_and_the_shell_survives() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id, "BadViewsPlugin", PluginShellKit.BadViews);
        var (main, window) = await PluginShellKit.OpenWindowAsync();

        await PluginShellKit.ShowPaneAsync(main, window, PaneTool(id), w => PluginShellKit.Texts(w).Contains("This view could not be shown"));
        await PluginShellKit.Until(() => window.GetVisualDescendants().OfType<SelectableTextBlock>().Any(t => t.Text?.Contains("factory exploded", StringComparison.Ordinal) == true), "the error in place of the pane");

        main.TogglePanelCommand.Execute(MainViewModel.SidebarPanel);
        await PluginShellKit.Settle(3);
        Assert.True(window.IsVisible);
        window.Close();
    });

    [Fact]
    public Task A_result_that_is_not_a_control_or_is_a_window_shows_an_error() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id, "BadViewsPlugin", PluginShellKit.BadViews);
        var (main, window) = await PluginShellKit.OpenWindowAsync(NewWorkspace());

        main.Workspace!.OpenPluginDocument(id, "doc", "Bad document", null, null);
        await PluginShellKit.Until(() => window.GetVisualDescendants().OfType<SelectableTextBlock>().Any(t => t.Text?.Contains("not an Avalonia control", StringComparison.Ordinal) == true), "the error for a plain object");

        var preferences = new PreferencesWindow { DataContext = main.Preferences };
        preferences.Show();
        await PluginShellKit.Settle(2);
        var entry = preferences.Nav.MenuItems.OfType<FluentAvalonia.UI.Controls.FANavigationViewItem>().Single(i => Equals(i.Content, "Test plugin"));
        preferences.Nav.SelectedItem = entry;
        await PluginShellKit.Until(() => preferences.GetVisualDescendants().OfType<SelectableTextBlock>().Any(t => t.Text?.Contains("cannot be hosted", StringComparison.Ordinal) == true), "the error for a window");
        preferences.Close();
        Assert.True(window.IsVisible);
        window.Close();
    });

    [Fact]
    public Task An_exception_from_plugin_code_on_the_ui_thread_becomes_a_message() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id, "BadViewsPlugin", PluginShellKit.BadViews);
        var (main, window) = await PluginShellKit.OpenWindowAsync(NewWorkspace());

        main.Workspace!.OpenPluginDocument(id, "late", "Late failure", null, null);
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n is { Kind: UiNotice.Error } && n.Message.Contains("handler exploded", StringComparison.Ordinal)), "the guard's message");
        Assert.True(window.IsVisible);
        window.Close();
    });

    [Fact]
    public Task A_document_opens_from_a_command_and_again_selects_the_same_tab() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var (main, window) = await PluginShellKit.OpenWindowAsync(NewWorkspace());

        main.Find("Tools/Kit/Open").Command!.Execute(null);
        await PluginShellKit.Until(() => PluginShellKit.Texts(window).Contains("document: from a command"), "the document's view");
        main.Find("Tools/Kit/Open").Command!.Execute(null);
        await PluginShellKit.Settle(5);

        Assert.Single(main.Workspace!.Tabs.OfType<PluginDocumentTabViewModel>());
        Assert.Contains(main.Workspace.Tabs, t => t.Title == "Kit document");
        window.Close();
    });

    [Fact]
    public Task A_tab_rebuilt_by_the_shell_keeps_the_plugins_view_and_builds_it_once() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var (main, window) = await PluginShellKit.OpenWindowAsync(NewWorkspace());
        var tab = main.Workspace!.OpenPluginDocument(id, "doc", "Kit document", null, "x");
        await PluginShellKit.Until(() => tab.View is not null, "the plugin's view");
        var view = tab.View;

        // What the shell does with a tab evicted from its built window and shown again: a new host for the same tab.
        var rebuilt = new PluginViewHost(tab);
        var other = new Window { Content = rebuilt };
        other.Show();
        await PluginShellKit.Until(() => ReferenceEquals(rebuilt.Content, view), "the same view in the new host");
        other.Close();
        window.Close();
    });

    [Fact]
    public Task A_document_with_no_workspace_open_is_refused_with_a_message() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var (main, window) = await PluginShellKit.OpenWindowAsync();

        main.Find("Tools/Kit/Open").Command!.Execute(null);
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n.Message.Contains("No workspace is open", StringComparison.Ordinal)), "the refusal");
        Assert.True(window.IsVisible);
        window.Close();
    });

    [Fact]
    public async Task A_restored_tab_activates_only_when_shown_and_explains_itself_if_the_plugin_is_gone()
    {
        var id = PluginShellKit.NewId();
        var workspace = NewWorkspace();
        await Sta.Run(async () =>
        {
            await _kit.InstallAndStartAsync(id);
            var (main, window) = await PluginShellKit.OpenWindowAsync(workspace);
            main.Workspace!.OpenPluginDocument(id, "doc", "Kit document", null, "kept argument");
            main.Workspace.OpenHome();
            await PluginShellKit.Settle(3);
            await PluginShellKit.CloseAsync(window);
        });

        // Plugin still here: the tab comes back behind the home tab, and nothing of the plugin runs while it isn't shown. Shown, it works.
        _kit.Notices.Clear();
        await Sta.Run(async () =>
        {
            await _kit.StartAsync();
            var (main, window) = await PluginShellKit.OpenWindowAsync(workspace);
            var restored = Assert.Single(main.Workspace!.Tabs.OfType<PluginDocumentTabViewModel>());
            Assert.Equal("kept argument", restored.Argument);
            Assert.NotSame(restored, main.Workspace.SelectedTab);
            await PluginShellKit.Settle(10); // pre-building hidden tabs would have activated it by now
            Assert.DoesNotContain(_kit.Notices, n => n.Message == "activated");

            main.Workspace.SelectedTab = restored;
            await PluginShellKit.Until(() => PluginShellKit.Texts(window).Contains("document: kept argument"), "the plugin's view");
            main.Workspace.SelectedTab = main.Workspace.Tabs.First(t => t != restored); // it is behind the home tab again in the next session
            await PluginShellKit.Settle(2);
            await PluginShellKit.CloseAsync(window);
        });

        // Disabled: the tab stays, says why, and keeps its place in the session for when the plugin returns.
        await Sta.Run(async () =>
        {
            await new PluginCatalog(_kit.Root).SetEnabledAsync(id, false);
            await _kit.StartAsync();
            var (main, window) = await PluginShellKit.OpenWindowAsync(workspace);
            var restored = Assert.Single(main.Workspace!.Tabs.OfType<PluginDocumentTabViewModel>());
            main.Workspace.SelectedTab = restored;
            await PluginShellKit.Until(() => PluginShellKit.Texts(window).Contains("Test plugin is not active"), "the explanation");
            Assert.Contains(main.Workspace.CaptureSession().Tabs, t => t.Kind == "plugin" && t.Draft == "kept argument" && t.Plugin!.PluginId == id);
            await PluginShellKit.CloseAsync(window);
        });
    }

    [Fact]
    public Task Each_plugin_with_options_pages_gets_one_preferences_entry_built_on_first_selection() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var (main, window) = await PluginShellKit.OpenWindowAsync();

        var preferences = new PreferencesWindow { DataContext = main.Preferences };
        preferences.Show();
        await PluginShellKit.Settle(2);
        var entry = preferences.Nav.MenuItems.OfType<FluentAvalonia.UI.Controls.FANavigationViewItem>().Single(i => Equals(i.Content, "Test plugin"));
        Assert.False(PluginShellKit.Loaded(id));

        preferences.Nav.SelectedItem = entry;
        await PluginShellKit.Until(() => PluginShellKit.Texts(preferences).Contains("plugin options content"), "the plugin's page");
        Assert.Contains("Kit options", PluginShellKit.Texts(preferences));
        preferences.Close();
        window.Close();
    });

    [Fact]
    public Task A_host_action_runs_with_public_details_only_and_is_not_the_double_click() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var workspace = NewWorkspace();
        var (main, window) = await PluginShellKit.OpenWindowAsync(workspace);
        var host = new HostModel { Name = "web1", Address = "10.255.0.1", Port = 2222, User = "deploy", Environment = "prod", Labels = ["edge"], Auth = SshAuthKind.PrivateKey, KeyPath = "C:/secret/key" };

        var action = HostActions.For(host).Single(a => a.Title == "Kit greeting");
        await main.Workspace!.Hosts.RunActionAsync(action, host);
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n.Message.StartsWith("host ", StringComparison.Ordinal)), "the action's notice");

        Assert.Contains(_kit.Notices, n => n.Message == "host web1 10.255.0.1:2222 deploy prod edge");
        var dto = typeof(PostFree.Plugins.PluginHostInfo).GetProperties().Select(p => p.Name);
        Assert.DoesNotContain(dto, name => name.Contains("Key", StringComparison.OrdinalIgnoreCase) || name.Contains("Password", StringComparison.OrdinalIgnoreCase) || name.Contains("Auth", StringComparison.OrdinalIgnoreCase));
        window.Close();
    });

    [Fact]
    public Task Log_lines_reach_the_workspace_console_labelled_with_the_plugin() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var (main, window) = await PluginShellKit.OpenWindowAsync(NewWorkspace());

        main.Find("Tools/Kit/Say").Command!.Execute(null);
        await PluginShellKit.Until(() => main.Workspace!.Console.Visible.Any(e => e is { Source: "Test plugin", Text: "logged while activating" }), "the log line");
        window.Close();
    });

    [Fact]
    public Task Startup_problems_are_reported_without_blocking() => Sta.Run(async () =>
    {
        // A crash marker from a process that is gone, as the crash guard finds it at the next start.
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var state = Path.Combine(_kit.Root, "state.json");
        var json = await File.ReadAllTextAsync(state);
        await File.WriteAllTextAsync(state, json.Replace("\"enabled\": true", "\"enabled\": true, \"activatingPid\": 999999, \"activatingProcessStartTicks\": 1", StringComparison.Ordinal));

        var service = await _kit.StartAsync();
        Assert.Contains(id, service.Startup.CrashedPlugins);
        var (main, window) = await PluginShellKit.OpenWindowAsync();
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n is { Kind: UiNotice.Error } && n.Message.Contains("disabled", StringComparison.Ordinal)), "the crash notice");

        Assert.DoesNotContain(main.Commands, c => c.Path == "Tools/Kit/Say");
        Assert.True(window.IsVisible);
        window.Close();
    });
}
