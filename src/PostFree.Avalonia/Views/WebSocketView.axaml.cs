using Avalonia.Controls;

namespace PostFree.Desktop.Views;

public partial class WebSocketView : UserControl
{
    public WebSocketView()
    {
        InitializeComponent();
        ShortcutText.Adapt(this);
    }
}
