namespace PostFree.Desktop.Views;

/// <summary>
/// Window close / workspace switch with drafts: pick what to save. DataContext: a checkable <see cref="ViewModels.UnsavedChangesViewModel"/>.
/// Dialog result: true = Save, false = Don't save, null = Cancel (Esc or the close button).
/// </summary>
public partial class UnsavedChangesDialog : ToolWindow
{
    public UnsavedChangesDialog() => InitializeComponent();

    void Save_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Close(true);

    void DontSave_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Close(false);
}
