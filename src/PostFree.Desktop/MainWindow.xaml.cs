using PostFree.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace PostFree.Desktop;

public partial class MainWindow : FluentWindow
{
    public MainWindow(MainViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        Loaded += (_, _) =>
        {
            viewModel.ApplyStartupTheme(this);
            viewModel.OpenLastWorkspace();
            _ = viewModel.StartServerAsync();
        };
    }
}
