using Avalonia.Controls;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

public sealed class ToolsHomeTests
{
    [Fact]
    public Task Tools_open_on_home_and_its_cards_open_tools() => Sta.Run(async () =>
    {
        var settings = new AppSettings { LastTool = "enc-base64", RecentTools = ["enc-base64", "data-json-format"], ToolFavorites = ["crypto-hash"] };
        var tools = new ToolsViewModel(settings);
        Assert.Equal(ToolsViewModel.HomeMode, tools.Mode);
        Assert.Equal("enc-base64", tools.Selected?.Tool.Id); // ready on the Tool tab
        Assert.Equal(["crypto-hash"], tools.PinnedItems.Select(t => t.Tool.Id));
        Assert.Equal(["enc-base64", "data-json-format"], tools.RecentItems.Select(t => t.Tool.Id));
        Assert.Equal(tools.Categories.Count - 1, tools.CategoryCards.Count);
        Assert.Equal(tools.ToolCount, tools.CategoryCards.Sum(c => c.Tools.Count));

        var view = new ToolsView { DataContext = tools };
        var window = new Window { Content = view, Width = 1200, Height = 800 };
        window.Show();
        await Sta.Idle();
        Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Categories" && t.IsEffectivelyVisible);

        tools.OpenToolCommand.Execute(tools.Selected); // the selected one: still switches to the Tool tab
        Assert.Equal(ToolsViewModel.ToolMode, tools.Mode);
        tools.Mode = ToolsViewModel.HomeMode;
        var data = tools.CategoryCards.Single(c => c.Name == "Data");
        tools.OpenCategoryCommand.Execute(data);
        Assert.Equal(("Data", ToolsViewModel.ToolMode), (tools.Category, tools.Mode));
        Assert.Same(data.Tools[0], tools.Selected);
        Assert.All(tools.Filtered, t => Assert.Equal("Data", t.Category));
        tools.OnClosed();
        window.Close();
    });
}
