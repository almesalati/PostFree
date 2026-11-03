using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>The table data editor: Enter in the WHERE box applies it; Delete (or the button) marks the grid's selected rows deleted.</summary>
public partial class TableDataView : UserControl
{
    public TableDataView()
    {
        InitializeComponent();
        FilterBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || DataContext is not TableDataTabViewModel vm) return;
            vm.ApplyFilterCommand.Execute(null);
            e.Handled = true;
        };
        RowsGrid.DeleteRowsRequested += (first, last) => (DataContext as TableDataTabViewModel)?.ToggleDelete(first, last);
    }

    void DeleteRows_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TableDataTabViewModel vm && RowsGrid.SelectedRows is (>= 0 and var first, var last)) vm.ToggleDelete(first, last);
    }
}
