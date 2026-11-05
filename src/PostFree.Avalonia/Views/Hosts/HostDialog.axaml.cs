using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>New / Edit / Duplicate host (<see cref="HostDialogViewModel"/>). Dialog result: true = Save; null = Cancel.</summary>
public partial class HostDialog : ToolWindow
{
    public HostDialog()
    {
        InitializeComponent();
        LabelsBox.ItemFilter = HostDialogViewModel.MatchesLastLabel;
        LabelsBox.TextSelector = HostDialogViewModel.CompleteLastLabel;
        // Sized to its content up to most of the screen: with the expanders open, the body scrolls and Save / Cancel stay in view.
        Opened += (_, _) =>
        {
            if (Screens.ScreenFromWindow(this) is { } screen) MaxHeight = screen.WorkingArea.Height / screen.Scaling * 0.9;
        };
    }

    void Save_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is HostDialogViewModel vm && vm.Validate()) Close(true);
    }
}
