using Avalonia.Controls;
using Avalonia.Input;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Blame of an item file: lines with their last commit, the per-field summary, a click opens that commit's changes.</summary>
public partial class BlameWindow : ToolWindow
{
    public BlameWindow() => InitializeComponent();

    BlameViewModel? Vm => DataContext as BlameViewModel;

    void Gutter_Tapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is BlameLine line) Vm?.OpenCommitCommand.Execute(line.Hunk);
    }

    void Field_Tapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is FieldBlame field) Vm?.OpenCommitCommand.Execute(field.Hunk);
    }
}
