using Avalonia.Controls;

namespace PostFree.Desktop.Views;

public partial class GrpcView : UserControl
{
    public GrpcView()
    {
        InitializeComponent();
        ShortcutText.Adapt(this);
    }
}
