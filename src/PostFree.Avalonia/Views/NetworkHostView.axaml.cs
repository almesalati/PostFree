using Avalonia.Controls;

namespace PostFree.Desktop.Views;

public partial class NetworkHostView : UserControl
{
    public NetworkHostView() => InitializeComponent();

    /// <summary>The TCP console follows what arrives.</summary>
    void Output_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (sender is TextBox box) box.CaretIndex = box.Text?.Length ?? 0;
    }
}
