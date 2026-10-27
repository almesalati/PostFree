using System.Windows;
using System.Windows.Controls;
using PostFree.Core.Model;
using PostFree.Desktop.ViewModels;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace PostFree.Desktop.Views;

/// <summary>Modeless, one per workspace (<see cref="MonitorsViewModel.Open"/>).</summary>
public partial class MonitorsWindow : FluentWindow
{
    static SnackbarService? _snackbar;

    public MonitorsWindow()
    {
        InitializeComponent();
        Activated += (_, _) => (DataContext as MonitorsViewModel)?.Refresh(); // picks up pulls and edits made elsewhere
    }

    /// <summary>Non-blocking failure toast at the bottom of the main window.</summary>
    // NOTE: the presenter is added to the main window's root panel at runtime, so MainWindow.xaml needs no snackbar host.
    public static void NotifyFailure(string title, string message)
    {
        if (_snackbar is null)
        {
            if (Application.Current?.MainWindow?.Content is not Panel root) return;
            var presenter = new SnackbarPresenter { VerticalAlignment = VerticalAlignment.Bottom };
            if (root is Grid grid)
            {
                Grid.SetRowSpan(presenter, Math.Max(1, grid.RowDefinitions.Count));
                Grid.SetColumnSpan(presenter, Math.Max(1, grid.ColumnDefinitions.Count));
            }
            root.Children.Add(presenter);
            _snackbar = new SnackbarService();
            _snackbar.SetSnackbarPresenter(presenter);
        }
        _snackbar.Show(title, message, ControlAppearance.Danger, new SymbolIcon { Symbol = SymbolRegular.ErrorCircle24 }, TimeSpan.FromSeconds(8));
    }
}
