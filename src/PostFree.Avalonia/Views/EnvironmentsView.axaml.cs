using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class EnvironmentsView : UserControl
{
    EnvironmentsTabViewModel? _tab;

    public EnvironmentsView()
    {
        InitializeComponent();
        // Captions can't be picked: disabled items are skipped by the mouse and the arrow keys.
        NavList.ContainerPrepared += (_, e) => e.Container.IsEnabled = e.Container.DataContext is not VariableGroup;
    }

    // Watched only while shown: the tab outlives a view that is evicted.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Watch(DataContext as EnvironmentsTabViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Watch(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree()) Watch(DataContext as EnvironmentsTabViewModel);
    }

    void Watch(EnvironmentsTabViewModel? tab)
    {
        if (_tab == tab) return;
        if (_tab is not null) _tab.PropertyChanged -= Tab_PropertyChanged;
        _tab = tab;
        if (tab is null) return;
        tab.PropertyChanged += Tab_PropertyChanged;
        if (tab.EditName) FocusName();
        else ScrollToCurrent();
    }

    void Tab_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EnvironmentsTabViewModel.EditName) && _tab is { EditName: true }) FocusName();
        else if (e.PropertyName == nameof(EnvironmentsTabViewModel.Current)) ScrollToCurrent();
    }

    void ScrollToCurrent() => Dispatcher.UIThread.Post(() =>
    {
        if (_tab?.Current is { } current && _tab.Nav.IndexOf(current) is >= 0 and var i) NavList.ScrollIntoView(i);
    }, DispatcherPriority.Loaded);

    /// <summary>A new environment: type its name right away.</summary>
    void FocusName(int tries = 10) => Dispatcher.UIThread.Post(() =>
    {
        if (_tab is not { EditName: true } tab) return;
        var box = this.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(b => b.Name == "NameBox");
        if (box is null && tries > 0)
        {
            FocusName(tries - 1); // the header is still to be built (LazyContent)
            return;
        }
        tab.EditName = false;
        ScrollToCurrent();
        box?.Focus();
        box?.SelectAll();
    }, DispatcherPriority.Background);

    /// <summary>Esc clears the search; Down goes to the list.</summary>
    void NavSearch_KeyDown(object? sender, KeyEventArgs e)
    {
        if (_tab is null) return;
        if (e.Key == Key.Escape && _tab.Query.Length > 0) _tab.Query = "";
        else if (e.Key == Key.Down && _tab.Nav.OfType<VariableSetViewModel>().FirstOrDefault() is { } first)
        {
            _tab.Current = _tab.Current is { } current && _tab.Nav.Contains(current) ? current : first;
            NavList.ContainerFromItem(_tab.Current)?.Focus(NavigationMethod.Directional);
        }
        else return;
        e.Handled = true;
    }

    /// <summary>Right-click (or the context-menu key / Shift+F10) on an environment's row: its menu.</summary>
    void List_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { DataContext: EnvironmentViewModel env } row) return;
        e.Handled = OpenMenu(env, row, e.TryGetPosition(row, out _) ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedLeft);
    }

    void MoreButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_tab?.Selected is { } env) OpenMenu(env, MoreButton, PlacementMode.BottomEdgeAlignedRight);
    }

    bool OpenMenu(EnvironmentViewModel env, Control at, PlacementMode placement)
    {
        if (DataContext is not EnvironmentsTabViewModel tab || !this.TryFindResource("EnvironmentMenu", out var resource) || resource is not ContextMenu menu) return false;
        menu.DataContext = new EnvironmentActions(tab, env);
        menu.Placement = placement;
        menu.Open(at);
        return true;
    }
}
