namespace PostFree.Desktop.Tests;

[Collection(nameof(SmokeTests))] // KeyboardShortcutsTests changes the static AppSettings.Current / KeysChanged
public sealed class SmokeTests
{
    [Fact]
    public Task MainWindow_builds_and_shows_headless() => Sta.Run(async () =>
    {
        var window = new MainWindow();
        window.Show();
        await Sta.Idle();

        Assert.True(window.IsVisible);
        Assert.True(window.Bounds.Width > 0);
        window.Close();
    });

    [Fact]
    public void ParseFilter_reads_a_wpf_filter_string()
    {
        var types = Ui.ParseFilter("JSON|*.json|All files|*.*");

        Assert.NotNull(types);
        Assert.Equal(2, types.Count);
        Assert.Equal("JSON", types[0].Name);
        Assert.Equal(["*.json"], types[0].Patterns!);
    }
}
