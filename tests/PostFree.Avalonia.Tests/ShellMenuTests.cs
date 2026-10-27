using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Tests;

/// <summary>The menu bar builds each menu the first time it opens (startup cost), and fills it on that open.</summary>
[Collection(nameof(SmokeTests))] // sets the static AppSettings.Current
public sealed class ShellMenuTests
{
    [Fact]
    public Task Menus_are_built_when_first_opened() => Sta.Run(async () =>
    {
        var settings = new AppSettings();
        AppSettings.Current = settings;
        var vm = new MainViewModel(settings, new ServerSession(settings));
        var window = new MainWindow(vm, settings) { Width = 1200, Height = 800 };
        window.Show();
        for (var i = 0; i < 10; i++) await Sta.Idle(10);
        var bar = window.GetVisualDescendants().OfType<Menu>().First();
        var file = bar.Items.OfType<MenuItem>().First();
        Assert.Equal("_File", file.Header);
        Assert.IsType<Separator>(Assert.Single(file.Items)); // placeholder only: nothing built yet

        file.IsSubMenuOpen = true;
        await Sta.Idle();
        Assert.True(file.Items.Count > 3);
        Assert.Contains(file.Items.OfType<MenuItem>(), m => m.Command is not null);
        var count = file.Items.Count;
        file.IsSubMenuOpen = false;
        file.IsSubMenuOpen = true; // built once
        await Sta.Idle();
        Assert.Equal(count, file.Items.Count);
        file.IsSubMenuOpen = false;
        window.Close();
    });
}
