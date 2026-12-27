namespace PostFree.Desktop.Tests;

/// <summary>Settings saves don't wait on the disk, and a burst of them never leaves an older snapshot on disk.</summary>
public sealed class AppSettingsSaveTests
{
    // Own file: other test classes save the shared (test-redirected) settings file in parallel.
    static string NewPath() => Path.Combine(Path.GetTempPath(), "postfree-settings-tests", Guid.NewGuid().ToString("N"), "settings.json");

    [Fact]
    public async Task A_burst_of_saves_ends_with_the_newest_settings_on_disk()
    {
        var path = NewPath();
        var settings = new AppSettings { FilePath = path };
        for (var i = 0; i < 200; i++)
        {
            settings.Theme = $"Theme {i}";
            settings.Save();
        }
        settings.Theme = "Last";
        await settings.SaveAsync();

        Assert.Equal("Last", AppSettings.Load(path).Theme);
    }

    [Fact]
    public void Flush_writes_before_returning()
    {
        var path = NewPath();
        var settings = new AppSettings { FilePath = path, Theme = "Flushed" };
        settings.Save();
        settings.Flush();

        Assert.Equal("Flushed", AppSettings.Load(path).Theme);
    }

    [Fact]
    public void Unreadable_settings_are_set_aside_not_replaced()
    {
        var path = NewPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ \"theme\": \"Dark\", ");

        var settings = AppSettings.Load(path);
        Assert.Equal(path, settings.FilePath);
        settings.Theme = "Light";
        settings.Flush();
        settings.Theme = "System";
        settings.Flush(); // the second save leaves the copy alone

        Assert.Equal("System", AppSettings.Load(path).Theme);
        Assert.Contains("\"Dark\"", File.ReadAllText(path + ".bak"), StringComparison.Ordinal);
    }
}
