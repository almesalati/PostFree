using Avalonia.Controls;
using Avalonia.Controls.Templates;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>LazyContent builds its content after its first measure, even when an ancestor is hidden before that step runs.</summary>
public sealed class LazyContentTests
{
    [Fact]
    public Task Creates_content_when_an_ancestor_was_hidden_before_the_create_step() => Sta.Run(async () =>
    {
        var lazy = new LazyContent { Template = new FuncDataTemplate<object?>((_, _) => new TextBlock { Text = "list" }) };
        var host = new Border { Child = lazy };
        var window = new Window { Content = host, Width = 400, Height = 300 };
        window.Show();
        window.UpdateLayout(); // measured: the create step is queued
        host.IsVisible = false; // the tab is switched away before it runs
        await Sta.Idle();
        host.IsVisible = true;
        window.UpdateLayout();
        await Sta.Idle();
        Assert.IsType<TextBlock>(lazy.Child);
        window.Close();
    });
}
