using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>Keyboard glue for the palette overlay: arrows move, Enter / Ctrl+Enter accept, Esc closes; focus goes to the query box on open.</summary>
public partial class CommandPalette : UserControl
{
    IInputElement? _returnFocus;

    public CommandPalette()
    {
        InitializeComponent();
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                _returnFocus = Keyboard.FocusedElement;
                Dispatcher.BeginInvoke(() => QueryBox.Focus(), System.Windows.Threading.DispatcherPriority.Input);
            }
            else if (_returnFocus is UIElement { IsVisible: true } back) back.Focus();
        };
    }

    CommandPaletteViewModel? ViewModel => DataContext as CommandPaletteViewModel;

    void QueryBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        switch (e.Key)
        {
            case Key.Down: vm.Move(1); break;
            case Key.Up: vm.Move(-1); break;
            case Key.PageDown: vm.Move(10); break;
            case Key.PageUp: vm.Move(-10); break;
            case Key.Enter: vm.Accept(Keyboard.Modifiers.HasFlag(ModifierKeys.Control)); break;
            case Key.Escape: vm.IsOpen = false; break;
            default: return;
        }
        e.Handled = true;
    }

    void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (List.SelectedItem is { } item) List.ScrollIntoView(item);
    }

    void List_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && ItemsControl.ContainerFromElement(List, (DependencyObject)e.OriginalSource) is ListBoxItem)
            ViewModel?.Accept(Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
    }

    void Backdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is { } vm) vm.IsOpen = false;
    }

    void Card_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;
}
