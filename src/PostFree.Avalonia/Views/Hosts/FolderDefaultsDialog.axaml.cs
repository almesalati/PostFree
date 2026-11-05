using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>What a new host in a folder starts with (<see cref="FolderDefaultsViewModel"/>). Dialog result: true = Save; null = Cancel.</summary>
public partial class FolderDefaultsDialog : ToolWindow
{
    public FolderDefaultsDialog()
    {
        InitializeComponent();
        LabelsBox.ItemFilter = HostDialogViewModel.MatchesLastLabel;
        LabelsBox.TextSelector = HostDialogViewModel.CompleteLastLabel;
    }

    void Save_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is FolderDefaultsViewModel vm && vm.Validate()) Close(true);
    }
}
