using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class WorkspaceHomeView : UserControl
{
    public WorkspaceHomeView()
    {
        InitializeComponent();
        // Tunnel: the list would take Space and Enter for its own selection first.
        AddHandler(KeyDownEvent, List_KeyDown, RoutingStrategies.Tunnel);
    }

    WorkspaceHomeViewModel? Home => DataContext as WorkspaceHomeViewModel;

    void Card_Tapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is HomeCollection card) Home?.Select(card);
    }

    void Card_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is HomeCollection card) Home?.OpenSettings(card);
    }

    /// <summary>Arrow keys move the cursor (the list); Enter shows the collection and opens its settings, Space only shows it.</summary>
    void List_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || Home is not { Current: { } card } home
            || (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is null) return;
        if (e.Key == Key.Enter) home.OpenSettings(card);
        else if (e.Key == Key.Space) home.Select(card);
        else return;
        e.Handled = true;
    }
}
