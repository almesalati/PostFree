using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>The New VM builder (<see cref="PveVmWizardViewModel"/>). Dialog result: true = Create (once every step checks out); null = Cancel.</summary>
public partial class PveVmWizardDialog : ToolWindow
{
    public PveVmWizardDialog() => InitializeComponent();

    void Create_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PveVmWizardViewModel vm && vm.TryFinish()) Close(true);
    }
}
