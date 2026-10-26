using System.Collections;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Enabled / key / value / description grid. <see cref="ShowFileColumn"/> adds FormData's file toggle + picker.</summary>
public partial class KeyValueGrid : UserControl
{
    public static readonly DependencyProperty ShowFileColumnProperty = DependencyProperty.Register(
        nameof(ShowFileColumn), typeof(bool), typeof(KeyValueGrid), new PropertyMetadata(false, (d, e) =>
        {
            var grid = (KeyValueGrid)d;
            var vis = e.NewValue is true ? Visibility.Visible : Visibility.Collapsed;
            grid.FileColumn.Visibility = vis;
            grid.BrowseColumn.Visibility = vis;
        }));

    public KeyValueGrid() => InitializeComponent();

    public bool ShowFileColumn
    {
        get => (bool)GetValue(ShowFileColumnProperty);
        set => SetValue(ShowFileColumnProperty, value);
    }

    void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is KeyValueViewModel row && DataContext is IList list)
        {
            Rows.CommitEdit(DataGridEditingUnit.Row, true);
            list.Remove(row);
        }
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not KeyValueViewModel row) return;
        var dlg = new OpenFileDialog { Title = "Choose file" };
        if (dlg.ShowDialog() == true) row.Value = dlg.FileName;
    }
}
