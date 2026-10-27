using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

[Collection(nameof(SmokeTests))] // swaps the static AppSettings.Current
public sealed class SidebarSectionTests
{
    [Fact]
    public void A_saved_height_the_grip_cannot_produce_falls_back_to_the_default()
    {
        var previous = AppSettings.Current;
        AppSettings.Current = new AppSettings
        {
            FilePath = Path.Combine(Path.GetTempPath(), "postfree-settings-tests", Guid.NewGuid().ToString("N"), "settings.json"),
            SidebarSections = { ["Zero"] = new(true, 0), ["Huge"] = new(true, 5000), ["Dragged"] = new(false, 250) },
        };
        try
        {
            // An expanded section with height 0 showed only its header (Environments).
            Assert.Equal(120, new SidebarSection("Zero", true, 120).Height);
            Assert.Equal(120, new SidebarSection("Huge", true, 120).Height);
            var dragged = new SidebarSection("Dragged", true, 120);
            Assert.Equal(250, dragged.Height);
            Assert.False(dragged.IsExpanded);
        }
        finally { AppSettings.Current = previous; }
    }
}
