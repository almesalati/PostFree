using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Core.Model;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

[Collection(nameof(SmokeTests))] // swaps the static AppSettings.Current
public sealed class ConsolePanelTests
{
    static async Task Settle()
    {
        for (var i = 0; i < 5; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    static bool ConsoleShown(Window window) => window.GetVisualDescendants().OfType<TextBlock>()
        .Any(t => t.Text?.StartsWith("Script console output", StringComparison.Ordinal) == true && t.IsEffectivelyVisible && t.Bounds.Height > 0);

    // The console starts auto-hidden: View → Panels → Console used to hide it completely (edge tab included) instead of opening it.
    [Fact]
    public Task Toggling_the_auto_hidden_console_opens_and_closes_its_flyout() => Sta.Run(async () =>
    {
        var previous = AppSettings.Current;
        var settings = new AppSettings { FilePath = Path.Combine(Path.GetTempPath(), "postfree-settings-tests", Guid.NewGuid().ToString("N"), "settings.json") };
        AppSettings.Current = settings;
        var vm = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(vm, settings) { Width = 1200, Height = 800 };
        try
        {
            window.Show();
            await Settle();
            Assert.False(ConsoleShown(window));

            vm.TogglePanelCommand.Execute(MainViewModel.ConsolePanel);
            await Settle();
            Assert.True(ConsoleShown(window));

            vm.TogglePanelCommand.Execute(MainViewModel.ConsolePanel);
            await Settle();
            Assert.False(ConsoleShown(window));
            Assert.True(vm.IsPanelVisible?.Invoke(MainViewModel.ConsolePanel)); // still at the edge, ready to open again
        }
        finally
        {
            window.Close();
            AppSettings.Current = previous;
        }
    });

    [Fact]
    public void Response_console_tab_counts_its_lines()
    {
        var response = new ResponseViewModel(null, "x", [], ["one", "[warn] two"]);
        Assert.Equal("Console 2", response.ConsoleHeader);

        response.ClearConsoleCommand.Execute(null);

        Assert.Equal("Console", response.ConsoleHeader);
    }
}
