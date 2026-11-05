using Avalonia.Controls;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using PostFree.Core.Ssh;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>Running plugin commands in the status bar, from real plugins in their own load contexts.</summary>
[Collection(nameof(SmokeTests))] // the shell's statics
public sealed class PluginRunsTests : IDisposable
{
    const string Runs = """
        {
          "commands": [
            { "id": "quick", "title": "Tools/Runs/Quick" },
            { "id": "wait", "title": "Tools/Runs/Long job" },
            { "id": "ignore", "title": "Tools/Runs/Stubborn job" }
          ],
          "hostActions": [{ "id": "wait-host", "title": "Deploy" }]
        }
        """;

    readonly PluginShellKit _kit = new();

    public void Dispose() => _kit.Dispose();

    /// <summary>The run shows quickly in tests, so they don't wait for the delay meant for people.</summary>
    async Task<(PluginService Service, MainViewModel Main, MainWindow Window)> Start(string entryType = "RunsPlugin")
    {
        PluginRunsViewModel.ShowAfter = TimeSpan.FromMilliseconds(1);
        var service = await _kit.InstallAndStartAsync(PluginShellKit.NewId(), entryType, Runs);
        var (main, window) = await PluginShellKit.OpenWindowAsync();
        return (service, main, window);
    }

    static void Run(MainViewModel main, string path) => main.Find(path).Command!.Execute(null);

    static Task Showing(MainViewModel main, int count) => PluginShellKit.Until(() => main.RunningPlugins?.Items.Count == count, $"{count} running");

    static Task Idle(MainViewModel main) => PluginShellKit.Until(() => main.RunningPlugins is null, "nothing running");

    [Fact]
    public Task Idle_there_is_nothing_in_the_status_bar() => Sta.Run(async () =>
    {
        var (_, main, window) = await Start();
        await PluginShellKit.Settle(3);

        Assert.Null(main.RunningPlugins);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<FAProgressRing>(), r => r.FindAncestorOfType<Views.ShellStatusBar>() is not null);
        window.Close();
    });

    [Fact]
    public Task With_no_plugins_the_shell_has_nothing_to_track() => Sta.Run(async () =>
    {
        await _kit.StartAsync();
        var (main, window) = await PluginShellKit.OpenWindowAsync();

        Assert.Null(main.RunningPlugins);
        window.Close();
    });

    [Fact]
    public Task A_quick_command_never_shows() => Sta.Run(async () =>
    {
        PluginRunsViewModel.ShowAfter = TimeSpan.FromMinutes(1);
        var service = await _kit.InstallAndStartAsync(PluginShellKit.NewId(), "RunsPlugin", Runs);
        var (main, window) = await PluginShellKit.OpenWindowAsync();
        var seen = false;
        main.PropertyChanged += (_, e) => seen |= e.PropertyName == nameof(main.RunningPlugins);

        await service.RunCommandAsync(service.Active.Single().Id, "quick");
        await PluginShellKit.Settle(3);

        Assert.False(seen);
        Assert.Null(main.RunningPlugins);
        window.Close();
    });

    [Fact]
    public Task A_late_show_of_a_finished_command_leaves_nothing_behind() => Sta.Run(async () =>
    {
        var (service, main, window) = await Start();

        for (var i = 0; i < 20; i++) await service.RunCommandAsync(service.Active.Single().Id, "quick");
        await PluginShellKit.Settle(5);

        Assert.Null(main.RunningPlugins);
        Assert.Empty(service.Runs.Items);
        window.Close();
    });

    [Fact]
    public Task A_running_command_names_plugin_and_command_and_cancel_reaches_the_plugin() => Sta.Run(async () =>
    {
        var (_, main, window) = await Start();

        Run(main, "Tools/Runs/Long job");
        await Showing(main, 1);
        await PluginShellKit.Settle(3);

        Assert.Equal("Test plugin: Long job", main.RunningPlugins!.Summary);
        Assert.Contains("Test plugin: Long job", PluginShellKit.Texts(window));
        var cancel = window.GetVisualDescendants().OfType<Button>().Single(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Cancel Test plugin: Long job");
        Assert.True(cancel.IsEffectivelyVisible);

        cancel.Command!.Execute(null);
        await Idle(main);
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n.Message == "token cancelled"), "the plugin to see its token cancelled");

        // Cancelling is no failure, so no message about it.
        Assert.DoesNotContain(_kit.Notices, n => n.Kind == UiNotice.Error);
        window.Close();
    });

    [Fact]
    public Task A_plugin_that_ignores_cancellation_no_longer_holds_anything() => Sta.Run(async () =>
    {
        var (_, main, window) = await Start();

        Run(main, "Tools/Runs/Stubborn job");
        await Showing(main, 1);

        main.RunningPlugins!.Only!.CancelCommand.Execute(null);
        await Idle(main);

        Assert.DoesNotContain(_kit.Notices, n => n.Kind == UiNotice.Error);
        window.Close();
    });

    [Fact]
    public Task A_long_command_has_no_time_limit_by_default() =>
        Sta.Run(() =>
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, PluginService.HandlerBudget);
            return Task.CompletedTask;
        });

    [Fact]
    public Task Several_run_at_once_and_each_cancels_alone() => Sta.Run(async () =>
    {
        var (_, main, window) = await Start();

        Run(main, "Tools/Runs/Long job");
        Run(main, "Tools/Runs/Long job");
        Run(main, "Tools/Runs/Stubborn job");
        await Showing(main, 3);
        await PluginShellKit.Settle(3);

        var runs = main.RunningPlugins!;
        Assert.Equal("3 plugin commands running", runs.Summary);
        Assert.Null(runs.Only);
        Assert.Contains("3 plugin commands running", PluginShellKit.Texts(window));
        Assert.Equal(2, runs.Items.Count(r => r.Title == "Test plugin: Long job"));

        runs.Items.First(r => r.Title == "Test plugin: Stubborn job").CancelCommand.Execute(null);
        await Showing(main, 2);
        Assert.Equal("2 plugin commands running", runs.Summary);

        runs.Items[0].CancelCommand.Execute(null);
        await Showing(main, 1);
        Assert.Equal("Test plugin: Long job", runs.Summary);
        Assert.NotNull(runs.Only);

        runs.Only.CancelCommand.Execute(null);
        await Idle(main);
        window.Close();
    });

    /// <summary>The list can be open when its last run ends, and the button it hangs on goes with it.</summary>
    [Fact]
    public Task The_open_list_cancels_and_closes_with_its_last_run() => Sta.Run(async () =>
    {
        var (_, main, window) = await Start();
        Run(main, "Tools/Runs/Long job");
        Run(main, "Tools/Runs/Stubborn job");
        await Showing(main, 2);
        await PluginShellKit.Settle(3);

        var button = window.GetVisualDescendants().OfType<Button>().Single(b => Avalonia.Automation.AutomationProperties.GetName(b) == "2 plugin commands running");
        var flyout = (Flyout)button.Flyout!;
        flyout.ShowAt(button);
        await PluginShellKit.Settle(3);
        Assert.True(flyout.IsOpen);
        var content = (ItemsControl)flyout.Content!;
        var cancels = content.GetVisualDescendants().OfType<Button>().ToList();
        Assert.Equal(2, cancels.Count);
        Assert.Equal("Cancel Test plugin: Long job", Avalonia.Automation.AutomationProperties.GetName(cancels[0]));

        cancels[0].Command!.Execute(null);
        await Showing(main, 1);
        await PluginShellKit.Settle(3);
        Assert.True(flyout.IsOpen);

        content.GetVisualDescendants().OfType<Button>().Single().Command!.Execute(null);
        await Idle(main);
        await PluginShellKit.Settle(3);
        Assert.False(flyout.IsOpen);
        window.Close();
    });

    [Fact]
    public Task The_rest_of_the_app_carries_on_while_one_runs() => Sta.Run(async () =>
    {
        var (service, main, window) = await Start();

        Run(main, "Tools/Runs/Long job");
        await Showing(main, 1);

        // Another command of the same plugin runs and ends, and the main window has no dialog over it.
        await service.RunCommandAsync(service.Active.Single().Id, "quick");
        Assert.DoesNotContain(window.GetVisualDescendants(), v => v is FAContentDialog);
        Assert.True(window.IsEnabled);

        main.RunningPlugins!.Only!.CancelCommand.Execute(null);
        await Idle(main);
        window.Close();
    });

    [Fact]
    public Task A_host_action_shows_too_with_the_host_named() => Sta.Run(async () =>
    {
        var (service, main, window) = await Start();

        var work = service.RunHostActionAsync(service.Active.Single().Id, "wait-host", new HostModel { Name = "web-1", Address = "10.0.0.1" });
        await Showing(main, 1);

        Assert.Equal("Test plugin: Deploy on web-1", main.RunningPlugins!.Summary);
        main.RunningPlugins.Only!.CancelCommand.Execute(null);
        await work;
        await Idle(main);
        window.Close();
    });

    /// <summary>A plugin whose activation hangs: Cancel ends the wait for that too, and the activation is left to its budget.</summary>
    [Fact]
    public Task Cancel_works_while_the_plugin_is_activating() => Sta.Run(async () =>
    {
        var (_, main, window) = await Start("HangingPlugin");

        Run(main, "Tools/Runs/Long job");
        await Showing(main, 1);
        main.RunningPlugins!.Only!.CancelCommand.Execute(null);
        await Idle(main);

        Assert.DoesNotContain(_kit.Notices, n => n.Kind == UiNotice.Error);
        window.Close();
    });

    [Fact]
    public Task A_failing_command_leaves_the_list_and_reports_as_before() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        PluginRunsViewModel.ShowAfter = TimeSpan.FromMilliseconds(1);
        var service = await _kit.InstallAndStartAsync(id);
        var (main, window) = await PluginShellKit.OpenWindowAsync();

        Run(main, "Tools/Kit/Boom");
        await PluginShellKit.Until(() => _kit.Notices.Any(n => n.Message.Contains("command failed", StringComparison.Ordinal)), "the failure message");
        await PluginShellKit.Settle(3);

        Assert.Null(main.RunningPlugins);
        Assert.Empty(service.Runs.Items);
        window.Close();
    });
}
