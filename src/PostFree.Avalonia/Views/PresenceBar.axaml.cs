using Avalonia.Controls;

namespace PostFree.Desktop.Views;

/// <summary>Who's online + connection indicator in the toolbar. DataContext: RealtimeSession; hidden while it is null.</summary>
public partial class PresenceBar : UserControl
{
    public PresenceBar()
    {
        InitializeComponent();
        IsVisible = false;
        DataContextChanged += (_, _) => IsVisible = DataContext is not null;
    }
}
