using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using PostFree.Desktop.ViewModels;

namespace PostFree.Desktop.Views;

/// <summary>
/// Keyboard glue for the palette overlay: arrows / Page Up / Page Down move, Enter / Ctrl+Enter (Cmd+Enter on macOS) accept,
/// Esc closes; focus goes to the query box on open and back where it was on close. The card opens over <see cref="Anchor"/>.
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

    const double CardWidth = 640, Gap = 8;

    /// <summary>
    /// The toolbar's search box: the card opens on top of it, its query box where the search box was, so the eye stays put on wide
    /// windows (kept inside the window). Without a visible anchor the card is centred at the top.
    /// </summary>
    public Control? Anchor { get; set; }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // Same values on every pass after the first, so setting them doesn't loop the layout.
        Card.Width = Math.Max(0, Math.Min(CardWidth, finalSize.Width - 2 * Gap));
        if (Anchor is { IsEffectivelyVisible: true } anchor && anchor.TranslatePoint(default, this) is { } at)
        {
            Card.HorizontalAlignment = HorizontalAlignment.Left;
            var inset = Card.Padding + Card.BorderThickness;
            Card.Margin = new Thickness(Math.Clamp(at.X - inset.Left, Gap, Math.Max(Gap, finalSize.Width - Card.Width - Gap)),
                Math.Max(0, at.Y - inset.Top), 0, 0);
        }
        else
        {
            Card.HorizontalAlignment = HorizontalAlignment.Center;
            Card.Margin = new Thickness(0, Gap / 2, 0, 0);
        }
        return base.ArrangeOverride(finalSize);
    }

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
