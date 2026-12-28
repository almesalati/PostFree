using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace PostFree.Desktop.Tests;

public sealed class ComboBoxTextTests
{
    [Theory]
    [InlineData("8,4,8,4", 28)] // compact
    [InlineData("12,6,0,6", 40)] // taller than its text needs
    public Task The_selected_item_is_centred_in_the_box(string padding, double height) => Sta.Run(async () =>
    {
        var box = new ComboBox { ItemsSource = new[] { "Shop" }, SelectedIndex = 0, Padding = Thickness.Parse(padding), Height = height };
        var window = new Window { Content = new WrapPanel { Children = { box } }, Width = 300, Height = 100 };
        window.Show();
        try
        {
            await Task.Delay(30);
            window.UpdateLayout();
            var text = box.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Shop" && t.IsEffectivelyVisible);
            var middle = text.TranslatePoint(default, box)!.Value.Y + text.TextLayout.Height / 2;
            Assert.InRange(middle, box.Bounds.Height / 2 - 1, box.Bounds.Height / 2 + 1);
        }
        finally { window.Close(); }
    });
}
