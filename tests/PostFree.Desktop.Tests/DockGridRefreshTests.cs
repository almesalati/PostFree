using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AvalonDock;
using AvalonDock.Controls;
using AvalonDock.Layout;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

public sealed class DockGridRefreshTests
{
    /// <summary>
    /// A new tab must not rebuild the pane grid (which detaches and re-attaches every open document). A rebuild replaces the
    /// grid's splitters, so the same splitter instance means no rebuild.
    /// </summary>
    [Fact]
    public Task Adding_a_document_does_not_rebuild_the_pane_grid() => Sta.Run(async () =>
    {
        DockGridRefresh.Register();
        var pane = new LayoutDocumentPane(new LayoutDocument { Title = "first", Content = new TextBlock() });
        var dock = new DockingManager { Layout = new LayoutRoot { RootPanel = new LayoutPanel { Children = { new LayoutAnchorablePane(new LayoutAnchorable { Title = "side" }), pane } } } };
        var window = new Window { Content = dock, Width = 600, Height = 400, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
        window.Show();
        await Sta.Idle();
        var grid = Find<LayoutPanelControl>(dock)!;
        var splitter = grid.Children.OfType<LayoutGridResizerControl>().Single();

        pane.Children.Add(new LayoutDocument { Title = "second", Content = new TextBlock() });
        await Sta.Idle();
        Assert.Same(splitter, grid.Children.OfType<LayoutGridResizerControl>().Single());

        // A change to the grid's own children still rebuilds it.
        ((LayoutPanel)dock.Layout.RootPanel).Children.Add(new LayoutAnchorablePane(new LayoutAnchorable { Title = "more" }));
        await Sta.Idle();
        Assert.Equal(3, grid.Children.OfType<ILayoutControl>().Count());
        window.Close();
    });

    static T? Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T hit || Find<T>(child) is { } deeper && (hit = deeper) is not null) return hit;
        }
        return null;
    }
}
