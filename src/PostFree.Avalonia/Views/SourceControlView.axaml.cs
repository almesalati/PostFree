using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>The Source Control pane. DataContext: <see cref="SourceControlViewModel"/> (the workspace's).</summary>
public partial class SourceControlView : UserControl
{
    public SourceControlView()
    {
        InitializeComponent();
        // Tunnel: the message box takes Enter for new lines, so Ctrl+Enter is caught before it.
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
    }

    void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is SourceControlViewModel vm && ShortcutKeys.Matches(AppShortcuts.CommitChanges, e))
        {
            if (vm.CommitCommand.CanExecute(null)) vm.CommitCommand.Execute(null);
            e.Handled = true;
        }
    }

    void File_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: SourceFileRow row } && DataContext is SourceControlViewModel vm) vm.OpenFileCommand.Execute(row);
    }

    /// <summary>Puts the caret in the commit message (the pane's shortcut).</summary>
    public void FocusMessage() => Message.Focus();
}
