using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

public partial class GrpcView : UserControl
{
    public GrpcView()
    {
        InitializeComponent();
        ShortcutText.Adapt(this);
    }

    RequestTabViewModel? Vm => DataContext as RequestTabViewModel;

    void Picker_Opened(object? sender, EventArgs e) => PickerSearch.Focus();

    /// <summary>Enter picks the first match, Down moves into the list.</summary>
    void PickerSearch_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Vm?.GrpcPicker.FirstOrDefault(r => !r.IsHeader) is { } first)
        {
            Pick(first);
            e.Handled = true;
        }
        else if (e.Key == Key.Down && PickerList.ItemCount > 1)
        {
            PickerList.SelectedIndex = -1;
            PickerList.ContainerFromIndex(1)?.Focus(NavigationMethod.Directional);
            e.Handled = true;
        }
    }

    void PickerList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // Service headers are not pickable; selection is cleared so the same row can be picked again.
        if (PickerList.SelectedItem is GrpcPickerRow { IsHeader: false } row) Pick(row);
        else if (PickerList.SelectedItem is not null) PickerList.SelectedItem = null;
    }

    void Pick(GrpcPickerRow row)
    {
        Vm?.PickGrpcMethodCommand.Execute(row);
        PickerList.SelectedItem = null;
        PickerButton.Flyout?.Hide();
        MessageEditor.Focus();
    }

    void Errors_Click(object? sender, RoutedEventArgs e) => MessageEditor.Focus();
}
