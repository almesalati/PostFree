using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Modeless, one per workspace (<see cref="MonitorsViewModel.Open"/>).</summary>
public partial class MonitorsWindow : ToolWindow
{
    public MonitorsWindow()
    {
        InitializeComponent();
        Activated += (_, _) => (DataContext as MonitorsViewModel)?.Refresh(); // picks up pulls and edits made elsewhere
    }
}
