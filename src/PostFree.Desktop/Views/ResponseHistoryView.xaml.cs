using System.Windows;
using System.Windows.Controls;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>History section of the response pane: one selected entry is viewed, two can be compared.</summary>
public partial class ResponseHistoryView : UserControl
{
    public ResponseHistoryView() => InitializeComponent();

    ResponseViewModel? Vm => DataContext as ResponseViewModel;

    void Entries_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var count = Entries.SelectedItems.Count;
        CompareButton.IsEnabled = count == 2;
        DeleteButton.IsEnabled = count >= 1;
        if (count == 1) Vm?.ViewEntryCommand.Execute(Entries.SelectedItem);
    }

    void Compare_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && Entries.SelectedItems is [HistoryEntryViewModel a, HistoryEntryViewModel b]) _ = vm.CompareAsync(a, b);
    }

    async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm) return;
        foreach (var entry in Entries.SelectedItems.OfType<HistoryEntryViewModel>().ToList()) await vm.DeleteEntryCommand.ExecuteAsync(entry);
    }
}
