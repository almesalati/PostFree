using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Desktop.Shortcuts;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Uncommitted changes (with its commit area), a commit's changes (blame) or Compare branches in a window of its own.</summary>
public partial class ChangesWindow : ToolWindow
{
    public ChangesWindow()
    {
        InitializeComponent();
        // Tunnel: the message box takes Enter for new lines, so Ctrl+Enter is caught before it.
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
    }

    void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is ChangesViewModel { CanCommit: true } vm && ShortcutKeys.Matches(AppShortcuts.CommitChanges, e))
        {
            if (vm.CommitCommand.CanExecute(null)) vm.CommitCommand.Execute(null);
            e.Handled = true;
        }
    }
}
