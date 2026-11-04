using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>New / edit command snippet (<see cref="SnippetDialogViewModel"/>). Dialog result: true = Save; null = Cancel.</summary>
public partial class SnippetDialog : ToolWindow
{
    public SnippetDialog() => InitializeComponent();

    void Save_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SnippetDialogViewModel vm && vm.Validate()) Close(true);
    }
}
