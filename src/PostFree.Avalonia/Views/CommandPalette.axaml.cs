using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Keyboard glue for the palette overlay: arrows / Page Up / Page Down move, Enter / Ctrl+Enter (Cmd+Enter on macOS) accept,
/// Esc closes; focus goes to the query box on open and back where it was on close.
/// </summary>
public partial class CommandPalette : UserControl
{
    IInputElement? _returnFocus;

    public CommandPalette()
    {
        InitializeComponent();
        ShortcutText.Adapt(this);
        // Tunnel: the TextBox would otherwise take Up/Down/Page keys itself.
        QueryBox.AddHandler(KeyDownEvent, QueryBox_KeyDown, RoutingStrategies.Tunnel);
        List.AddHandler(PointerReleasedEvent, List_PointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        Backdrop.PointerPressed += (_, _) => { if (ViewModel is { } vm) vm.IsOpen = false; };
        Card.PointerPressed += (_, e) => e.Handled = true;
    }

    CommandPaletteViewModel? ViewModel => DataContext as CommandPaletteViewModel;

    static bool Alternate(KeyModifiers modifiers) =>
        modifiers.HasFlag(Application.Current?.PlatformSettings?.HotkeyConfiguration.CommandModifiers ?? KeyModifiers.Control);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty) return;
        if (change.GetNewValue<bool>())
        {
            _returnFocus = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            Ui.Post(() => QueryBox.Focus(), UiPriority.Input);
        }
        else if (_returnFocus is Visual { IsEffectivelyVisible: true } and InputElement back) back.Focus();
    }

    void QueryBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        switch (e.Key)
        {
            case Key.Down: vm.Move(1); break;
            case Key.Up: vm.Move(-1); break;
            case Key.PageDown: vm.Move(10); break;
            case Key.PageUp: vm.Move(-10); break;
            case Key.Enter: vm.Accept(Alternate(e.KeyModifiers)); break;
            case Key.Escape: vm.IsOpen = false; break;
            default: return;
        }
        e.Handled = true;
    }

    void List_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Left && (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null)
            ViewModel?.Accept(Alternate(e.KeyModifiers));
    }
}
