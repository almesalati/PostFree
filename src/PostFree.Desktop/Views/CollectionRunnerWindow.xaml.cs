using System.Windows;
using PostFree.Core.Model;
using PostFree.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace PostFree.Desktop.Views;

public partial class CollectionRunnerWindow : FluentWindow
{
    public CollectionRunnerWindow() => InitializeComponent();

    /// <summary>Modeless, so the user can keep working while a run is in progress; closing the window cancels the run.</summary>
    public static void Open(WorkspaceViewModel workspace, Folder folder)
    {
        var vm = new CollectionRunnerViewModel(workspace, folder);
        var window = new CollectionRunnerWindow { DataContext = vm, Owner = Application.Current.MainWindow };
        window.Closed += (_, _) => vm.Cancel();
        window.Show();
    }
}
