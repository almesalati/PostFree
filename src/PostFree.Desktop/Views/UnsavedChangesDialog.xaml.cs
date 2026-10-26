using System.Windows;
using PostFree.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace PostFree.Desktop.Views;

public enum CloseChoice { Cancel, Save, DontSave }

/// <summary>Window close / workspace switch with drafts: pick what to save. DataContext: a checkable <see cref="UnsavedChangesViewModel"/>.</summary>
public partial class UnsavedChangesDialog : FluentWindow
{
    public UnsavedChangesDialog()
    {
        InitializeComponent();
        Loaded += (_, _) => SaveButton.Focus();
    }

    public CloseChoice Choice { get; private set; }

    /// <summary>Shows the prompt modally over the main window; the checked rows are in <paramref name="viewModel"/>.Rows.</summary>
    public static CloseChoice Ask(UnsavedChangesViewModel viewModel)
    {
        var owner = Application.Current?.MainWindow;
        var dialog = new UnsavedChangesDialog { DataContext = viewModel, Owner = owner is { IsVisible: true } ? owner : null };
        dialog.ShowDialog();
        return dialog.Choice;
    }

    void Save_Click(object sender, RoutedEventArgs e) => Finish(CloseChoice.Save);
    void DontSave_Click(object sender, RoutedEventArgs e) => Finish(CloseChoice.DontSave);

    void Finish(CloseChoice choice)
    {
        Choice = choice;
        DialogResult = true;
    }
}
