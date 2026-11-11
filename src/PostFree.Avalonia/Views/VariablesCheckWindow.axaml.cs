using Avalonia.Controls;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Missing and unused variables (<see cref="VariablesCheckViewModel"/>); double-click a missing one to open where it is used.</summary>
public partial class VariablesCheckWindow : ToolWindow
{
    public VariablesCheckWindow()
    {
        InitializeComponent();
        MissingList.DoubleTapped += (_, _) =>
        {
            if (DataContext is VariablesCheckViewModel vm && MissingList.SelectedItem is MissingVariableRow row) vm.OpenCommand.Execute(row);
        };
    }
}
