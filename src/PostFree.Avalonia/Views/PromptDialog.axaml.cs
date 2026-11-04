using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace PostFree.Desktop.Views;

/// <summary>
/// "Values for &lt;request&gt;" (<see cref="ViewModels.PromptDialogViewModel"/>): one field per <c>{{$prompt}}</c>.
/// Dialog result: true = Send, null = Cancel (Esc or the close button).
/// </summary>
public partial class PromptDialog : ToolWindow
{
    public PromptDialog() => InitializeComponent();

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // The fields are templated items, not a named FirstField: focus the first once they are realized.
        Dispatcher.UIThread.Post(() => this.GetVisualDescendants().OfType<TextBox>().FirstOrDefault()?.Focus(), DispatcherPriority.Loaded);
    }

    /// <summary>Closes only when every answer fits its type (each field shows why not).</summary>
    void Send_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is ViewModels.PromptDialogViewModel { IsValid: false }) return;
        Close(true);
    }
}
