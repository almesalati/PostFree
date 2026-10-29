using Avalonia.Controls;

namespace PostFree.Desktop.Views;

public partial class SocketIoView : UserControl
{
    public SocketIoView()
    {
        InitializeComponent();
        ShortcutText.Adapt(this);
    }
}
