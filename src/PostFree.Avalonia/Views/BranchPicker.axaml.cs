using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Keyboard and pointer glue of the branch picker: Enter switches, Up/Down from the search box move the selection, a row click switches.</summary>
public partial class BranchPicker : UserControl
{
    public BranchPicker()
    {
        InitializeComponent();
        SearchBox.KeyDown += OnSearchKey;
        EditBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Vm?.CommitEditCommand.CanExecute(null) == true) { Vm.CommitEditCommand.Execute(null); e.Handled = true; }
            else if (e.Key == Key.Escape && Vm is { } vm) { vm.CancelEditCommand.Execute(null); SearchBox.Focus(); e.Handled = true; }
        };
        List.AddHandler(TappedEvent, OnRowTapped);
        List.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Vm?.SwitchCommand.Execute(null);
            e.Handled = true;
        };
    }

    BranchPickerViewModel? Vm => DataContext as BranchPickerViewModel;

    /// <summary>Called as the flyout opens: fresh list, focus in the search box (or the name box for New branch).</summary>
    public void Open(bool newBranch)
    {
        if (Vm is not { } vm) return;
        vm.Search = "";
        if (newBranch) vm.BeginNewCommand.Execute(null);
        else vm.CancelEditCommand.Execute(null);
        (newBranch ? EditBox : SearchBox).Focus();
        _ = vm.LoadAsync();
    }

    void OnSearchKey(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        var at = vm.Selected is { } s ? vm.Rows.IndexOf(s) : -1;
        switch (e.Key)
        {
            case Key.Enter:
                if (vm.Rows.Count == 0) vm.BeginNewCommand.Execute(null);
                else vm.SwitchCommand.Execute(null);
                break;
            case Key.Down when at + 1 < vm.Rows.Count:
                vm.Selected = vm.Rows[at + 1];
                break;
            case Key.Up when at > 0:
                vm.Selected = vm.Rows[at - 1];
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not null) return; // a row action
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is BranchRowViewModel row)
            Vm?.SwitchCommand.Execute(row);
    }
}
