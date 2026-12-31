using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>History section of the response pane: one selected entry is viewed, two can be compared.</summary>
public partial class ResponseHistoryView : UserControl
{
    public ResponseHistoryView() => InitializeComponent();

    ResponseViewModel? Vm => DataContext as ResponseViewModel;

    void Entries_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        var count = Entries.SelectedItems?.Count ?? 0;
        CompareButton.IsEnabled = count == 2;
        DeleteButton.IsEnabled = count >= 1;
        RestoreButton.IsEnabled = count == 1;
        if (count == 1) Vm?.ViewEntryCommand.Execute(Entries.SelectedItem);
    }

    void Restore_Click(object? sender, RoutedEventArgs e)
    {
        if (this.FindAncestorOfType<ResponseView>()?.DataContext is RequestTabViewModel tab) tab.RestoreRequestCommand.Execute(Entries.SelectedItem);
    }

    void Compare_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && Entries.SelectedItems is { Count: 2 } items && items[0] is HistoryEntryViewModel a && items[1] is HistoryEntryViewModel b)
            _ = vm.CompareAsync(a, b);
    }

    async void Delete_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || Entries.SelectedItems is not { } items) return;
        foreach (var entry in items.OfType<HistoryEntryViewModel>().ToList()) await vm.DeleteEntryCommand.ExecuteAsync(entry);
    }

    /// <summary>Delete removes the selected entries (the Delete button's action).</summary>
    void Entries_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || !DeleteButton.IsEnabled) return;
        Delete_Click(sender, e);
        e.Handled = true;
    }

    /// <summary>Esc leaves the compare view.</summary>
    void Compare_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || Vm is not { } vm) return;
        vm.CloseCompareCommand.Execute(null);
        Entries.Focus();
        e.Handled = true;
    }
}
