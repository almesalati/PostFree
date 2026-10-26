using System.Windows;
using PostFree.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace PostFree.Desktop.Views;

public partial class MockServerWindow : FluentWindow
{
    public MockServerWindow() => InitializeComponent();

    public static void ShowFor(MockServerViewModel vm)
    {
        vm.Reopen();
        new MockServerWindow { DataContext = vm, Owner = Application.Current.MainWindow }.ShowDialog();
    }
}
