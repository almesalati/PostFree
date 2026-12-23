using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentIcons.Common;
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

    void AllWorkspaces_Click(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.DataContext is MainViewModel main) main.OpenWorkspacesHomeCommand.Execute(null);
    }

    void House_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount != 5) return;
        (House.Symbol, House.IconVariant) = (Symbol.Heart, IconVariant.Filled);
        Ui.Notify("Oops", "You weren't supposed to find this. Unless you're the one.", UiNotice.Info);
        DispatcherTimer.RunOnce(() => (House.Symbol, House.IconVariant) = (Symbol.Home, IconVariant.Regular), TimeSpan.FromSeconds(5));
    }

    /// <summary>Anywhere on a card, its padding included (the template's grid stops short of the item's edges).</summary>
    static HomeCollection? CardAt(RoutedEventArgs e) =>
        (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as HomeCollection;

    void List_Tapped(object? sender, TappedEventArgs e)
    {
        if (CardAt(e) is { } card) Home?.Select(card);
    }

    void List_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (CardAt(e) is { } card) Home?.OpenSettings(card);
    }

    /// <summary>
    /// Right-click (at the pointer) or the context-menu key / Shift+F10 (under the card): shows the collection in the sidebar, then
    /// opens its sidebar menu (NodeMenus.axaml) on its node, with the same commands; Rename edits it in the sidebar's header.
    /// </summary>
    void List_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { DataContext: HomeCollection card } row
            || Home is not { } home || home.Owner.FindNode(card.Model) is not { } node
            || !this.TryFindResource("CollectionMenu", out var resource) || resource is not ContextMenu menu) return;
        home.Select(card);
        menu.DataContext = node;
        menu.Placement = e.TryGetPosition(row, out _) ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedLeft;
        menu.Open(row);
        e.Handled = true;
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
