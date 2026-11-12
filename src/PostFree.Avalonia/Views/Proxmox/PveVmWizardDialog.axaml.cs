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

/// <summary>A builder's step list (<see cref="PveWizardViewModel"/>).</summary>
public partial class PveWizardSteps : Avalonia.Controls.UserControl
{
    public PveWizardSteps() => InitializeComponent();
}

/// <summary>The New container builder (<see cref="PveCtWizardViewModel"/>). Dialog result: true = Create (once every step checks out); null = Cancel.</summary>
public partial class PveCtWizardDialog : ToolWindow
{
    public PveCtWizardDialog() => InitializeComponent();

    void Create_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PveCtWizardViewModel vm && vm.TryFinish()) Close(true);
    }
}
