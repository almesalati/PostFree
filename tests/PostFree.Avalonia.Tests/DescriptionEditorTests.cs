using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;
using PostFree.Desktop.Views;

namespace PostFree.Desktop.Tests;

/// <summary>
/// A key/value row's description: one line in the grid, the expand button shown for a multi-line one, and the flyout editor opening
/// on the rendered Markdown, then editing the source.
/// </summary>
public sealed class DescriptionEditorTests
{
    static async Task Settle(int frames = 4)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    [Fact]
    public Task Description_opens_as_Markdown_and_edits_the_row() => Sta.Run(async () =>
    {
        var row = new KeyValueViewModel { Key = "X-Api-Key", Value = "{{key}}", Description = "Issued **once**.\n\n| Prefix | Scope |\n| --- | --- |\n| `spv_` | Vendor |" };
        var plain = new KeyValueViewModel { Key = "Accept-Language", Value = "ar", Description = "Language of error messages" };
        var grid = new KeyValueGrid { DataContext = new TrackedCollection<KeyValueViewModel>([row, plain]) };
        var window = new Window { Content = grid, Width = 900, Height = 600 };
        window.Show();
        try
        {
            await Settle();
            var buttons = grid.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "DescribeButton").ToList();
            Assert.Equal(2, buttons.Count);
            Assert.Equal(1, buttons.Single(b => b.DataContext == row).Opacity); // more than one line: always shown
            Assert.Equal(0, buttons.Single(b => b.DataContext == plain).Opacity); // one line: on hover / focus
            var cell = grid.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "ExtraBox" && t.DataContext == row);
            var key = grid.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "KeyBox" && t.DataContext == row);
            Assert.Equal(key.Bounds.Height, cell.Bounds.Height); // a long description keeps the row one line

            buttons.Single(b => b.DataContext == row).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Settle();
            Assert.True(grid.DescriptionFlyout!.IsOpen);
            var editor = Assert.IsType<DescriptionEditor>(grid.DescriptionFlyout.Content);
            Assert.Same(row, editor.DataContext);
            var toggle = editor.FindControl<ToggleButton>("PreviewToggle")!;
            Assert.True(toggle.IsChecked); // a description to read opens rendered
            var html = editor.FindControl<HtmlPreview>("Preview")!.Html;
            Assert.Contains("<table>", html);
            Assert.Contains("<strong>once</strong>", html);

            toggle.IsChecked = false;
            await Settle();
            var source = editor.FindControl<TextBox>("Source")!;
            Assert.True(source.IsVisible);
            Assert.Null(editor.FindControl<HtmlPreview>("Preview")!.Html); // the hidden page isn't laid out while typing
            source.Text += "\n\nSee [docs](https://example.com).";
            Assert.EndsWith("[docs](https://example.com).", row.Description);
        }
        finally
        {
            window.Close();
        }
    });
}
