using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

public sealed class LazyContentTests
{
    [Fact]
    public Task Content_is_created_when_first_shown_and_then_kept() => Sta.Run(async () =>
    {
        var lazy = new LazyContent { Template = Named("Made"), Visibility = Visibility.Collapsed };
        var window = Show(lazy);
        await Sta.Idle();
        Assert.Null(lazy.Child);

        lazy.Visibility = Visibility.Visible;
        await Sta.Idle();
        var made = Assert.IsType<TextBlock>(lazy.Child);
        Assert.Same(made, LazyContent.Find<TextBlock>(window, "Made"));

        lazy.Visibility = Visibility.Collapsed;
        await Sta.Idle();
        lazy.Visibility = Visibility.Visible;
        await Sta.Idle();
        Assert.Same(made, lazy.Child);
        window.Close();
    });

    /// <summary>
    /// Measured while shown but hidden before its content was built (in the app: a Visibility binding that attaches after the
    /// first layout pass), it builds the content once shown again, at the same size.
    /// </summary>
    [Fact]
    public Task Content_hidden_before_it_was_built_comes_when_shown_again() => Sta.Run(async () =>
    {
        var lazy = new LazyContent { Template = Named("Made") };
        var window = Show(lazy);
        window.UpdateLayout(); // measured: the content is queued
        lazy.Visibility = Visibility.Collapsed;
        await Sta.Idle();
        Assert.Null(lazy.Child);

        lazy.Visibility = Visibility.Visible;
        await Sta.Idle();
        Assert.IsType<TextBlock>(lazy.Child);
        window.Close();
    });

    static DataTemplate Named(string name) => (DataTemplate)XamlReader.Parse($"""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
            <TextBlock x:Name="{name}" />
        </DataTemplate>
        """);

    static Window Show(object content)
    {
        var window = new Window { Content = content, Width = 300, Height = 200, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
        window.Show();
        return window;
    }
}
