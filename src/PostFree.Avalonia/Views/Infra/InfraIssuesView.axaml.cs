using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class InfraIssuesView : UserControl
{
    public InfraIssuesView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, List_KeyDown, RoutingStrategies.Tunnel);
    }

    InfraIssuesViewModel? Issues => DataContext as InfraIssuesViewModel;

    void List_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (InfraHomeView.RowAt<InfraIssueRow>(e) is { } row) Issues?.Open(row);
    }

    void List_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e is not { Key: Key.Enter, KeyModifiers: KeyModifiers.None } || Issues is not { Current: { } row } issues
            || (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is null) return;
        issues.Open(row);
        e.Handled = true;
    }
}
