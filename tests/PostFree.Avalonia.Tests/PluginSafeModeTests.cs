using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>--no-plugins: plugins are listed and manageable, nothing of them shows in the shell, and none can activate.</summary>
[Collection(nameof(SmokeTests))] // the shell's statics
public sealed class PluginSafeModeTests : IDisposable
{
    readonly PluginShellKit _kit = new();

    public void Dispose() => _kit.Dispose();

    [Fact]
    public Task Safe_mode_contributes_nothing_activates_nothing_and_lists_everything() => Sta.Run(async () =>
    {
        var id = PluginShellKit.NewId();
        await _kit.InstallAndStartAsync(id);
        var service = await _kit.StartAsync(safeMode: true);

        var (main, window) = await PluginShellKit.OpenWindowAsync();

        Assert.DoesNotContain(main.Commands, c => c.Path.Contains("Kit", StringComparison.Ordinal));
        Assert.DoesNotContain(HostActions.All, a => a.Title == "Kit greeting");
        Assert.False(main.IsPanelVisible?.Invoke(PluginService.ToolId(id, "nothing")) == false);
        Assert.Contains(_kit.Notices, n => n.Title == "Plugins are off");

        var activation = await service.Runtime.ActivateAsync(id);
        Assert.False(activation.Succeeded);
        Assert.False(PluginShellKit.Loaded(id));

        await main.Extensions.RefreshAsync();
        Assert.True(main.Extensions.SafeMode);
        Assert.Contains(main.Extensions.Plugins, p => p.Id == id && p.CanDisable);
        window.Close();
    });

    [Fact]
    public void A_restart_leaves_safe_mode_keeps_the_other_arguments_and_waits_for_this_process() =>
        Assert.Equal(["--perf", "D:/ws", "--restarted-from=42"], Program.RestartArguments(["--no-plugins", "--perf", "D:/ws", "--restarted-from=7"], 42));
}
