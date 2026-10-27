namespace PostFree.Desktop.Tests;

/// <summary>Settings saves don't wait on the disk, and a burst of them never leaves an older snapshot on disk.</summary>
[Collection(nameof(SmokeTests))] // writes the (test-redirected) settings file other window tests also use
public sealed class AppSettingsSaveTests
{
    [Fact]
    public async Task A_burst_of_saves_ends_with_the_newest_settings_on_disk()
    {
        var settings = new AppSettings();
        for (var i = 0; i < 200; i++)
        {
            settings.Theme = $"Theme {i}";
            settings.Save();
        }
        settings.Theme = "Last";
        await settings.SaveAsync();

        Assert.Equal("Last", AppSettings.Load().Theme);
    }

    [Fact]
    public void Flush_writes_before_returning()
    {
        var settings = new AppSettings { Theme = "Flushed" };
        settings.Save();
        settings.Flush();

        Assert.Equal("Flushed", AppSettings.Load().Theme);
    }
}
