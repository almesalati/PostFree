using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PostFree.Desktop.Views;
using Wpf.Ui.Controls;

namespace PostFree.Desktop.Tests;

public sealed class TabIconTests
{
    [Fact]
    public Task Tab_header_shows_the_icon_before_text_and_bound_headers() => Sta.Run(async () =>
    {
        var tabs = new TabControl();
        var text = new TabItem { Header = "Settings" };
        TabIcon.SetSymbol(text, SymbolRegular.Settings24);
        var bound = new TabItem { Header = "Headers (3)" };
        TabIcon.SetSymbol(bound, SymbolRegular.TextBulletListSquare24);
        tabs.Items.Add(text);
        tabs.Items.Add(bound);
        var window = new System.Windows.Window { Content = tabs, Width = 400, Height = 200, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
        window.Show();
        await Sta.Idle();

        Assert.Equal(SymbolRegular.Settings24, Find<SymbolIcon>(text)!.Symbol);
        Assert.Equal(SymbolRegular.TextBulletListSquare24, Find<SymbolIcon>(bound)!.Symbol);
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
