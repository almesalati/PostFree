using System.Collections;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class JsonTreeList : UserControl
{
    public static readonly StyledProperty<IEnumerable?> RowsProperty = AvaloniaProperty.Register<JsonTreeList, IEnumerable?>(nameof(Rows));

    /// <summary>"Filter by this path": runs with the row's JSONPath; the menu item is hidden without one.</summary>
    public static readonly StyledProperty<ICommand?> FilterCommandProperty = AvaloniaProperty.Register<JsonTreeList, ICommand?>(nameof(FilterCommand));

    public JsonTreeList()
    {
        InitializeComponent();
        FilterItem.IsVisible = false;
    }

    public IEnumerable? Rows
    {
        get => GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    public ICommand? FilterCommand
    {
        get => GetValue(FilterCommandProperty);
        set => SetValue(FilterCommandProperty, value);
    }

    public JsonTreeNode? SelectedNode => List.SelectedItem as JsonTreeNode;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RowsProperty) List.ItemsSource = Rows;
        else if (change.Property == FilterCommandProperty) FilterItem.IsVisible = FilterCommand is not null;
    }

    /// <summary>Right / Left expand and collapse (Left on a collapsed row goes to its parent), Enter toggles.</summary>
    void List_KeyDown(object? sender, KeyEventArgs e)
    {
        if (SelectedNode is not { } node) return;
        switch (e.Key)
        {
            case Key.Right when node.HasChildren && !node.IsExpanded: node.IsExpanded = true; break;
            case Key.Left when node.IsExpanded: node.IsExpanded = false; break;
            case Key.Left when node.Parent is { } parent:
                List.SelectedItem = parent;
                List.ScrollIntoView(parent);
                List.ContainerFromItem(parent)?.Focus();
                break;
            case Key.Enter when node.HasChildren: node.IsExpanded = !node.IsExpanded; break;
            default: return;
        }
        e.Handled = true;
    }

    void List_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (SelectedNode is { HasChildren: true } node) node.IsExpanded = !node.IsExpanded;
    }

    void Menu_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string action } || SelectedNode is not { } node) return;
        switch (action)
        {
            case "value": ResponseViewModel.Copy(node.ValueText); break;
            case "key": ResponseViewModel.Copy(node.Key); break;
            case "path": ResponseViewModel.Copy(node.Path); break;
            case "filter": FilterCommand?.Execute(node.Path); break;
            case "expand": node.ExpandAll(); break;
            case "collapse": node.CollapseAll(); break;
        }
    }
}
