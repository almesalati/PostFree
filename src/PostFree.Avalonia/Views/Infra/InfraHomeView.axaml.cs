using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class InfraHomeView : UserControl
{
    public InfraHomeView()
    {
        InitializeComponent();
        // Tunnel: the list would take Enter for its own selection first.
        AddHandler(KeyDownEvent, List_KeyDown, RoutingStrategies.Tunnel);
    }

    InfraHomeViewModel? Home => DataContext as InfraHomeViewModel;

    internal static T? RowAt<T>(RoutedEventArgs e) where T : class =>
        (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as T;

    void List_Tapped(object? sender, TappedEventArgs e)
    {
        if (RowAt<InfraRow>(e) is { } row) Home?.Open(row);
    }

    void List_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e is not { Key: Key.Enter, KeyModifiers: KeyModifiers.None } || Home is not { Current: { } row } home
            || (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is null) return;
        home.Open(row);
        e.Handled = true;
    }
}
