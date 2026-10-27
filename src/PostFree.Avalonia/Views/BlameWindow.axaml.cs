using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Blame of an item file: lines with their last commit, the per-field summary, a click opens that commit's changes.</summary>
public partial class BlameWindow : ToolWindow
{
    public BlameWindow() => InitializeComponent();

    /// <summary>A 1px divider above the first line of each commit's group (not above line 1's own group header row).</summary>
    public static readonly IValueConverter GroupTop =
        new FuncValueConverter<bool, Thickness>(first => first ? new Thickness(0, 1, 0, 0) : default);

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
