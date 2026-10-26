using System.Windows;
using System.Windows.Controls;

namespace PostFree.Desktop.Views;

public partial class PresenceBar : UserControl
{
    public PresenceBar()
    {
        InitializeComponent();
        Visibility = Visibility.Collapsed;
        DataContextChanged += (_, e) => Visibility = e.NewValue is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
